using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.NetzkinoView;
using MediaBrowser.Model.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class SyncTests : IDisposable
{
    private readonly string _path = Directory.CreateTempSubdirectory("NkSync-").FullName;
    private readonly Catalog _db;
    private readonly FakeHttp _http = new();
    private readonly NetzkinoClient _client;
    private readonly SyncCoordinator _sync;

    public SyncTests()
    {
        _db = new Catalog(_path);
        _db.Initialize();
        _client = new(_http, new Clock());
        _sync = new(_db, _client, NullLogger<SyncCoordinator>.Instance);
    }

    public void Dispose()
    {
        _client.Dispose();
        _http.Dispose();
        Directory.Delete(_path, true);
    }

    private sealed class Clock : TimeProvider
    {
        private int _seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Interlocked.Add(ref _seconds, 10));
    }

    private sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public string ExpectedPrefix = NetzkinoClient.BaseUrl;
        public Func<HttpRequestMessage, int, HttpResponseMessage> Respond = (_, _) => Batch(1);
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.StartsWith(ExpectedPrefix, request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Respond(request, ++Calls));
        }
    }

    [Fact]
    public async Task DirectLinkImportsWithoutCategoryAndIgnoresTracking()
    {
        _http.ExpectedPrefix = "https://api.netzkino.de.simplecache.net/capi-2.0a/movies/ice-storm.json?d=www&l=de-DE";
        _http.Respond = (request, _) => {
            Assert.Equal(_http.ExpectedPrefix, request.RequestUri!.AbsoluteUri);
            return Json("""{"id":1005480,"slug":"ice-storm","title":"Ice Storm"}""");
        };
        var movie = await _client.ReadMovieAsync("https://www.netzkino.de/details/ice-storm/?utm=test", default);
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new[] { movie }));
        await _db.ImportAsync(input, default);
        Assert.Single(_db.Browse(new BrowseQuery { FilmId = 1005480 }, new(), DateTimeOffset.UtcNow).Items);
        Assert.Empty(_db.Browse(new BrowseQuery { FilmId = 1 }, new(), DateTimeOffset.UtcNow).Items);
        _http.Respond = (_, _) => Json("""{"slug":"other"}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => _client.ReadMovieAsync("https://netzkino.de/details/ice-storm", default));
    }

    [Theory]
    [InlineData("https://netzkino.de.example.org/details/film")]
    [InlineData("http://netzkino.de/details/film")]
    [InlineData("https://netzkino.de/details/..%2fother")]
    public async Task RejectsInvalidLinksBeforeRequest(string link)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _client.ReadMovieAsync(link, default));
        Assert.Equal(0, _http.Calls);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static HttpResponseMessage Batch(int id, string title = "Titel", int page = 1, int pages = 1) =>
        Json(JsonSerializer.Serialize(new
        {
            id = 1, page, pages, post_count = pages,
            posts = new[] { new { id, title, categories = new[] { 1 }, custom_fields = new { drm = false } } }
        }));

    [Fact]
    public async Task InitialSyncDeduplicatesAndTracksChanges()
    {
        var task = new CatalogSyncTask(_sync);
        var trigger = Assert.Single(task.GetDefaultTriggers());
        Assert.Equal(TaskTriggerInfoType.DailyTrigger, trigger.Type);
        await task.ExecuteAsync(new Progress<double>(), default);
        Assert.Equal(18, _http.Calls);
        var first = _db.LatestSync()!;
        Assert.Equal(1, first.Added);
        Assert.Equal(1, _db.Browse(new() { Change = "new" }, new(), DateTimeOffset.UtcNow).Total);
        Assert.Equal(1, first.Seen);
        Assert.NotNull(first.LastSuccess);
        Assert.Equal("Success", await _sync.Start().Completion);
        Assert.Equal(0, _db.LatestSync()!.Updated);
        _http.Respond = (_, _) => Batch(1, "Neu");
        await _sync.Start().Completion;
        Assert.Equal(1, _db.LatestSync()!.Updated);
        Assert.Equal(1, _db.Browse(new() { Change = "updated" }, new(), DateTimeOffset.UtcNow).Total);
        Assert.Equal(0, _db.Browse(new() { Change = "new" }, new(), DateTimeOffset.UtcNow).Total);
        Assert.Equal("Neu", Assert.Single(_db.Browse(new(), new(), DateTimeOffset.UtcNow).Items).Title);
    }

    [Fact]
    public async Task PartialFailureAndMissingNeverDelete()
    {
        await _sync.Start().Completion;
        var success = _db.LatestSync()!.LastSuccess;
        _http.Respond = (_, n) => n % 2 == 0 ? Batch(2) : Json("{\"error\":\"no such cat\"}");
        Assert.Equal("Partial", await _sync.Start().Completion);
        Assert.Equal(9, _db.LatestSync()!.Failures.Length);
        Assert.Equal(success, _db.LatestSync()!.LastSuccess);
        _http.Respond = (_, _) => Json("{\"id\":1,\"posts\":[]}");
        Assert.Equal("Failed", await _sync.Start().Completion);
        Assert.Equal(success, _db.LatestSync()!.LastSuccess);
        _http.Respond = (_, _) => Batch(2);
        await _sync.Start().Completion;
        Assert.Equal(0, _db.LatestSync()!.Missing);
        await _sync.Start().Completion;
        Assert.Equal(1, _db.LatestSync()!.Missing);
        Assert.Equal(1, _db.Browse(new() { Change = "missing" }, new(), DateTimeOffset.UtcNow).Total);
        Assert.Equal(2, _db.Status("DE", 30, DateTimeOffset.UtcNow).Films);
    }

    [Fact]
    public async Task SharedRunCancellationAndWriterLock()
    {
        using var blocking = new NetzkinoClient(_http, TimeProvider.System);
        var sync = new SyncCoordinator(_db, blocking, NullLogger<SyncCoordinator>.Instance);
        var first = sync.Start();
        Assert.Same(first, sync.Start());
        await Assert.ThrowsAsync<ImportBusyException>(() => _db.ImportAsync(Stream.Null, default));
        sync.Cancel();
        Assert.Equal("Cancelled", await first.Completion);
        Assert.Equal(0, _db.Status("DE", 30, DateTimeOffset.UtcNow).Films);
        Assert.Equal("Success", await _sync.Start().Completion);
    }

    [Fact]
    public async Task ConditionalCacheAndRetryLimit()
    {
        _http.Respond = (req, n) =>
        {
            if (n == 1) return new(HttpStatusCode.TooManyRequests);
            if (n == 2)
            {
                var response = Batch(1);
                response.Headers.ETag = new("\"validated\"");
                return response;
            }
            Assert.NotEmpty(req.Headers.IfNoneMatch);
            return new(HttpStatusCode.NotModified);
        };
        await _client.ReadAsync("actionkino", default);
        Assert.Single((await _client.ReadAsync("actionkino", default)).Posts);
        Assert.Equal(3, _http.Calls);
        _http.Respond = (_, _) => new(HttpStatusCode.ServiceUnavailable);
        await Assert.ThrowsAsync<HttpRequestException>(() => _client.ReadAsync("dramakino", default));
        Assert.Equal(6, _http.Calls);
    }

    [Fact]
    public async Task RejectRepeatedPagesAndIncompleteLists()
    {
        _http.Respond = (_, n) => Batch(1, page:n, pages:2);
        await Assert.ThrowsAsync<InvalidDataException>(() => _client.ReadAsync("actionkino", default));
        Assert.Equal(2, _http.Calls);
        _http.Respond = (_, n) => Batch(n, page:n-2, pages:2);
        Assert.Equal(2, (await _client.ReadAsync("actionkino", default)).Posts.Count);
        _http.Respond = (_, _) => Batch(1, pages:6);
        await Assert.ThrowsAsync<InvalidDataException>(() => _client.ReadAsync("actionkino", default));
    }

    [Fact]
    public async Task RejectsTruncatedAndErrorPayloads()
    {
        foreach (var body in new[] { "{", "{}", "{\"id\":1,\"posts\":[{}]}",
            "{\"id\":1,\"post_count\":22,\"posts\":[{\"id\":2,\"title\":\"A\",\"categories\":[1],\"custom_fields\":{\"drm\":false}}]}" })
        {
            _http.Respond = (_, _) => Json(body);
            Assert.Equal("Failed", await _sync.Start().Completion);
            Assert.Null(_db.LatestSync()!.LastSuccess);
        }
    }

    [Fact]
    public async Task AliasMismatchCannotAdvanceMissingCounter()
    {
        _http.Respond = (_, n) => Batch(n == 1 ? 1 : 2);
        Assert.Equal("Partial", await _sync.Start().Completion);
        Assert.Null(_db.LatestSync()!.LastSuccess);
        Assert.Equal(17, _db.LatestSync()!.Failures.Length);
    }

    [Fact]
    public async Task MigratesVersionOneAndKeepsLocalFilm()
    {
        await _db.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes("[{\"id\":10,\"title\":\"Lokal\"}]")), default);
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_path, "netzkinoview.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE downloads; DROP TABLE library_matches; DROP TABLE library_status; DROP TABLE imdb_titles; DROP TABLE imdb_status; DROP TABLE sync_categories; DROP TABLE sync_runs; ALTER TABLE films DROP COLUMN misses; PRAGMA user_version=1";
            cmd.ExecuteNonQuery();
        }
        var migrated = new Catalog(_path);
        migrated.Initialize();
        Assert.True(File.Exists(Path.Combine(_path, "netzkinoview-v1.backup.db")));
        Assert.Equal(1, migrated.Status("DE", 30, DateTimeOffset.UtcNow).Films);
        Assert.Null(migrated.LatestSync());
    }

    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("NETZKINO_LIVE") != "1")
                Skip = "Separater Live-Test mit NETZKINO_LIVE=1";
        }
    }

    [LiveFact]
    [Trait("Category", "Live")]
    public async Task LiveKnownCategories()
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var client = new NetzkinoClient(new LiveFactory(handler), TimeProvider.System);
        var coordinator = new SyncCoordinator(_db, client, NullLogger<SyncCoordinator>.Instance);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var state = await coordinator.Start(limit.Token).Completion;
        var report = _db.LatestSync()!;
        Console.WriteLine(JsonSerializer.Serialize(report));
        Assert.True(state == "Success", string.Join(", ", report.Failures));
        Assert.True(report.Seen > 0);
    }

    private sealed class LiveFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { Timeout = TimeSpan.FromSeconds(15) };
    }
}
