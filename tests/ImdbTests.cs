using System.IO.Compression;
using System.Reflection;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Providers;
using System.Text;
using Jellyfin.Plugin.NetzkinoView;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class ImdbTests : IDisposable
{
    private readonly string _path = Directory.CreateTempSubdirectory("NkImdb-").FullName;
    private readonly Catalog _db;
    private const string Ratings = "tconst\taverageRating\tnumVotes\n";
    private const string Basics = "tconst\ttitleType\tprimaryTitle\toriginalTitle\tisAdult\tstartYear\tendYear\truntimeMinutes\tgenres\n";
    private const string Scores = Ratings + "tt001\t7.1\t12345\ntt002\t8.9\t500\ntt003\t\\N\t\\N\ntt004\t9.5\t999999\n";
    private const string Info = Basics + "tt001\tmovie\tTest\tÉté\t0\t2004\t\\N\t92\tDrama\n" +
        "tt002\tshort\tB\t\\N\t0\t\\N\t\\N\t\\N\t\\N\n";
    private const string Films = """
        [{"id":1,"title":"Z","custom_fields":{"IMDb-Link":"tt001","Jahr":2000}},
         {"id":2,"title":"B","custom_fields":{"IMDb-Link":"tt002"}},
         {"id":3,"title":"C","custom_fields":{"IMDb-Link":"tt003"}},
         {"id":4,"title":"A","custom_fields":{"IMDb-Link":"tt001"}},
         {"id":5,"title":"D"}]
        """;

    public ImdbTests()
    {
        _db = new Catalog(_path);
        _db.Initialize();
    }

    public void Dispose() => Directory.Delete(_path, true);

    private Task Import(string posts = Films) => _db.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(posts)), default);
    private static byte[] Zip(string text)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest))
            gzip.Write(Encoding.UTF8.GetBytes(text));
        return buffer.ToArray();
    }

    private Task Enrich(string scores = Scores, byte[]? info = null) =>
        _db.EnrichAsync(async (wanted, token) =>
        {
            await ImdbDataset.ReadAsync(new MemoryStream(Zip(scores)), false, wanted, token);
            await ImdbDataset.ReadAsync(new MemoryStream(info ?? Zip(Info)), true, wanted, token);
        }, default);

    private MoviePage Find(BrowseQuery query) =>
        _db.Browse(query, new PluginConfiguration { EnableImdb = true }, DateTimeOffset.UtcNow);

    [Fact]
    public async Task WatchTitleUsesExactProviderIdAndSurvivesReopeningWithoutImdbImport()
    {
        var manager = DispatchProxy.Create<IProviderManager, MovieProvider>();
        var lookup = new WatchTitleLookup(_db, manager, NullLogger<WatchTitleLookup>.Instance);
        Assert.Null(await lookup.ResolveAsync("tt001", false, default));
        var owner = Guid.NewGuid();
        _db.SetSubscription("tt001", owner, "auto", "test");
        var item = await lookup.ResolveAsync("tt001", false, default);
        Assert.Equal("Testfilm", item!.Title);
        Assert.Equal(1989, item.Year);
        Assert.Null(item.FilmId);
        Assert.Null(item.ImdbTitle);
        _db.Initialize();
        Assert.Equal("Testfilm", (await lookup.ResolveAsync("tt001", true, default))!.Title);
        Assert.Equal(1, ((MovieProvider)(object)manager).Calls);
        await Enrich();
        var enriched = Assert.Single(_db.Subscriptions(true));
        Assert.Equal("Été", enriched.ImdbTitle);
        Assert.Null(enriched.Title);
        _db.SetSubscription("tt001", owner, "remove", null);
        _db.SetSubscription("tt001", owner, "watch", null);
        Assert.Null(Assert.Single(_db.Subscriptions()).Title);
    }

    public class MovieProvider : DispatchProxy
    {
        public int Calls;
        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            Calls++;
            var query = Assert.IsType<RemoteSearchQuery<MovieInfo>>(args![0]);
            Assert.Equal("tt001", query.SearchInfo.ProviderIds["Imdb"]);
            return Task.FromResult<IEnumerable<RemoteSearchResult>>([
                new() { Name = "Falscher Film", ProviderIds = new() { ["Imdb"] = "tt002" } },
                new() { Name = "Testfilm", ProductionYear = 1989, ProviderIds = new() { ["Imdb"] = "tt001" } }
            ]);
        }
    }

    [Fact]
    public async Task WatchOnlyIdsAreIdentifiedWithoutANetzkinoEntry()
    {
        _db.SetSubscription("tt001",Guid.NewGuid(),"auto","test");
        Assert.Equal(1,_db.ImdbStatus().Titles);
        await Enrich();
        var item = Assert.Single(_db.Subscriptions(true));
        Assert.Null(item.FilmId);
        Assert.Equal("Été",item.ImdbTitle);
        Assert.Equal(2004,item.Year);
        Assert.Equal(12345L,item.Votes);
        Assert.Null(Assert.Single(_db.Subscriptions()).ImdbTitle);
    }

    [Fact]
    public async Task AddingAnEntryMidImportDoesNotDiscardOtherTitles()
    {
        await Import();
        await _db.EnrichAsync((titles,_) =>
        {
            titles["tt001"].OriginalTitle = "Test";
            _db.SetSubscription("tt004",Guid.NewGuid(),"auto","test");
            return Task.CompletedTask;
        },default);
        Assert.False(Assert.Single(_db.Subscriptions(true)).LookedUp);
        Assert.Equal("Test",Find(new(){FilmId=1}).Items.Single().OriginalTitle);
    }

    [Fact]
    public async Task PopularityBalancesRatingsAndVotesAndExcludesUnknownsFromFilter()
    {
        await Import();
        await Enrich();
        var ranked = Find(new() { Sort="popular" });
        Assert.Equal("tt001",ranked.Items[0].Imdb);
        Assert.Equal("tt002",ranked.Items[2].Imdb);
        Assert.Null(ranked.Items[^1].Popularity);
        Assert.Equal(2,Find(new() { MinPopularity=6.5 }).Total);
        Assert.Equal(3,Find(new() { MinPopularity=0 }).Total);
    }

    [Fact]
    public async Task RelevantIdsOnlyAndNoOverwrites()
    {
        await Import();
        await Enrich();
        Assert.Equal(3, _db.ImdbStatus().Titles);
        Assert.Equal(2, _db.ImdbStatus().Rated);
        Assert.NotNull(_db.ImdbStatus().Completed);
        var card = Assert.Single(Find(new() { Search = "Z" }).Items);
        Assert.Equal(2000, card.Year);
        Assert.Equal(2004, card.ImdbYear);
        Assert.Equal("Été", card.OriginalTitle);
        Assert.Equal("movie", card.TitleType);
        Assert.Equal(92, card.Minutes);
        Assert.Equal(7.1, card.Rating);
        Assert.Equal(12345L, card.Votes);
        Assert.Null(Assert.Single(Find(new() { Search = "tt002" }).Items).Minutes);
        await Import();
        Assert.Equal(3, Find(new() { RatingStatus="rated" }).Total);
        using var db = new SqliteConnection($"Data Source={Path.Combine(_path, "netzkinoview.db")};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM imdb_titles";
        Assert.Equal(3L, cmd.ExecuteScalar());
    }

    [Fact]
    public async Task DefaultOrderFiltersAndOptIn()
    {
        await Import();
        await Enrich();
        Assert.Equal(new long[] { 4,1,2,3,5 }, Find(new()).Items.Select(x => x.Id));
        Assert.Equal(2, Find(new() { Sort="rating" }).Items.First().Id);
        Assert.Equal(2, Find(new() { MinVotes=12345, MinRating=7.1 }).Total);
        Assert.Equal(0, Find(new() { MinVotes=1000, MinRating=8 }).Total);
        Assert.Equal(2, Find(new() { RatingStatus="unknown" }).Total);
        Assert.Equal(3, Find(new() { MinVotes=0 }).Total);
        Assert.False(new PluginConfiguration().EnableImdb);
        Assert.All(_db.Browse(new(), new(), DateTimeOffset.UtcNow).Items, f => Assert.Null(f.Rating));
    }

    [Fact]
    public async Task AtomicWhenSecondFileTruncatedOrCorrupt()
    {
        await Import();
        await Enrich();
        var last = _db.ImdbStatus();
        foreach (var broken in new[] { Zip(Info)[..^3], Zip(Info)[..^12], Zip("wrong\nabc"), new byte[] {1,2,3} })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Enrich(Scores.Replace("7.1","5.0"), broken));
            Assert.Equal(last, _db.ImdbStatus());
            Assert.Equal(7.1, Find(new()).Items[0].Rating);
        }
    }

    [Theory]
    [InlineData("10.1","123")]
    [InlineData("NaN","123")]
    [InlineData("7.4","-1")]
    [InlineData("7,9","400")]
    public async Task InvalidValuesAreRejected(string score, string votes)
    {
        await Import();
        await Assert.ThrowsAsync<InvalidDataException>(() => Enrich(Ratings + $"tt001\t{score}\t{votes}\n"));
        Assert.Null(_db.ImdbStatus().Completed);
    }

    [Fact]
    public async Task RejectsChangedCatalogAndCancellation()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Enrich());
        await Import();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _db.EnrichAsync((_,_) => Import("""[{"id":6,"title":"F","custom_fields":{"IMDb-Link":"tt006"}}]"""), default));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _db.EnrichAsync((_,ct) => Task.FromCanceled(ct), cancel.Token));
        Assert.Null(_db.ImdbStatus().Completed);
    }

    [Fact]
    public async Task StreamingAcrossManyBuffers()
    {
        await Import();
        await Enrich("\uFEFF" + Ratings + string.Concat(Enumerable.Repeat("tt8888\t5.2\t900\r\n", 80000))
            + "tt001\t6.4\t1000");
        Assert.Equal(6.4, Find(new()).Items.First().Rating);
    }

    [Fact]
    public async Task OptInAndSingleFlightWithSimulatedHttp()
    {
        await Import();
        bool enabled = false;
        using var factory = new DatasetFactory();
        var service = new ImdbService(_db, factory, NullLogger<ImdbService>.Instance, () => enabled);
        Assert.Throws<InvalidOperationException>(() => { _ = service.Start(); });
        Assert.Empty(factory.Urls);
        enabled = true;
        var first = service.Start();
        Assert.Same(first, service.Start());
        factory.Resume.SetResult();
        Assert.Equal("Success", await first);
        Assert.Equal(100, service.Percent);
        Assert.Equal(new[] { "https://datasets.imdbws.com/title.ratings.tsv.gz",
            "https://datasets.imdbws.com/title.basics.tsv.gz" }, factory.Urls);
        var snapshot = _db.ImdbStatus();
        factory.Fail = true;
        Assert.Equal("Network", await service.Start());
        Assert.Equal(snapshot, _db.ImdbStatus());
        await service.StopAsync(default);
    }

    private sealed class DatasetFactory : HttpMessageHandler, IHttpClientFactory
    {
        public readonly List<string> Urls = [];
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Fail;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Resume.Task.WaitAsync(token);
            var url = request.RequestUri!.AbsoluteUri;
            Urls.Add(url);
            if (Fail) return new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent);
            return new HttpResponseMessage { Content = new ByteArrayContent(Zip(url.Contains("ratings") ? Scores : Info)) };
        }
    }

    [Fact]
    public async Task UpgradeVersionTwo()
    {
        await Import();
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_path, "netzkinoview.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE downloads; DROP TABLE library_matches; DROP TABLE library_status; DROP TABLE imdb_titles; DROP TABLE imdb_status; PRAGMA user_version=2";
            cmd.ExecuteNonQuery();
        }
        _db.Initialize();
        Assert.True(File.Exists(Path.Combine(_path, "netzkinoview-v2.backup.db")));
        Assert.Equal(5, Find(new()).Total);
        await Enrich();
        Assert.Equal(2, _db.ImdbStatus().Rated);
    }
}
