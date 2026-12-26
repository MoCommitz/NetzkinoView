using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.NetzkinoView;

[ApiController]
[Route("NetzkinoView/Downloads")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class DownloadsController(Catalog catalog, DownloadQueue queue, IDownloadHost host) : ControllerBase
{
    private Guid Owner => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;

    [HttpGet("Targets")]
    public IActionResult Targets() => Ok(host.Targets().Select(t => new { t.Key, t.Label }));

    [HttpGet("Info")]
    public IActionResult Info()
    {
        long? free = null;
        try
        {
            var target = host.Targets().FirstOrDefault(t => t.Key == host.Selected);
            if (target != null) free = DownloadPaths.Available(target.Root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Ok(new { Version = typeof(Plugin).Assembly.GetName().Version?.ToString(), FreeBytes = free });
    }

    [HttpGet("Size/{filmId:long}")]
    public async Task<IActionResult> Size(long filmId, CancellationToken token)
    {
        if (!catalog.Ready) return StatusCode(503);
        if (!host.IsAdmin(Owner)) return Forbid();
        try { return Ok(new { Bytes = await queue.SizeAsync(filmId, token) }); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
        { return StatusCode(502); }
    }

    [HttpGet("Eligibility/{filmId:long}")]
    public IActionResult Eligibility(long filmId)
    {
        if (!catalog.Ready) return StatusCode(503);
        var reason = queue.Reason(filmId);
        return Ok(new { Allowed = reason == null && host.IsAdmin(Owner), Reason = reason });
    }

    [HttpGet]
    public IActionResult List([FromQuery] bool log = true)
    {
        if (!catalog.Ready) return StatusCode(503);
        return Ok(catalog.Jobs().Select(queue.Current).Concat(catalog.Jobs(true)).Select(j =>
        {
            var speed = queue.Speed(j.Id);
            var running = j.State is "Running" or "Indexing" or "Finalizing";
            var sinceSample = running && j.SampledAt.HasValue
                ? Math.Max(0, (long)(DateTimeOffset.UtcNow - j.SampledAt.Value).TotalMilliseconds) : 0L;
            return new
            {
                j.Id, j.FilmId, j.Title, j.Step, j.Hashed, Events = log ? j.Events : null,
                j.ChecksumMismatch, j.Quality, j.Digest, j.State, j.Bytes, j.Total, j.Message, j.Created,
                j.Started, j.IndexAfter, j.VerificationSkipped, ActiveMs = j.ActiveMs + sinceSample, StepMs = j.StepMs + sinceSample,
                Speed = speed, Seconds = running && sinceSample < 5000 ? j.RemainingSeconds : null
            };
        }));
    }

    [HttpPost("Film/{filmId:long}")]
    public IActionResult Enqueue(long filmId)
    {
        if (!catalog.Ready) return StatusCode(503);
        if (!host.IsAdmin(Owner) || queue.Reason(filmId) != null) return Forbid();
        try { return Accepted(new { Id = queue.Enqueue(filmId, Owner) }); }
        catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
        { return Conflict(); }
    }

    [HttpPost("{id:guid}/{operation}")]
    public IActionResult Control(Guid id, string operation)
    {
        if (!catalog.Ready) return StatusCode(503);
        if (!host.IsAdmin(Owner)) return Forbid();
        try { queue.Control(id, operation, Owner); return NoContent(); }
        catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
        { return Conflict(); }
    }
}
