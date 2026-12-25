using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.NetzkinoView;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using Xunit;

public sealed class CatalogTests : IDisposable
{
    private readonly string _path = Directory.CreateTempSubdirectory("NetzkinoView-").FullName;
    private readonly Catalog _db;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-25T15:24:00Z");
    private const string One = """
        [{"id":1,"title":"Film","categories":[3,3],"custom_fields":{"drm":false}}]
        """;

    public CatalogTests()
    {
        _db = new Catalog(_path);
        _db.Initialize();
    }

    public void Dispose() => Directory.Delete(_path, true);

    private Task Import(string input, CancellationToken token = default) =>
        _db.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(input)), token);

    private Snapshot Status() => _db.Status("DE", 30, Now);

    [Fact]
    public void AdminPageAndAuthorization()
    {
        var config = new PluginConfiguration();
        Assert.Equal("DE", config.Country);
        Assert.Equal(30, config.ExpiryDays);
        config.Country = "at";
        config.ExpiryDays = -10;
        Assert.Equal("AT", config.Country);
        Assert.Equal(1, config.ExpiryDays);
        Assert.Equal(Policies.RequiresElevation,
            typeof(CatalogController).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        using var html = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.NetzkinoView.config.html");
        Assert.NotNull(html);
        Assert.Contains("NetzkinoView/Import", new StreamReader(html).ReadToEnd());
    }

    [Fact]
    public async Task AdminImportAcceptsRawJsonAndRejectsErrors()
    {
        var http = new DefaultHttpContext();
        var api = new CatalogController(_db, NullLogger<CatalogController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(One));
        Assert.IsType<NoContentResult>(await api.Import(default));
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("[]"));
        Assert.IsType<BadRequestObjectResult>(await api.Import(default));
        Assert.Equal(1, Status().Films);
    }

    [Fact]
    public void NormalizesMixedValues()
    {
        var film = Film.Parse(JsonSerializer.Deserialize<JsonElement>("""
            {"id":"7","title":" Titel ","categories":4,"properties":"avod","custom_fields":{
            "Stars":["A, B","A"],"Jahr":["2004"],"drm":[false],"FSK":0,"IMDb-Link":"http:/www.imdb.com/title/tt0372824",
            "Streaming":[""],"Regisseur":null,"activeCountries":"DE, AT","unknown":"other"}}
            """));
        Assert.Equal("Titel", film.Title);
        Assert.Equal(2004, film.Year);
        Assert.Equal(0, film.Fsk);
        Assert.False(film.Drm);
        Assert.Equal("tt0372824", film.Imdb);
        Assert.Equal(new[] { "A", "B" }, film.Stars);
        Assert.Equal(new[] { "DE", "AT" }, film.Countries);
        Assert.Null(film.Streaming);
        Assert.Null(film.Director);
    }

    [Fact]
    public async Task DuplicateIdsMergeMembershipAndRefreshOnlyIncludedPosts()
    {
        await Import("\uFEFF" + """
            [{"id":1,"title":"Alt","categories":[1,2]},{"id":1,"title":"Neu","categories":[2,3]},
             {"id":2,"title":"Zwei","categories":4}]
            """);
        Assert.Equal(2, Status().Films);
        Assert.Equal(4, Status().Links);
        Assert.Equal(2, Status().UnknownDrm);
        await Import(One);
        Assert.Equal(2, Status().Films);
        Assert.Equal(2, Status().Categories);
        Assert.Equal(2, Status().Links);
        Assert.Equal(1, Status().UnknownDrm);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[{\"id\":2,\"title\":\"Zwei\"},{}]")]
    [InlineData("[{\"id\":2,\"title\":\"Zwei\"},")]
    [InlineData("[{\"id\":0,\"title\":\"Null\"}]")]
    public async Task RejectedImportPreservesSnapshot(string input)
    {
        await Import(One);
        var before = Status();
        var error = await Record.ExceptionAsync(() => Import(input));
        Assert.True(error is JsonException or InvalidDataException);
        Assert.Equal(before, Status());
    }

    [Fact]
    public async Task LicenseBoundariesAndMissingFields()
    {
        await Import("""
            [{"id":1,"title":"A","custom_fields":{"activeCountries":"DE","licenseStart":"2026-12-25T16:24:00+01:00","licenseEnd":"2027-01-24T15:24:00Z"}},
            {"id":2,"title":"B","custom_fields":{"activeCountries":["AT"],"licenseStart":"2025-01-01","licenseEnd":"2026-12-25T15:24:00Z"}},
            {"id":3,"title":"C","custom_fields":{"licenseEnd":"unbekannt"}}]
            """);
        Assert.Equal(1, Status().Licensed);
        Assert.Equal(1, Status().Expiring);
        Assert.Equal(0, _db.Status("DE", 29, Now).Expiring);
        Assert.Equal(1, _db.Status("AT", 1, Now).Licensed);
        Assert.Equal(0, _db.Status("AT", 1, Now.AddMilliseconds(1)).Licensed);
    }

    [Fact]
    public async Task ConcurrentImportAndCancellation()
    {
        await Import(One);
        var before = Status();
        using var cancel = new CancellationTokenSource();
        var pipe = new System.IO.Pipelines.Pipe();
        await using var input = pipe.Reader.AsStream();
        var running = _db.ImportAsync(input, cancel.Token);
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("[{\"id\":2,\"title\":\"Neu\"},"));
        await Assert.ThrowsAsync<ImportBusyException>(() => Import(One));
        Assert.Equal(before, Status());
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await pipe.Writer.CompleteAsync();
        Assert.Equal(before, Status());
        await Import(One);
    }

    [Fact]
    public void NewerSchemaIsRefused()
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(_path, "netzkinoview.db")};Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version=9";
        cmd.ExecuteNonQuery();
        var next = new Catalog(_path);
        Assert.Throws<InvalidDataException>(next.Initialize);
        Assert.False(next.Ready);
    }

    [Fact]
    public async Task SearchAndCombineFilters()
    {
        await Import("""
            [{"id":1,"title":"Über den Wolken","genres":["Drama","Music"],"properties":["avod","fast"],
              "custom_fields":{"Jahr":2001,"Regisseur":"André","Stars":"Élodie, Ida","FSK":0,
              "drm":false,"IMDb-Link":"tt12345","activeCountries":"DE","licenseStart":"2026-01-01","licenseEnd":"2026-12-30"}},
             {"id":2,"title":"Zwei","genres":["Dramatik"],"custom_fields":{"Jahr":2000,"drm":true}},
             {"id":3,"title":"A","content":"<script>test</script>"}]
            """);
        MoviePage Find(BrowseQuery q) => _db.Browse(q, new(), Now);
        foreach (var phrase in new[] { "uber", "ANDRE", "elodie", "ida", "tt12345" })
            Assert.Equal(1, Assert.Single(Find(new() { Search = phrase }).Items).Id);
        var result = Find(new() { Genre="Drama", Offer="fast", License="active", Fsk=0, Drm="no", FromYear=2001, ToYear=2001 });
        Assert.Equal("expiring", Assert.Single(result.Items).License);
        Assert.Equal(3, result.Genres.Length);
        Assert.Empty(Find(new() { Search="%' OR 1=1 --" }).Items);
        Assert.Empty(Find(new() { Genre="Drama", Drm="yes" }).Items);
        Assert.Equal(3, Assert.Single(Find(new() { Drm="unknown" }).Items).Id);
        Assert.Equal(2, Find(new() { License="unknown" }).Total);
        Assert.Equal(0, _db.Browse(new() { License="active" }, new() { Country="AT" }, Now).Total);
        Assert.Equal(1, Find(new() { Sort="newest" }).Items[0].Id);
        Assert.Equal(2, Find(new() { Sort="oldest" }).Items[0].Id);
        Assert.Equal(1, Find(new() { Sort="expiry" }).Items[0].Id);
        Assert.Equal(3, Find(new() { Sort="title" }).Items[0].Id);
        Assert.Equal(2, Find(new() { Sort="reverse" }).Items[0].Id);
    }

    [Theory]
    [InlineData("https://d3owf1x34yi7gd.cloudfront.net/image/a.jpg", true)]
    [InlineData("https://pmd.bilder.netzkino.de/bilder/a.jpg", true)]
    [InlineData("https://pmd.bilder.netzkino.de.example.org/bilder/a.jpg", false)]
    [InlineData("https://pmd.bilder.netzkino.de/bilder/../x.jpg", false)]
    [InlineData("https://pmd.bilder.netzkino.de:444/bilder/x.jpg", false)]
    [InlineData("https://pmd.bilder.netzkino.de/bilder/x.svg", false)]
    [InlineData("http://pmd.bilder.netzkino.de/bilder/a.jpg", false)]
    public void PosterAllowList(string thumbnail, bool valid)
    {
        Assert.Equal(valid, Catalog.PosterUri(JsonSerializer.SerializeToElement(new { thumbnail })) != null);
    }

    [Fact]
    public async Task PosterEndpointHandlesMissingAndInvalidImages()
    {
        await Import("""
            [{"id":1,"title":"Film","thumbnail":"https://pmd.bilder.netzkino.de/bilder/test.jpg"}]
            """);
        var api = new CatalogController(_db, NullLogger<CatalogController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var factory = new PosterClient();
        Assert.IsType<NotFoundResult>(await api.Poster(2, factory, default));
        Assert.IsType<NotFoundResult>(await api.Poster(1, factory, default));
        factory.Bytes = new byte[] { 255, 216, 255, 217 };
        Assert.IsType<OkObjectResult>(await api.Poster(1, factory, default));
        factory.Bytes = new byte[4 * 1024 * 1024 + 1];
        Assert.Equal(502, Assert.IsType<StatusCodeResult>(await api.Poster(1, factory, default)).StatusCode);
    }

    private sealed class PosterClient : HttpMessageHandler, IHttpClientFactory
    {
        public byte[] Bytes { get; set; } = "<html>"u8.ToArray();
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://pmd.bilder.netzkino.de/bilder/test.jpg", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(Bytes) });
        }
    }

    [Fact]
    public async Task PagingIsStableForDuplicateTitles()
    {
        await Import(JsonSerializer.Serialize(Enumerable.Range(1, 25).Select(id => new { id, title = "A" })));
        var first = _db.Browse(new(), new(), Now);
        var last = _db.Browse(new() { Page = 99 }, new(), Now);
        Assert.Equal(24, first.Items.Count);
        Assert.Equal(2, last.Page);
        Assert.Equal(25, Assert.Single(last.Items).Id);
    }

    [Fact]
    [Trait("Category", "LocalSnapshot")]
    public async Task CompleteSnapshotTwiceAndReopen()
    {
        var file = Path.GetFullPath("../../../../netzkino.json", AppContext.BaseDirectory);
        for (int i = 0; i < 2; i++)
        {
            await using var stream = File.OpenRead(file);
            await _db.ImportAsync(stream, default);
            Assert.Equal(767, Status().Films);
            Assert.Equal(350, Status().Categories);
            Assert.Equal(7840, Status().Links);
            Assert.Equal(767, Status().Licensed);
            Assert.Equal(93, Status().Expiring);
            Assert.Equal(0, Status().UnknownDrm);
        }

        var reopened = new Catalog(_path);
        reopened.Initialize();
        Assert.Equal(Status(), reopened.Status("DE", 30, Now));
        MoviePage Find(BrowseQuery query) => reopened.Browse(query, new(), Now);
        Assert.Equal(381, Find(new() { Genre="Drama" }).Total);
        Assert.Equal(673, Find(new() { Drm="no", Offer="avod", License="active" }).Total);
        Assert.Equal(93, Find(new() { License="expiring" }).Total);
        var film = Assert.Single(Find(new() { Search="tt0372824" }).Items);
        Assert.Equal("Die Kinder des Monsieur Mathieu", film.Title);
        Assert.NotNull(reopened.FindPoster(film.Id));
        var all = Enumerable.Range(1, 32).SelectMany(p => Find(new() { Page=p }).Items).ToArray();
        Assert.Equal(767, all.Select(f => f.Id).Distinct().Count());
        Assert.All(all, f => Assert.True(f.HasPoster));
    }
}
