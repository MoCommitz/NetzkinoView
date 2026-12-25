using System.Text.Json;
using MediaBrowser.Common.Api;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed record SyncRun(string Id, Task<string> Completion);

public sealed class SyncCoordinator(Catalog catalog, NetzkinoClient client, ILogger<SyncCoordinator> logger,
    SubscriptionService? subscriptions = null)
    : IHostedService
{
    private readonly object _gate = new();
    private SyncRun? _active;
    private CancellationTokenSource? _stop;
    private bool _shutdown;
    private volatile int _completed;
    public int Completed => _completed;

    public SyncRun Start(CancellationToken token = default, IProgress<double>? progress = null)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_shutdown) throw new InvalidOperationException();
            if (_active is { Completion.IsCompleted: false }) return _active;
            var id = Guid.NewGuid().ToString("N");
            catalog.BeginSync(id);
            _completed = 0;
            _stop?.Dispose();
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            return _active = new SyncRun(id, ExecuteAsync(id, _stop.Token, progress));
        }
    }

    public void Cancel()
    {
        lock (_gate) _stop?.Cancel();
    }

    public Task StartAsync(CancellationToken token) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken token)
    {
        lock (_gate)
        {
            _shutdown = true;
            _stop?.Cancel();
        }
        if (_active != null) await _active.Completion.WaitAsync(token);
        _stop?.Dispose();
        _stop = null;
    }

    private async Task<string> ExecuteAsync(string id, CancellationToken token, IProgress<double>? progress)
    {
        await Task.Yield();
        var posts = new Dictionary<long, JsonElement>();
        var categories = new Dictionary<long, HashSet<long>>();
        var results = new List<CategoryResult>();
        int bytes = 0;
        try
        {
            foreach (var slug in NetzkinoClient.Sources)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var batch = await client.ReadAsync(slug, token);
                    bytes += batch.Bytes;
                    if (bytes > 48 * 1024 * 1024) throw new InvalidDataException();
                    // A conflicting alias must not make this a complete run.
                    if (categories.TryGetValue(batch.Id, out var ids) && !ids.SetEquals(batch.Posts.Keys))
                        throw new InvalidDataException();
                    categories.TryAdd(batch.Id, batch.Posts.Keys.ToHashSet());
                    foreach (var (key, post) in batch.Posts)
                        if (!posts.TryGetValue(key, out var old) || Catalog.Modified(post) > Catalog.Modified(old))
                            posts[key] = post;
                    results.Add(new(slug, batch.Posts.Count, null));
                }
                catch (Exception e) when (!token.IsCancellationRequested &&
                    e is HttpRequestException or OperationCanceledException or InvalidDataException or JsonException)
                {
                    var error = e switch
                    {
                        OperationCanceledException => "Timeout",
                        HttpRequestException { StatusCode: { } code } => "HTTP " + (int)code,
                        HttpRequestException => "Netzwerk",
                        _ => "Ungültige Liste"
                    };
                    results.Add(new(slug, 0, error));
                    logger.LogWarning("NetzkinoView {Run}: {Category} {Reason}", id, slug, error);
                }
                _completed = results.Count;
                progress?.Report(95d * results.Count / NetzkinoClient.Sources.Count);
            }

            var state = posts.Count == 0 ? "Failed" : results.Any(r => r.Error != null) ? "Partial" : "Success";
            catalog.FinishSync(id, state, posts, results, token);
            if (state == "Success" && subscriptions != null)
            {
                // A failed subscription check must not roll back a committed catalog.
                try { subscriptions.Check(posts, token); }
                catch (Exception ex) { logger.LogWarning("NetzkinoView: Abo-Prüfung unterbrochen ({Type})", ex.GetType().Name); }
            }
            logger.LogInformation("NetzkinoView {Run}: {State}, {Count} Filme", id, state, posts.Count);
            return state;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            catalog.FinishSync(id, "Cancelled", [], [], default);
            return "Cancelled";
        }
        catch (Exception e)
        {
            logger.LogError("NetzkinoView {Run}: {Error}", id, e.GetType().Name);
            catalog.FinishSync(id, "Failed", [], [], default);
            return "Failed";
        }
        finally { catalog.ReleaseSync(); }
    }
}

public sealed class CatalogSyncTask(SyncCoordinator coordinator) : IScheduledTask
{
    public string Name => "NetzkinoView – Katalog aktualisieren";
    public string Key => "NetzkinoViewCatalogSync";
    public string Category => "NetzkinoView";
    public string Description => "Öffentliche Netzkino-Kategorien abrufen und lokal zusammenführen.";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var run = coordinator.Start(cancellationToken, progress);
        var state = await run.Completion.WaitAsync(cancellationToken);
        if (state == "Cancelled") throw new OperationCanceledException();
        if (state != "Success") throw new InvalidOperationException("NetzkinoView: " + state + " – siehe Plugin-Status.");
        progress.Report(100);
    }
}

[ApiController]
[Route("NetzkinoView/Sync")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class SyncController(Catalog catalog, SyncCoordinator coordinator) : ControllerBase
{
    [HttpGet]
    public IActionResult Status() => !catalog.Ready ? StatusCode(503) :
        Ok(new { Run = catalog.LatestSync(), coordinator.Completed, Total = NetzkinoClient.Sources.Count });

    [HttpPost]
    public IActionResult Start()
    {
        if (!catalog.Ready) return StatusCode(503);
        try { return Accepted(new { coordinator.Start().Id }); }
        catch (ImportBusyException) { return Conflict(); }
    }

    [HttpPost("Cancel")]
    public IActionResult Cancel()
    {
        coordinator.Cancel();
        return NoContent();
    }
}
