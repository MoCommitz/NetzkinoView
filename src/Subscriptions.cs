using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed record Subscription(string Imdb, Guid Owner, string? Target, string Status, string? Title, long? FilmId,
    int Matches, string? ImdbTitle, int? Year, double? Rating, long? Votes, bool LookedUp);
public sealed record CategoryLabel(long Id, string? Label, int Count);

public sealed partial class Catalog
{
    public List<Subscription> Subscriptions(bool includeImdb = false, string? imdb = null)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT w.imdb,w.owner,w.target,w.status,
                coalesce(min(f.title),case when t.original_title is null then p.title end),min(f.id),count(f.id),
                t.original_title,coalesce(t.start_year,min(f.year),p.year),t.rating,t.votes,t.tconst IS NOT NULL
            FROM watchlist w LEFT JOIN films f ON f.imdb=w.imdb AND f.misses=0
            LEFT JOIN imdb_titles t ON t.tconst=w.imdb AND $enabled
            LEFT JOIN watch_titles p ON p.imdb=w.imdb
            WHERE $id IS NULL OR w.imdb=$id
            GROUP BY w.imdb ORDER BY w.rowid DESC
            """;
        cmd.Parameters.AddWithValue("$enabled",includeImdb);
        cmd.Parameters.AddWithValue("$id",imdb ?? (object)DBNull.Value);
        using var rows = cmd.ExecuteReader();
        var result = new List<Subscription>();
        while (rows.Read())
            result.Add(new(rows.GetString(0),Guid.Parse(rows.GetString(1)),rows[2] as string,
                rows.GetString(3),rows[4] as string,rows[5] as long?,rows.GetInt32(6),
                rows[7] as string,rows.IsDBNull(8) ? null : rows.GetInt32(8),rows[9] as double?,rows[10] as long?,rows.GetBoolean(11)));
        return result;
    }

    internal void SaveWatchTitle(string imdb, string title, int? year)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO watch_titles(imdb,title,year)
            SELECT imdb,$title,$year FROM watchlist WHERE imdb=$id
            """;
        cmd.Parameters.AddWithValue("$id",imdb);
        cmd.Parameters.AddWithValue("$title",title);
        cmd.Parameters.AddWithValue("$year",year ?? (object)DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void SetSubscription(string imdb, Guid owner, string mode, string? target)
    {
        if (!Regex.IsMatch(imdb, @"\Att[0-9]{1,15}\z") || owner == Guid.Empty ||
            mode is not ("remove" or "watch" or "auto") || mode == "auto" && string.IsNullOrEmpty(target))
            throw new ArgumentException();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = mode == "remove" ? "DELETE FROM watchlist WHERE imdb=$id" : """
            INSERT INTO watchlist VALUES($id,$owner,$target,$status)
            ON CONFLICT(imdb) DO UPDATE SET owner=excluded.owner,target=excluded.target,status=excluded.status
            """;
        cmd.Parameters.AddWithValue("$id",imdb);
        if (mode != "remove")
        {
            cmd.Parameters.AddWithValue("$owner",owner.ToString("N"));
            cmd.Parameters.AddWithValue("$target",mode == "auto" ? target : DBNull.Value);
            cmd.Parameters.AddWithValue("$status",mode == "auto" ? "Wartet auf Katalogabgleich" : "Gemerkt");
        }
        cmd.ExecuteNonQuery();
    }

    internal void Note(Subscription item, string status)
    {
        if (status == item.Status) return;
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE watchlist SET status=$s WHERE imdb=$id AND owner=$owner AND target=$target";
        cmd.Parameters.AddWithValue("$s",status);
        cmd.Parameters.AddWithValue("$id",item.Imdb);
        cmd.Parameters.AddWithValue("$owner",item.Owner.ToString("N"));
        cmd.Parameters.AddWithValue("$target",item.Target);
        cmd.ExecuteNonQuery();
    }

    public List<CategoryLabel> CategoryLabels()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.category,n.label,count(*) FROM membership m
            LEFT JOIN category_names n ON n.category=m.category GROUP BY m.category ORDER BY count(*) DESC,m.category
            """;
        using var rows = cmd.ExecuteReader();
        var result = new List<CategoryLabel>();
        while (rows.Read()) result.Add(new(rows.GetInt64(0),rows[1] as string,rows.GetInt32(2)));
        return result;
    }

    public void NameCategory(long id, string label)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = label.Length == 0 ? "DELETE FROM category_names WHERE category=$id" :
            "INSERT OR REPLACE INTO category_names SELECT id,$label FROM categories WHERE id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        if (label.Length != 0) cmd.Parameters.AddWithValue("$label",label);
        cmd.ExecuteNonQuery();
    }

    public void Favorite(long id, bool enabled)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = enabled ? "INSERT OR IGNORE INTO favorites SELECT id FROM films WHERE id=$id"
            : "DELETE FROM favorites WHERE film=$id";
        cmd.Parameters.AddWithValue("$id",id);
        cmd.ExecuteNonQuery();
    }
}

public sealed class SubscriptionService(Catalog catalog, DownloadQueue queue, IDownloadHost host,
    IDownloadGrants grants, ILocalMovies library)
{
    public void Check(IReadOnlyDictionary<long,JsonElement> posts, CancellationToken token)
    {
        var candidates = new List<(Subscription Item, Film Film)>();
        foreach (var sub in catalog.Subscriptions().Where(x => x.Target != null))
        {
            token.ThrowIfCancellationRequested();
            if (sub.Matches != 1 || sub.FilmId is not long id || !posts.TryGetValue(id,out var raw))
            {
                catalog.Note(sub, sub.Matches > 1 ? "Mehrere Treffer – bitte manuell prüfen" : "Noch nicht im Katalog");
                continue;
            }
            var film = Film.Parse(raw);
            var reason = DownloadPolicy.Blocked(film,host.Country,DateTimeOffset.UtcNow,grants);
            if (film.Imdb != sub.Imdb || film.Id != id || sub.Target != host.Selected || !host.IsAdmin(sub.Owner))
                catalog.Note(sub,"Ziel oder Berechtigung geändert – Abo prüfen");
            else if (reason != null) catalog.Note(sub,reason);
            else candidates.Add((sub,film));
        }
        if (candidates.Count == 0) return;

        // Only scan once, and only when a current offer could actually be queued.
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var titles = new HashSet<(string,int?)>();
        foreach (var movie in library.Read(token))
        {
            if (!string.IsNullOrWhiteSpace(movie.Imdb)) ids.Add(movie.Imdb.Trim());
            titles.Add((LibraryMatcher.Normalize(movie.Title),movie.Year));
        }
        foreach (var (sub, film) in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (ids.Contains(sub.Imdb) || titles.Contains((LibraryMatcher.Normalize(film.Title),film.Year)))
            {
                catalog.Note(sub,"Bibliothekstreffer – kein automatischer Download");
                continue;
            }
            try { queue.Enqueue(film.Id,sub.Owner,sub.Imdb,sub.Target); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
            { catalog.Note(sub,"Auftrag, Freigabe oder Ziel prüfen"); }
        }
    }
}

[ApiController]
[Route("NetzkinoView/Lists")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class ListsController(Catalog catalog, IDownloadHost host, WatchTitleLookup lookup) : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => !catalog.Ready ? StatusCode(503) : Ok(new
    {
        Items = catalog.Subscriptions(Plugin.Instance.Configuration.EnableImdb).Select(x => new
        {
            x.Imdb, x.Status, x.Title, x.ImdbTitle, x.Year, x.Rating, x.Votes, x.LookedUp, Auto = x.Target != null
        }),
        Categories = catalog.CategoryLabels()
    });

    [HttpPost("{imdb}/title")]
    public async Task<IActionResult> Title(string imdb, CancellationToken token)
    {
        if (!catalog.Ready) return StatusCode(503);
        var item = await lookup.ResolveAsync(imdb, Plugin.Instance.Configuration.EnableImdb, token);
        return item == null ? NotFound() : Ok(new { item.Title, item.ImdbTitle, item.Year });
    }

    [HttpPost("{imdb}/{mode}")]
    public IActionResult Set(string imdb, string mode)
    {
        if (!catalog.Ready) return StatusCode(503);
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value,out var owner) || !host.IsAdmin(owner)) return Forbid();
        var target = host.Selected;
        if (mode == "watch") return BadRequest();
        if (mode == "auto" && (!Plugin.Instance.Configuration.ConfirmDownloadRights ||
            !host.Targets().Any(t => t.Key == target))) return Conflict();
        try { catalog.SetSubscription(imdb,owner,mode,target); return NoContent(); }
        catch (ArgumentException) { return BadRequest(); }
    }

    [HttpPost("Favorite/{id:long}/{enabled:bool}")]
    public IActionResult Favorite(long id, bool enabled)
    {
        if (!catalog.Ready) return StatusCode(503);
        catalog.Favorite(id,enabled);
        return NoContent();
    }

    [HttpPost("Category/{id:long}")]
    public IActionResult Rename(long id,[FromBody] string label)
    {
        if (!catalog.Ready) return StatusCode(503);
        if (id <= 0 || label.Length > 60 || label.Any(char.IsControl)) return BadRequest();
        catalog.NameCategory(id,label.Trim());
        return NoContent();
    }
}
