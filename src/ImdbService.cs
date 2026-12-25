using MediaBrowser.Common.Api;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed class ImdbService(Catalog catalog, IHttpClientFactory factory, ILogger<ImdbService> logger,
    Func<bool> enabled)
    : IHostedService
{
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private Task<string>? _active;
    private bool _shutdown;
    public volatile string State = "Idle";
    public volatile int Percent;

    public Task<string> Start(CancellationToken token = default, IProgress<double>? progress = null)
    {
        lock (_gate)
        {
            if (_shutdown || !enabled()) throw new InvalidOperationException();
            if (_active is { IsCompleted: false }) return _active;
            _stop?.Dispose();
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            Percent = 0;
            State = "Ratings";
            return _active = RunAsync(_stop.Token, progress);
        }
    }

    public void Cancel() { lock (_gate) _stop?.Cancel(); }
    public Task StartAsync(CancellationToken token) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken token)
    {
        lock (_gate) { _shutdown = true; _stop?.Cancel(); }
        if (_active != null) await _active.WaitAsync(token);
        lock (_gate) { _stop?.Dispose(); _stop = null; }
    }

    private async Task<string> RunAsync(CancellationToken token, IProgress<double>? progress)
    {
        await Task.Yield();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(40));
        try
        {
            await catalog.EnrichAsync(async (wanted, ct) =>
            {
                using var client = factory.CreateClient("NetzkinoView.IMDb");
                foreach (var basics in new[] { false, true })
                {
                    if (!enabled()) throw new OperationCanceledException();
                    State = basics ? "Basics" : "Ratings";
                    var url = basics ? "https://datasets.imdbws.com/title.basics.tsv.gz"
                                     : "https://datasets.imdbws.com/title.ratings.tsv.gz";
                    using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (response.StatusCode != System.Net.HttpStatusCode.OK)
                        throw new HttpRequestException("IMDb", null, response.StatusCode);
                    var length = response.Content.Headers.ContentLength;
                    if (length is > 1073741824 or 0) throw new InvalidDataException();
                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    await ImdbDataset.ReadAsync(stream, basics, wanted, ct, length, received =>
                    {
                        if (!enabled()) throw new OperationCanceledException();
                        var percent = (basics ? 20 : 0) + (int)(received * (basics ? 79 : 20) / (length ?? long.MaxValue));
                        if (percent == Percent) return;
                        Percent = percent;
                        progress?.Report(percent);
                    });
                }
                if (!enabled()) throw new OperationCanceledException();
            }, timeout.Token);
            Percent = 100;
            progress?.Report(100);
            return State = "Success";
        }
        catch (OperationCanceledException)
        {
            return State = token.IsCancellationRequested || !enabled() ? "Cancelled" : "Timeout";
        }
        catch (Exception e)
        {
            logger.LogWarning("NetzkinoView IMDb: {ErrorType}", e.GetType().Name);
            return State = e switch
            {
                InvalidDataException => "Invalid",
                HttpRequestException => "Network",
                InvalidOperationException => "Catalog",
                _ => "Failed"
            };
        }
    }
}

public sealed class ImdbTask(Catalog catalog, ImdbService service) : IScheduledTask
{
    public string Name => "NetzkinoView – IMDb aktualisieren";
    public string Key => "NetzkinoViewImdb";
    public string Category => "NetzkinoView";
    public string Description => "IMDb-Datensätze nach Freigabe für persönliche Nutzung einlesen.";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(5).Ticks };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!Plugin.Instance.Configuration.EnableImdb || !catalog.Ready || catalog.ImdbStatus().Titles == 0) return;
        var sync = catalog.LatestSync();
        if (sync != null && sync.State != "Success") return;
        var result = await service.Start(cancellationToken, progress).WaitAsync(cancellationToken);
        if (result == "Cancelled") throw new OperationCanceledException();
        if (result != "Success") throw new InvalidOperationException("IMDb: " + result);
    }
}

[ApiController]
[Route("NetzkinoView/Imdb")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class ImdbController(Catalog catalog, ImdbService service) : ControllerBase
{
    [HttpGet]
    public IActionResult Status() => !catalog.Ready ? StatusCode(503) :
        Ok(new { service.State, service.Percent, Data = catalog.ImdbStatus(), Enabled = Plugin.Instance.Configuration.EnableImdb });

    [HttpPost]
    public IActionResult Start()
    {
        if (!catalog.Ready) return StatusCode(503);
        if (!Plugin.Instance.Configuration.EnableImdb) return Forbid();
        if (catalog.ImdbStatus().Titles == 0) return Conflict();
        _ = service.Start();
        return Accepted();
    }

    [HttpPost("Cancel")]
    public IActionResult Cancel()
    {
        service.Cancel();
        return NoContent();
    }
}
