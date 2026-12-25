using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed record CategoryBatch(long Id, Dictionary<long, JsonElement> Posts, int Bytes);

public sealed class NetzkinoClient(IHttpClientFactory factory, TimeProvider clock) : IDisposable
{
    public const string BaseUrl = "https://api.netzkino.de.simplecache.net/capi-2.0a/categories/";
    public static IReadOnlyList<string> Sources { get; } = Array.AsReadOnly(new[]
    {
        "actionkino", "dramakino", "thrillerkino", "liebesfilmkino", "scifikino",
        "arthousekino", "spasskino", "asiakino", "horrorkino", "kinderkino", "kinoab18",
        "themenkino-genre", "neu-frontpage", "blockbuster-kultfilme-frontpage",
        "highlights-frontpage", "komodien-frontpage", "filme_mit_auszeichnungen-frontpage", "featured"
    });

    private sealed record Cached(byte[] Data, EntityTagHeaderValue? Etag, DateTimeOffset? Modified);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 24 * 1024 * 1024 });
    private DateTimeOffset _next;
    public void Dispose() => _cache.Dispose();

    public async Task<JsonElement> ReadMovieAsync(string link, CancellationToken token)
    {
        var match = System.Text.RegularExpressions.Regex.Match(link,
            @"\Ahttps://(?:www\.)?netzkino\.de/details/([a-zA-Z0-9_-]{1,200})/?(?:[?#]\S*)?\z");
        if (!match.Success) throw new ArgumentException("Ungültiger Filmlink.");
        var slug = match.Groups[1].Value;
        var url = new Uri(new Uri(BaseUrl), $"../movies/{slug}.json?d=www&l=de-DE");
        using var doc = JsonDocument.Parse(await Fetch(url.AbsoluteUri, token));
        var post = doc.RootElement;
        if (post.ValueKind != JsonValueKind.Object || !post.TryGetProperty("slug", out var value)
            || value.ValueKind != JsonValueKind.String || value.GetString() != slug)
            throw new InvalidDataException();
        return post.Clone();
    }

    // Share rate limits and Retry-After between category sync and individual imports.
    private readonly SemaphoreSlim _requests = new(1, 1);
    private async Task<byte[]> Fetch(string url, CancellationToken token)
    {
        await _requests.WaitAsync(token);
        try { return await FetchCore(url, token); }
        finally { _requests.Release(); }
    }

    private async Task<byte[]> FetchCore(string url, CancellationToken token)
    {
        _cache.TryGetValue<Cached>(url, out var cached);
        using var client = factory.CreateClient("NetzkinoView.Capi");
        client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        for (int attempt = 0; ; attempt++)
        {
            var wait = _next - clock.GetUtcNow();
            if (wait > TimeSpan.FromMinutes(2)) throw new HttpRequestException("Backoff");
            if (wait > TimeSpan.Zero) await Task.Delay(wait, clock, token);
            token.ThrowIfCancellationRequested();
            _next = clock.GetUtcNow().AddSeconds(1);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (cached?.Etag != null) request.Headers.IfNoneMatch.Add(cached.Etag);
            request.Headers.IfModifiedSince = cached?.Modified;
            try
            {
                using var response = await client.SendAsync(request, token);
                if (response.StatusCode == HttpStatusCode.NotModified && cached != null) return cached.Data;
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var bytes = await response.Content.ReadAsByteArrayAsync(token);
                    if (response.Headers.ETag != null || response.Content.Headers.LastModified != null)
                        _cache.Set(url, new Cached(bytes, response.Headers.ETag, response.Content.Headers.LastModified),
                            new MemoryCacheEntryOptions { Size = bytes.Length, AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(2) });
                    else _cache.Remove(url);
                    return bytes;
                }

                var retry = response.Headers.RetryAfter;
                var until = retry?.Date ?? clock.GetUtcNow() + (retry?.Delta ?? TimeSpan.Zero);
                if (until > _next) _next = until;
                if (((int)response.StatusCode < 500 && (int)response.StatusCode is not (408 or 429)) || attempt == 2)
                    throw new HttpRequestException("HTTP", null, response.StatusCode);
            }
            catch (HttpRequestException e) when (attempt < 2 && e.StatusCode == null) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && attempt < 2) { }

            var backoff = clock.GetUtcNow().AddSeconds((1 << attempt) + Random.Shared.NextDouble());
            if (backoff > _next) _next = backoff;
        }
    }

    private static int? Number(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null) return null;
        return int.TryParse(field.ToString(), out int n) ? n : throw new InvalidDataException();
    }

    public async Task<CategoryBatch> ReadAsync(string slug, CancellationToken token)
    {
        if (!Sources.Contains(slug)) throw new ArgumentOutOfRangeException(nameof(slug));
        var posts = new Dictionary<long, JsonElement>();
        int pages = 1, bytes = 0, id = 0;
        int? expected = null;
        for (int page = 1; page <= pages; page++)
        {
            var url = BaseUrl + slug + ".json?d=www&l=de-DE" + (page == 1 ? "" : "&page=" + page);
            try
            {
                var response = await Fetch(url, token);
                bytes += response.Length;
                if (bytes > 16 * 1024 * 1024) throw new InvalidDataException();
                using var doc = JsonDocument.Parse(response);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _)
                    || !root.TryGetProperty("posts", out var items) || items.ValueKind != JsonValueKind.Array
                    || items.GetArrayLength() == 0) throw new InvalidDataException();
                var category = Number(root, "id") ?? 0;
                var count = Number(root, "post_count");
                if (page == 1)
                {
                    id = category;
                    expected = count;
                    pages = Number(root, "pages") ?? 1;
                    if (pages is < 1 or > 5 || id <= 0) throw new InvalidDataException();
                }
                if (category != id || (pages > 1 && (Number(root,"page") != page ||
                    Number(root,"pages") != pages || count != expected))) throw new InvalidDataException();
                var before = posts.Count;
                foreach (var post in items.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    var film = Film.Parse(post);
                    if (film.Categories.Length == 0 || !post.TryGetProperty("custom_fields", out var fields)
                        || fields.ValueKind != JsonValueKind.Object || !fields.EnumerateObject().Any())
                        throw new InvalidDataException();
                    if (!posts.TryGetValue(film.Id, out var old) || Catalog.Modified(post) > Catalog.Modified(old))
                        posts[film.Id] = post.Clone();
                    if (posts.Count > 5000) throw new InvalidDataException();
                }
                if (posts.Count == before || (page == pages && expected.HasValue && expected != posts.Count))
                    throw new InvalidDataException();
            }
            catch (Exception e) when (e is InvalidDataException or JsonException)
            {
                _cache.Remove(url);
                throw;
            }
        }
        return new(id, posts, bytes);
    }
}
