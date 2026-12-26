using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed class BrowseQuery
{
    public long? FilmId { get; set; }
    public long? Category { get; set; }
    public bool Watchlist { get; set; }
    public bool Favorites { get; set; }
    [MaxLength(120)] public string? Search { get; set; }
    [MaxLength(60)] public string? Genre { get; set; }
    [Range(1800, 2200)] public int? FromYear { get; set; }
    [Range(1800, 2200)] public int? ToYear { get; set; }
    [Range(0, 18)] public int? Fsk { get; set; }
    [RegularExpression("yes|no|unknown")] public string? Drm { get; set; }
    [RegularExpression("avod|svod|fast")] public string? Offer { get; set; }
    [RegularExpression("active|expiring|expired|unknown")] public string? License { get; set; }
    [RegularExpression("new|updated|missing")] public string? Change { get; set; }
    [Range(0, 10)] public double? MinRating { get; set; }
    [Range(0, 10)] public double? MinPopularity { get; set; }
    [Range(0, int.MaxValue)] public int? MinVotes { get; set; }
    [RegularExpression("rated|unknown")] public string? RatingStatus { get; set; }
    [RegularExpression("hide|exact|possible|none|unchecked")] public string? Library { get; set; }
    [RegularExpression("title|reverse|newest|oldest|expiry|added|rating|votes|popular")] public string? Sort { get; set; }
    [Range(1, 1000000)] public int Page { get; set; } = 1;
}

public sealed record MovieCard(long Id, string Title, int? Year, int? Fsk, string[] Genres,
    string[] Stars, string? Director, string? Imdb, bool? Drm, string[] Offers, long? End,
    string License, string? Description, string? Production, bool HasPoster,
    double? Rating, long? Votes, string? OriginalTitle, string? TitleType, int? ImdbYear, int? Minutes,
    string LibraryMatch, int MatchCount, bool Favorite, string? Slug, double? Popularity);

public sealed record MoviePage(List<MovieCard> Items, int Total, int Page, int Pages,
    string[] Genres, string Country, int Days);

public sealed partial class Catalog
{
    private static readonly CompareInfo German = CultureInfo.GetCultureInfo("de-DE").CompareInfo;
    private const CompareOptions Matching = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    public MoviePage Browse(BrowseQuery query, PluginConfiguration config, DateTimeOffset now,
        CancellationToken token = default)
    {
        const int size = 24;
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT DISTINCT value FROM films, json_each(genres) ORDER BY value COLLATE NOCASE";
        var genres = new List<string>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) genres.Add(rows.GetString(0));

        var term = query.Search?.Trim() ?? "";
        bool Matches(string? s) => s != null && German.IndexOf(s, term, Matching) >= 0;
        db.CreateFunction<string, string?, string, string?, bool>("nk_matches", (title, director, stars, imdb) =>
            Matches(title) || Matches(director) || Matches(imdb) || JsonSerializer.Deserialize<string[]>(stars)!.Any(Matches));
        db.CreateCollation("NK_TITLE", (a, b) => German.Compare(a, b, Matching));
        var order = query.Sort switch
        {
            "popular" => "popularity DESC NULLS LAST, votes DESC NULLS LAST",
            "rating" => "rating DESC NULLS LAST, votes DESC NULLS LAST",
            "votes" or null => "votes DESC NULLS LAST, rating DESC NULLS LAST",
            "reverse" => "title COLLATE NK_TITLE DESC",
            "newest" => "year DESC NULLS LAST",
            "oldest" => "year ASC NULLS LAST",
            "expiry" => "end ASC NULLS LAST",
            "added" => "first_seen DESC",
            _ => "title COLLATE NK_TITLE"
        };

        const string filtered = $"""
            WITH latest AS (
                SELECT finished FROM sync_runs WHERE state IN ('Success','Partial') ORDER BY rowid DESC LIMIT 1
            ), classified AS (
                SELECT *, CASE WHEN votes > 0 AND rating IS NOT NULL
                    THEN (rating * votes + 6.0 * 10000) / (votes + 10000.0) END AS popularity, CASE
                    WHEN start IS NULL OR end IS NULL OR end < start OR json_array_length(countries)=0 THEN 'unknown'
                    WHEN end < $now THEN 'expired'
                    WHEN start > $now THEN 'future'
                    WHEN NOT EXISTS (SELECT 1 FROM json_each(countries) WHERE value=$country COLLATE NOCASE) THEN 'outside'
                    WHEN end <= $until THEN 'expiring' ELSE 'active' END AS state
                FROM films LEFT JOIN imdb_titles ON imdb_titles.tconst=films.imdb AND $enabled
                {MatchJoin}
                WHERE ($search='' OR nk_matches(title,director,stars,imdb))
                  AND ($filmId IS NULL OR films.id=$filmId)
                  AND ($category IS NULL OR EXISTS (SELECT 1 FROM membership m WHERE m.film=films.id AND m.category=$category))
                  AND (NOT $listed OR films.imdb IN (SELECT imdb FROM watchlist))
                  AND (NOT $favorites OR films.id IN (SELECT film FROM favorites))
                  AND ($library IS NULL OR ($library='hide' AND match_kind IS NOT 'exact')
                    OR ($library='possible' AND match_kind='ambiguous')
                    OR coalesce(match_kind,'unchecked')=$library)
                  AND ($minRating IS NULL OR rating >= $minRating)
                  AND ($minVotes IS NULL OR votes >= $minVotes)
                  AND ($ratingStatus IS NULL OR ($ratingStatus='rated' AND rating IS NOT NULL)
                    OR ($ratingStatus='unknown' AND rating IS NULL))
                  AND ($change IS NULL OR ($change='new' AND first_seen=(SELECT finished FROM latest))
                    OR ($change='updated' AND changed=(SELECT finished FROM latest) AND changed<>first_seen)
                    OR ($change='missing' AND misses>=2))
                  AND ($genre IS NULL OR EXISTS (SELECT 1 FROM json_each(genres) WHERE value=$genre COLLATE NOCASE))
                  AND ($offer IS NULL OR EXISTS (SELECT 1 FROM json_each(offers) WHERE value=$offer COLLATE NOCASE))
                  AND ($from IS NULL OR year >= $from) AND ($to IS NULL OR year <= $to)
                  AND ($fsk IS NULL OR fsk=$fsk)
                  AND ($drm IS NULL OR $drm=CASE drm WHEN 1 THEN 'yes' WHEN 0 THEN 'no' ELSE 'unknown' END)
            )
            """;
        const string where = " FROM classified WHERE ($license IS NULL OR state=$license OR ($license='active' AND state='expiring')) AND ($pop IS NULL OR popularity >= $pop)";
        Set("pop",query.MinPopularity);
        void Set(string key, object? value) => cmd.Parameters.AddWithValue("$" + key, value ?? DBNull.Value);
        Set("country", config.Country);
        Set("now", now.ToUnixTimeMilliseconds());
        Set("until", now.AddDays(config.ExpiryDays).ToUnixTimeMilliseconds());
        Set("search", term);
        Set("filmId", query.FilmId);
        Set("category", query.Category);
        Set("listed", query.Watchlist);
        Set("favorites", query.Favorites);
        Set("library", query.Library);
        Set("enabled", config.EnableImdb);
        Set("minRating", query.MinRating);
        Set("minVotes", query.MinVotes);
        Set("ratingStatus", query.RatingStatus);
        Set("genre", query.Genre);
        Set("offer", query.Offer);
        Set("from", query.FromYear);
        Set("to", query.ToYear);
        Set("drm", query.Drm);
        Set("fsk", query.Fsk);
        Set("license", query.License);
        Set("change", query.Change);
        token.ThrowIfCancellationRequested();
        cmd.CommandText = filtered + " SELECT count(*)" + where;
        int total = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        int pages = Math.Max(1, (total + size - 1) / size);
        int page = Math.Clamp(query.Page, 1, pages);
        Set("offset", (page - 1) * size);
        Set("limit", size);
        cmd.CommandText = filtered + " SELECT id,title,year,fsk,genres,stars,director,imdb,drm,offers,end,state,raw,rating,votes,original_title,title_type,start_year,minutes,match_kind,candidates"
            + ",id IN (SELECT film FROM favorites),popularity" + where + $" ORDER BY {order},title COLLATE NK_TITLE,id LIMIT $limit OFFSET $offset";
        var items = new List<MovieCard>();
        using var row = cmd.ExecuteReader();
        while (row.Read())
        {
            token.ThrowIfCancellationRequested();
            using var raw = JsonDocument.Parse(row.GetString(12));
            var post = raw.RootElement;
            string[] List(int i) => JsonSerializer.Deserialize<string[]>(row.GetString(i))!;
            items.Add(new(row.GetInt64(0), row.GetString(1), row.IsDBNull(2) ? null : row.GetInt32(2),
                row.IsDBNull(3) ? null : row.GetInt32(3), List(4), List(5), row[6] as string, row[7] as string,
                row.IsDBNull(8) ? null : row.GetBoolean(8), List(9), row[10] as long?, row.GetString(11),
                Text(post, "content", 3000), post.TryGetProperty("custom_fields", out var fields)
                    ? Text(fields, "productionCountry", 120) : null, PosterUri(post) != null,
                row[13] as double?, row[14] as long?, row[15] as string, row[16] as string,
                row.IsDBNull(17) ? null : row.GetInt32(17), row.IsDBNull(18) ? null : row.GetInt32(18),
                row[19] as string ?? "unchecked", row.IsDBNull(20) ? 0 : row.GetInt32(20),
                row.GetBoolean(21), Text(post,"slug",200),row[22] as double?));
        }
        return new(items, total, page, pages, genres.ToArray(), config.Country, config.ExpiryDays);
    }

    private static string? Text(JsonElement obj, string key, int limit)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Array) value = value.EnumerateArray().FirstOrDefault();
        if (value.ValueKind != JsonValueKind.String) return null;
        var s = value.GetString()!.Trim();
        return s.Length > limit ? s[..limit] : s;
    }

    public static Uri? PosterUri(JsonElement post)
    {
        if (!Uri.TryCreate(Text(post, "thumbnail", 2048), UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || !uri.AbsolutePath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) return null;
        var prefix = uri.Host switch
        {
            "d3owf1x34yi7gd.cloudfront.net" => "/image/",
            "pmd.bilder.netzkino.de" => "/bilder/",
            _ => null
        };
        return prefix != null && uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) ? uri : null;
    }

    public Uri? FindPoster(long id)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT raw FROM films WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        if (cmd.ExecuteScalar() is not string json) return null;
        using var post = JsonDocument.Parse(json);
        return PosterUri(post.RootElement);
    }
}
