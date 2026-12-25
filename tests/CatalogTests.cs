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
    }
}
