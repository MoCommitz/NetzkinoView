using System.Text.Json;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NetzkinoView;

[ApiController]
[Route("NetzkinoView")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class CatalogController(Catalog catalog, ILogger<CatalogController> logger) : ControllerBase
{
    [HttpGet("Status")]
    public IActionResult Status()
    {
        if (!catalog.Ready) return StatusCode(503);
        var config = Plugin.Instance.Configuration;
        return Ok(catalog.Status(config.Country, config.ExpiryDays, DateTimeOffset.UtcNow));
    }

    [HttpPost("Import")]
    [Consumes("application/json")]
    [RequestSizeLimit(32 * 1024 * 1024)]
    public async Task<IActionResult> Import(CancellationToken cancellationToken)
    {
        if (!catalog.Ready) return StatusCode(503);
        try
        {
            await catalog.ImportAsync(Request.Body, cancellationToken);
        }
        catch (ImportBusyException) { return Conflict(); }
        catch (Exception e) when (e is InvalidDataException or JsonException)
        {
            return BadRequest("Ungültiger oder leerer Netzkino-Katalog.");
        }
        catch (Exception e) when (e is IOException or SqliteException)
        {
            logger.LogError("Katalogimport fehlgeschlagen ({ErrorType}).", e.GetType().Name);
            return StatusCode(503);
        }

        return NoContent();
    }
}
