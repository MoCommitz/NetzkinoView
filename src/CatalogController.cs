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
    [HttpGet("Films")]
    public IActionResult Films([FromQuery] BrowseQuery query, CancellationToken token)
    {
        if (!catalog.Ready) return StatusCode(503);
        if (query.FromYear > query.ToYear) return BadRequest("Ungültiger Zeitraum.");
        return Ok(catalog.Browse(query, Plugin.Instance.Configuration, DateTimeOffset.UtcNow, token));
    }

    [HttpGet("Poster/{id:long}")]
    public async Task<IActionResult> Poster(long id, [FromServices] IHttpClientFactory factory, CancellationToken token)
    {
        if (!catalog.Ready) return StatusCode(503);
        var uri = catalog.FindPoster(id);
        if (uri == null) return NotFound();
        using var client = factory.CreateClient("NetzkinoView.Posters");
        client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        try
        {
            using var response = await client.GetAsync(uri, token);
            if (response.StatusCode != System.Net.HttpStatusCode.OK) return NotFound();
            var jpeg = await response.Content.ReadAsByteArrayAsync(token);
            if (!jpeg.AsSpan().StartsWith(new byte[] { 255, 216, 255 })) return NotFound();
            Response.Headers.CacheControl = "private, max-age=3600";
            return Ok(new { Image = Convert.ToBase64String(jpeg) });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return StatusCode(504); }
        catch (HttpRequestException) { return StatusCode(502); }
    }

    [HttpGet("Status")]
    public IActionResult Status()
    {
        if (!catalog.Ready) return StatusCode(503);
        var config = Plugin.Instance.Configuration;
        return Ok(catalog.Status(config.Country, config.ExpiryDays, DateTimeOffset.UtcNow));
    }

    [HttpPost("ImportLink")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> ImportLink([FromBody] string link, [FromServices] NetzkinoClient client,
        CancellationToken token)
    {
        if (!catalog.Ready) return StatusCode(503);
        try
        {
            var post = await client.ReadMovieAsync(link.Trim(), token);
            var film = Film.Parse(post);
            using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new[] { post }));
            await catalog.ImportAsync(input, token);
            return Ok(catalog.Browse(new BrowseQuery { FilmId = film.Id }, Plugin.Instance.Configuration,
                DateTimeOffset.UtcNow, token).Items.Single());
        }
        catch (ArgumentException) { return BadRequest(); }
        catch (ImportBusyException) { return Conflict(); }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return NotFound(); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return StatusCode(504); }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidDataException)
        { return StatusCode(502); }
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
