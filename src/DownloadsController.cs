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

    [HttpGet("Eligibility/{filmId:long}")]
    public IActionResult Eligibility(long filmId)
    {
        if (!catalog.Ready) return StatusCode(503);
        var reason = queue.Reason(filmId);
        return Ok(new { Allowed = reason == null && host.IsAdmin(Owner), Reason = reason });
    }

    [HttpGet]
    public IActionResult List()
    {
        if (!catalog.Ready) return StatusCode(503);
        return Ok(catalog.Jobs().Concat(catalog.Jobs(true)).Select(j =>
        {
            var speed = queue.Speed(j.Id);
            return new
            {
                j.Id, j.Title, j.State, j.Bytes, j.Total, j.Message, j.Created,
                Speed = speed, Seconds = speed > 0 ? (j.Total - j.Bytes) / speed : null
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
