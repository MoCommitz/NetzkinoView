using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using Jellyfin.Plugin.NetzkinoView;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class DownloadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("NkDownload-").FullName;
    private readonly Catalog _db;
    private readonly Host _host;
    private readonly Guid _admin = Guid.NewGuid();
    private readonly Responses _http = new();
    private const string Input = """
        [{"id":7,"title":"Testfilm","properties":["avod"],"custom_fields":{
        "Jahr":2000,"Streaming":"Test Studio/Test","IMDb-Link":"tt00123","drm":false,
        "offlineAvailable":30,"licenseStart":"2000-01-01T00:00:00Z","licenseEnd":"2099-12-31T23:59:59Z","activeCountries":["DE"]}}]
        """;

    public DownloadTests()
    {
        _db = new Catalog(_root);
        _db.Initialize();
        _host = new Host(Directory.CreateDirectory(Path.Combine(_root, "Movies")).FullName, _admin);
    }

    private Task Import() => _db.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(Input)), default);
    private DownloadQueue Queue(IDownloadGrants? grants = null) =>
        new(_db, _host, grants ?? new Allowed(), _http, NullLogger<DownloadQueue>.Instance);

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_root, true);
    }

    private sealed class Allowed : IDownloadGrants
    {
        public bool AllowsStorage(Film film, string country, DateTimeOffset now) => film.Id == 7;
    }

    private sealed class Host(string root, Guid admin) : IDownloadHost
    {
        public string Country => "DE";
        public string Selected => "test";
        public bool Enabled = true;
        public bool Indexed = true;
        public int Scans;
        public bool IsAdmin(Guid user) => Enabled && user == admin;
        public IReadOnlyList<DownloadTarget> Targets() => [new("test","Movies",root)];
        public Task ValidateAsync(string path, CancellationToken token)
        {
            Assert.EndsWith(".part", path);
            return Task.CompletedTask;
        }
        public Task<bool> IndexAsync(string path, CancellationToken token)
        {
            Assert.True(File.Exists(path));
            Scans++;
            return Task.FromResult(Indexed);
        }
    }

    private sealed class Responses : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => throw new Exception("Unexpected request");
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(Respond(request));
        }
    }

    private static HttpResponseMessage Reply(byte[] data, string tag = "\"v1\"")
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        r.Headers.ETag = EntityTagHeaderValue.Parse(tag);
        return r;
    }

    private async Task<DownloadJob> Wait(string state)
    {
        for (int i = 0; i < 200; i++)
        {
            var job = _db.Jobs().Concat(_db.Jobs(true)).FirstOrDefault();
            if (job?.State == state) return job;
            await Task.Delay(25);
        }
        throw new TimeoutException("Expected " + state + ", got " + _db.Jobs().FirstOrDefault()?.State);
    }

    [Fact]
    public async Task DeniedByDefaultEvenWithAvodOfflineAndNoDrm()
    {
        await Import();
        var config = new PluginConfiguration();
        var grants = new NetzkinoGrants(() => config.ConfirmDownloadRights);
        using var queue = Queue(grants);
        Assert.Equal(Policies.RequiresElevation, typeof(DownloadsController).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Contains("deaktiviert", queue.Reason(7));
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(7, _admin));
        Assert.Empty(_db.Jobs());
        Assert.Equal(0, _http.Calls);
        var film = _db.DownloadFilm(7)!;
        config.ConfirmDownloadRights = true;
        bool Denied(Film f) => DownloadPolicy.Blocked(f,"DE",DateTimeOffset.UtcNow,grants) != null;
        Assert.True(Denied(film with { Offers = ["avod", "plus-exclusive"] }));
        Assert.False(Denied(film));
        Assert.True(Denied(film with { Drm = true }));
        Assert.True(Denied(film with { Drm = null }));
        Assert.True(Denied(film with { Offers = ["svod"] }));
        Assert.True(Denied(film with { Countries = ["AT"] }));
        Assert.True(Denied(film with { Start = null }));
        Assert.True(Denied(film with { End = 1 }));
    }

    [Fact]
    public async Task RevokingConfirmationBlocksQueuedDownload()
    {
        await Import();
        var config = new PluginConfiguration { ConfirmDownloadRights = true };
        using var queue = Queue(new NetzkinoGrants(() => config.ConfirmDownloadRights));
        Assert.Null(queue.Reason(7));
        queue.Enqueue(7, _admin);
        config.ConfirmDownloadRights = false;
        await queue.StartAsync(default);
        await Wait("Failed");
        Assert.Equal(0, _http.Calls);
        await queue.StopAsync(default);
    }

    [Theory]
    [InlineData("../private")]
    [InlineData("studio/%2e%2e/movie")]
    [InlineData("https://example.org/a")]
    [InlineData("a\\b")]
    [InlineData("/a")]
    [InlineData("a?b")]
    public void RejectsUntrustedSourcePaths(string input) =>
        Assert.Throws<InvalidDataException>(() => DownloadPolicy.Source(input));

    [Fact]
    public async Task SanitizesNamesAndRejectsExistingDestination()
    {
        await Import();
        var film = _db.DownloadFilm(7)!;
        var root = _host.Targets()[0].Root;
        var safe = DownloadPaths.For(root, film with { Title = "../../CON: <file>|*" }, Guid.NewGuid());
        Assert.True(DownloadPaths.Inside(root,safe.Final));
        Assert.Equal(root,Path.GetDirectoryName(safe.Folder));
        Assert.DoesNotContain(":",safe.Name);
        Assert.Contains("Test%20Studio", DownloadPolicy.Source(film.Streaming!).AbsoluteUri);
        Assert.Throws<IOException>(() => DownloadPaths.CheckSpace(root,long.MaxValue));
        var target = DownloadPaths.For(root, film, Guid.NewGuid());
        Directory.CreateDirectory(target.Folder);
        await File.WriteAllTextAsync(target.Final,"keep");
        using var queue = Queue();
        Assert.Throws<IOException>(() => queue.Enqueue(7,_admin));
        Assert.Equal("keep", await File.ReadAllTextAsync(target.Final));
    }

    [Fact]
    public async Task DuplicatePauseCancelAndRecheckRights()
    {
        await Import();
        using var queue = Queue();
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(7,Guid.NewGuid()));
        var id = queue.Enqueue(7,_admin);
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(7,_admin));
        queue.Control(id,"pause",_admin);
        Assert.Equal("Paused", Assert.Single(_db.Jobs()).State);
        queue.Control(id,"resume",_admin);
        _host.Enabled = false;
        await queue.StartAsync(default);
        await Wait("Failed");
        Assert.Equal(0, _http.Calls);
        _host.Enabled = true;
        queue.Control(id,"cancel",_admin);
        Assert.Empty(_db.Jobs());
        await queue.StopAsync(default);
    }

    [Theory]
    [InlineData(206, "\"v1\"", 4, true)]
    [InlineData(206, "\"v2\"", 4, false)]
    [InlineData(206, "\"v1\"", 3, false)]
    [InlineData(200, "\"v1\"", 4, false)]
    [InlineData(302, "\"v1\"", 4, false)]
    public async Task ResumeRequiresExactRangeAndTag(int code, string tag, int offset, bool valid)
    {
        await Import();
        using var queue = Queue();
        var id = queue.Enqueue(7,_admin);
        var job = Assert.Single(_db.Jobs()) with { Total = 8, Tag = "\"v1\"" };
        var paths = DownloadPaths.For(_host.Targets()[0].Root,_db.DownloadFilm(7)!,id);
        Directory.CreateDirectory(paths.Stage);
        await File.WriteAllTextAsync(paths.Part,"1234");
        _http.Respond = req =>
        {
            Assert.Equal("bytes=4-", req.Headers.Range!.ToString());
            Assert.Equal("\"v1\"", req.Headers.IfRange!.ToString());
            var r = Reply("5678"u8.ToArray(),tag);
            r.StatusCode = (HttpStatusCode)code;
            r.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset,7,8);
            return r;
        };
        using var client = _http.CreateClient("test");
        Task Transfer() => MediaTransfer.CopyAsync(client,DownloadPolicy.Source("test"),paths,job,(_,_)=>{},default);
        if (valid) await Transfer();
        else await Assert.ThrowsAsync<InvalidDataException>(Transfer);
        Assert.Equal(valid ? "12345678" : "1234", await File.ReadAllTextAsync(paths.Part));
    }

    [Fact]
    public async Task AtomicPublishAndIndexRetryDoNotRepeatTransfer()
    {
        await Import();
        var fixture = Environment.GetEnvironmentVariable("NETZKINOVIEW_FIXTURE");
        var data = fixture == null ? "\0\0\0\u0018ftypisomTEST"u8.ToArray() : await File.ReadAllBytesAsync(fixture);
        _http.Respond = _ => Reply(data);
        using var queue = Queue();
        _host.Indexed = false;
        var id = queue.Enqueue(7,_admin);
        await queue.StartAsync(default);
        var pending = await Wait("IndexPending");
        Assert.Equal(data,await File.ReadAllBytesAsync(pending.Destination!));
        Assert.EndsWith("Testfilm (2000).mp4",pending.Destination);
        Assert.Contains("[imdbid-tt00123]",pending.Destination);
        _host.Indexed = true;
        queue.Control(id,"index",_admin);
        await Wait("Done");
        await queue.StopAsync(default);
        Assert.Equal(1,_http.Calls);
        Assert.Equal(2,_host.Scans);
        Assert.Empty(Directory.GetFiles(_root,"*.part",SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RestartPausesRunningAndRejectsFakeContainer()
    {
        await Import();
        using var queue = Queue();
        var id = queue.Enqueue(7,_admin);
        _db.SaveJob(Assert.Single(_db.Jobs()) with { State="Running" });
        _http.Respond = _ => Reply("<html>error page</html>"u8.ToArray());
        await queue.StartAsync(default);
        await Wait("Paused");
        Assert.Equal(0,_http.Calls);
        queue.Control(id,"resume",_admin);
        await Wait("Failed");
        queue.Control(id,"cancel",_admin);
        await queue.StopAsync(default);
        Assert.Empty(Directory.GetFiles(_root,"*.mp4",SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_root,"*.part",SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CancellingActiveRequestNeverPublishes()
    {
        await Import();
        using var queue = Queue();
        var pipe = new System.IO.Pipelines.Pipe();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _http.Respond = _ =>
        {
            var response = new HttpResponseMessage { Content = new StreamContent(pipe.Reader.AsStream()) };
            response.Content.Headers.ContentLength = 100;
            entered.SetResult();
            return response;
        };
        var id = queue.Enqueue(7, _admin);
        await queue.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        queue.Control(id, "cancel", _admin);
        await Wait("Cancelled");
        await pipe.Writer.CompleteAsync();
        await queue.StopAsync(default);
        Assert.Empty(Directory.GetFiles(_root, "*.part", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_root, "*.mp4", SearchOption.AllDirectories));
        Assert.Equal(0, _host.Scans);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedFinalizationOnlyIndexesVerifiedFile(bool same)
    {
        await Import();
        using var queue = Queue();
        var id = queue.Enqueue(7, _admin);
        var paths = DownloadPaths.For(_host.Targets()[0].Root, _db.DownloadFilm(7)!, id);
        Directory.CreateDirectory(paths.Folder);
        await File.WriteAllBytesAsync(paths.Final, same ? "test"u8.ToArray() : "keep"u8.ToArray());
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("test"u8));
        _db.SaveJob(Assert.Single(_db.Jobs()) with
        {
            State="Finalizing", Digest=digest, Bytes=4, Total=4, Destination=paths.Final
        });
        await queue.StartAsync(default);
        await Wait(same ? "Done" : "Review");
        await queue.StopAsync(default);
        Assert.Equal(same ? 1 : 0, _host.Scans);
        Assert.Equal(0, _http.Calls);
        Assert.Equal(same ? "test" : "keep", await File.ReadAllTextAsync(paths.Final));
    }

    [Fact]
    public async Task MigratesSchemaFour()
    {
        await Import();
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_root, "netzkinoview.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE downloads; PRAGMA user_version=4";
            cmd.ExecuteNonQuery();
        }
        _db.Initialize();
        Assert.True(File.Exists(Path.Combine(_root, "netzkinoview-v4.backup.db")));
        Assert.Equal("Testfilm",_db.DownloadFilm(7)!.Title);
    }
}
