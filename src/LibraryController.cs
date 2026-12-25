using MediaBrowser.Common.Api;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.NetzkinoView;

[ApiController]
[Route("NetzkinoView/Library")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class LibraryController(Catalog catalog, LibraryMatcher matcher) : ControllerBase
{
    [HttpGet]
    public IActionResult Status() => !catalog.Ready ? StatusCode(503)
        : Ok(new { matcher.Running, Data = catalog.LibraryStatus() });

    [HttpPost]
    public async Task<IActionResult> Refresh(CancellationToken token)
    {
        if (!catalog.Ready) return StatusCode(503);
        try { return Ok(await matcher.RefreshAsync(token)); }
        catch (ImportBusyException) { return Conflict(); }
        catch (InvalidDataException) { return StatusCode(503); }
    }
}

public sealed class LibraryTask(Catalog catalog, LibraryMatcher matcher) : IScheduledTask
{
    public string Name => "NetzkinoView – Bibliothek abgleichen";
    public string Key => "NetzkinoViewLibrary";
    public string Category => "NetzkinoView";
    public string Description => "Lokale Filme anhand von IMDb-ID oder Titel und Jahr zuordnen.";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromMinutes(270).Ticks
        };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!catalog.Ready) throw new InvalidOperationException("Katalog nicht verfügbar.");
        if (catalog.Status("DE", 30, DateTimeOffset.UtcNow).Films == 0) return;
        progress.Report(0);
        await matcher.RefreshAsync(cancellationToken);
        progress.Report(100);
    }
}
