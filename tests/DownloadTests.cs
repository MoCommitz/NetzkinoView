using System.Security.Cryptography;
using System.Text.Json;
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
    private sealed class Movies : ILocalMovies
    {
        public LocalMovie[] Items = [];
        public int Calls;
        public IEnumerable<LocalMovie> Read(CancellationToken token) { Calls++; return Items; }
    }

    private sealed class FastClock : TimeProvider
    {
        private int _seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Interlocked.Add(ref _seconds, 10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlySuccessfulSyncConsumesSubscriptionOnce(bool partial)
    {
        var movies = new Movies();
        using var queue = Queue();
        var service = new SubscriptionService(_db,queue,_host,new Allowed(),movies);
        _db.SetSubscription("tt00123",_admin,"auto","test");
        var body = "{\"id\":1,\"page\":1,\"pages\":1,\"post_count\":1,\"posts\":" +
            Input.Replace("\"id\":7", "\"id\":7,\"categories\":[1]") + "}";
        _http.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(partial && _http.Calls == 1 ? "{}" : body)
        };
        using var client = new NetzkinoClient(_http,new FastClock());
        var sync = new SyncCoordinator(_db,client,NullLogger<SyncCoordinator>.Instance,service);
        Assert.Equal(partial ? "Partial" : "Success",await sync.Start().Completion);
        Assert.Equal(partial ? 0 : 1,_db.Jobs().Count);
        Assert.Equal(partial ? 0 : 1,movies.Calls);
        Assert.Equal("Success",await sync.Start().Completion);
        Assert.Equal(_admin,Assert.Single(_db.Jobs()).Owner);
        Assert.Null(Assert.Single(_db.Subscriptions()).Target);
        Assert.Equal(1,movies.Calls);
        Assert.Equal(1,_db.Browse(new() { Watchlist=true, Category=1 },new(),DateTimeOffset.UtcNow).Total);
        _db.NameCategory(1,"Klassiker");
        Assert.Equal("Klassiker",Assert.Single(_db.CategoryLabels()).Label);
        _db.NameCategory(1,"");
        Assert.Null(Assert.Single(_db.CategoryLabels()).Label);
        _db.SetSubscription("tt00123",_admin,"remove",null);
        Assert.Equal(0,_db.Browse(new() { Watchlist=true },new(),DateTimeOffset.UtcNow).Total);
        Assert.Single(_db.Jobs());
    }

    [Fact]
    public async Task WatchOnlyAndUnsafeMatchesNeverEnqueue()
    {
        await Import();
        using var queue = Queue();
        var movies = new Movies();
        var enabled = true;
        var service = new SubscriptionService(_db,queue,_host,new NetzkinoGrants(() => enabled),movies);
        var posts = new Dictionary<long,JsonElement> { [7] = JsonSerializer.Deserialize<JsonElement[]>(Input)![0] };
        Assert.Throws<ArgumentException>(() => _db.SetSubscription("../tt1",_admin,"auto","test"));
        _db.SetSubscription("tt00123",_admin,"watch",null);
        service.Check(posts,default);
        _db.SetSubscription("tt00123",_admin,"auto","changed");
        service.Check(posts,default);
        _db.SetSubscription("tt00123",_admin,"auto","test");
        service.Check(new Dictionary<long,JsonElement>(),default);
        enabled = false;
        service.Check(posts,default);
        Assert.Equal(0,movies.Calls);
        enabled = true;
        movies.Items = [new("Anderer Titel",1999,"tt00123")];
        service.Check(posts,default);
        movies.Items = [new("Testfilm",2000,null)];
        service.Check(posts,default);
        Assert.Equal(2,movies.Calls);
        Assert.Empty(_db.Jobs());
        Assert.Equal(0,_http.Calls);
        _db.SetSubscription("tt00123",_admin,"remove",null);
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(7,_admin,"tt00123","test"));
        Assert.Empty(_db.Jobs());
    }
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
        public int ParallelDownloads { get; set; } = 1;
        public bool VerifyDownloadSha256 { get; set; }
        public Func<string,CancellationToken,Task<string>>? Probe;
        public bool Enabled = true;
        public bool Indexed = true;
        public bool AlreadyIndexed;
        public bool IsIndexed(string path) => AlreadyIndexed;
        public void NotifyFolder(string folder) => Scans++;
        public int LibraryIntervalMinutes { get; set; } = 30;
        public int Scans;
        public bool IsAdmin(Guid user) => Enabled && user == admin;
        public IReadOnlyList<DownloadTarget> Targets() => [new("test","Movies",root)];
        public Task<string> ValidateAsync(string path, CancellationToken token)
        {
            Assert.True(path.EndsWith(".part", StringComparison.Ordinal) || path.EndsWith(".mp4", StringComparison.Ordinal));
            if (Probe != null) return Probe(path,token);
            return Task.FromResult("640 × 360 · h264");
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
            Interlocked.Increment(ref Calls);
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
        if (valid)
        {
            Assert.Null(await MediaTransfer.CopyAsync(client,DownloadPolicy.Source("test"),paths,job,
                (j,_)=>Assert.Equal(0,j.Hashed),default));
            Assert.Equal("12345678",await File.ReadAllTextAsync(paths.Part));
            await File.WriteAllTextAsync(paths.Part,"1234");
            var digest = await MediaTransfer.CopyAsync(client,DownloadPolicy.Source("test"),paths,job,(_,_)=>{},default,verify:true);
            Assert.Equal(Convert.ToHexString(SHA256.HashData("12345678"u8)),digest);
        }
        else await Assert.ThrowsAsync<InvalidDataException>(Transfer);
        Assert.Equal(valid ? "12345678" : "1234", await File.ReadAllTextAsync(paths.Part));
    }

    [Fact]
    public async Task ReconcileOldPendingJobsWithoutRepeatingTransferProbeOrHash()
    {
        await Import();
        _host.AlreadyIndexed = true;
        _host.VerifyDownloadSha256 = true;
        _host.Probe = (_,_) => throw new InvalidOperationException();
        using var queue = Queue();
        var id = queue.Enqueue(7,_admin);
        var paths = DownloadPaths.For(_host.Targets()[0].Root,_db.DownloadFilm(7)!,id);
        Directory.CreateDirectory(paths.Folder);
        await File.WriteAllBytesAsync(paths.Final,"test"u8.ToArray());
        _db.SaveJob(Assert.Single(_db.Jobs()) with
        {
            State="IndexPending",Step=6,Bytes=4,Total=4,Destination=paths.Final,Digest="legacy",
            Message="Bibliotheksaufnahme ausstehend."
        });
        await queue.StartAsync(default);
        var done = await Wait("Done");
        await queue.StopAsync(default);
        Assert.Null(done.Message);
        Assert.Equal(0,_host.Scans);
        Assert.Equal(0,_http.Calls);
        Assert.Equal("test",await File.ReadAllTextAsync(paths.Final));
    }

    [Fact]
    public async Task AtomicPublishAndIndexRetryDoNotRepeatTransfer()
    {
        _host.LibraryIntervalMinutes = 0;
        _host.VerifyDownloadSha256 = true;
        await Import();
        var fixture = Environment.GetEnvironmentVariable("NETZKINOVIEW_FIXTURE");
        var data = fixture == null ? "\0\0\0\u0018ftypisomTEST"u8.ToArray() : await File.ReadAllBytesAsync(fixture);
        _http.Respond = _ => Reply(data);
        using var queue = Queue();
        _host.Indexed = false;
        var id = queue.Enqueue(7,_admin);
        await queue.StartAsync(default);
        var pending = await Wait("IndexPending");
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), pending.Digest);
        Assert.Equal(new[] {1,2,3,4,5,6},pending.Events!.Select(e => e.Step).Where(x => x > 0).Distinct());
        Assert.Contains("640",pending.Quality);
        Assert.Equal(data,await File.ReadAllBytesAsync(pending.Destination!));
        Assert.EndsWith("Testfilm (2000).mp4",pending.Destination);
        Assert.Contains("[imdbid-tt00123]",pending.Destination);
        _host.Indexed = true;
        queue.Control(id,"index",_admin);
        var completed = await Wait("Done");
        Assert.Single(completed.Events!, e => e.Step == 4);
        await queue.StopAsync(default);
        Assert.Equal(1,_http.Calls);
        Assert.Equal(2,_host.Scans);
        Assert.Empty(Directory.GetFiles(_root,"*.part",SearchOption.AllDirectories));
    }

    [Fact]
    public void ScanIntervalIsPersistentAndScopedToTarget()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(100000);
        Assert.Equal(30,new PluginConfiguration().LibraryIntervalMinutes);
        Assert.Null(_db.ReserveIndex("one",now,30));
        var reopened = new Catalog(_root);
        reopened.Initialize();
        Assert.Equal(now.AddMinutes(30),reopened.ReserveIndex("one",now.AddMinutes(29),30));
        Assert.Null(reopened.ReserveIndex("two",now.AddMinutes(29),30));
        Assert.Null(reopened.ReserveIndex("one",now.AddMinutes(30),30));
        Assert.Null(reopened.ReserveIndex("one",now.AddMinutes(30),0));
    }

    [Fact]
    public async Task DeferredDownloadsAreBatchedOnceAfterRestart()
    {
        await Import();
        await _db.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(Input.Replace(":7,",":8,").Replace("Testfilm","Andere"))),default);
        using var queue = Queue(new NetzkinoGrants(() => true));
        foreach (var film in new long[]{7,8})
        {
            var id = queue.Enqueue(film,_admin);
            var paths = DownloadPaths.For(_host.Targets()[0].Root,_db.DownloadFilm(film)!,id);
            Directory.CreateDirectory(paths.Folder);
            await File.WriteAllBytesAsync(paths.Final,"test"u8.ToArray());
            _db.SaveJob(_db.Jobs().Single(j => j.Id == id) with
            {
                State="IndexPending",Step=6,Bytes=4,Total=4,Destination=paths.Final,
                IndexAfter=DateTimeOffset.UtcNow.AddMinutes(-1)
            });
        }
        await queue.StartAsync(default);
        for (int i=0; i<200 && _db.Jobs().Any(j => j.IndexAfter != null); i++) await Task.Delay(25);
        await queue.StopAsync(default);
        Assert.All(_db.Jobs(), j => Assert.Null(j.IndexAfter));
        Assert.Equal(1,_host.Scans);
        Assert.Equal(0,_http.Calls);
    }

    [Fact]
    public async Task ParallelReservationsOnlyAllowOneScan()
    {
        var now = DateTimeOffset.UtcNow;
        var results = await Task.WhenAll(Enumerable.Range(0,4)
            .Select(_ => Task.Run(() => _db.ReserveIndex("test",now,30))));
        Assert.Single(results,x => x == null);
    }

    [Fact]
    public async Task CompletedDownloadDuringWindowNeedsNoSecondScan()
    {
        await Import();
        using var queue = Queue();
        _db.ReserveIndex("test",DateTimeOffset.UtcNow,30);
        _http.Respond = _ => Reply("\0\0\0\u0018ftypisomTEST"u8.ToArray());
        var id = queue.Enqueue(7,_admin);
        await queue.StartAsync(default);
        var job = await Wait("IndexPending");
        Assert.NotNull(job.IndexAfter);
        Assert.True(File.Exists(job.Destination));
        Assert.Equal(0,_host.Scans);
        _host.AlreadyIndexed = true;
        queue.Control(id,"index",_admin);
        await Wait("Done");
        await queue.StopAsync(default);
        Assert.Equal(0,_host.Scans);
        Assert.Equal(1,_http.Calls);
    }

    [Fact]
    public async Task SizeUsesOnlyHeadAndRequiresGrant()
    {
        await Import();
        var allowed = false;
        using var queue = Queue(new NetzkinoGrants(() => allowed));
        _http.Respond = req =>
        {
            Assert.Equal(HttpMethod.Head, req.Method);
            return Reply(new byte[50]);
        };
        Assert.Null(await queue.SizeAsync(7, default));
        allowed = true;
        Assert.Equal(50L, await queue.SizeAsync(7, default));
        Assert.Equal(1, _http.Calls);
        Assert.Empty(_db.Jobs());
    }

    [Fact]
    public void EstimatesFromRecentPercentageBoundaries()
    {
        var estimate = new ProgressEstimate();
        Assert.Null(estimate.Observe(0,1000,0));
        Assert.Null(estimate.Observe(5,1000,1000));
        Assert.Equal(198L,estimate.Observe(10,1000,2000));
        Assert.Equal(94L,estimate.Observe(60,1000,7000));
        Assert.Null(estimate.Observe(60,1000,14000));
        Assert.Equal(0L,estimate.Observe(1000,1000,15000));
        Assert.Null(estimate.Observe(505,1000,16000));
        Assert.Null(estimate.Observe(510,1000,17000));
        Assert.Equal(48L,estimate.Observe(520,1000,18000));
    }

    [Fact]
    public async Task DefaultSkipsBothHashesAndRetainsMediaProbe()
    {
        await Import();
        using var queue = Queue();
        Assert.False(new PluginConfiguration().VerifyDownloadSha256);
        var data = "\0\0\0\u0018ftypisomTEST"u8.ToArray();
        _http.Respond = _ => Reply(data);
        _host.Probe = async (_,token) =>
        {
            await Task.Delay(30,token);
            return "Test";
        };
        queue.Enqueue(7,_admin);
        await queue.StartAsync(default);
        var job = await Wait("Done");
        await queue.StopAsync(default);
        Assert.True(job.VerificationSkipped);
        Assert.Equal("Test", job.Quality);
        Assert.Null(job.Digest);
        Assert.DoesNotContain(job.Events!, e => e.Text.Contains("SHA-256"));
        Assert.Contains(job.Events!, e => e.Step == 4 && e.Text.Contains("übersprungen"));
        Assert.DoesNotContain(job.Events!, e => e.Text.Contains("Prüfsumme bestätigt"));
        Assert.NotNull(job.Started);
        Assert.True(job.ActiveMs > job.StepMs);
    }

    [Fact]
    public async Task ChangedFileIsBlockedAtChecksum()
    {
        _host.VerifyDownloadSha256 = true;
        await Import();
        using var queue = Queue();
        _http.Respond = _ => Reply("\0\0\0\u0018ftypisomTEST"u8.ToArray());
        _host.Probe = async (path, token) =>
        {
            await File.WriteAllBytesAsync(path, "\0\0\0\u0018ftypisomEDIT"u8.ToArray(),token);
            return "Test";
        };
        var id = queue.Enqueue(7,_admin);
        await queue.StartAsync(default);
        var failed = await Wait("Failed");
        Assert.Equal(4,failed.Step);
        Assert.Equal(failed.Total,failed.Hashed);
        Assert.Contains("SHA-256",failed.Message);
        Assert.Throws<InvalidOperationException>(() => queue.Control(id,"resume",_admin));
        Assert.False(File.Exists(failed.Destination));
        Assert.Equal(0,_host.Scans);
        queue.Control(id,"cancel",_admin);
        await queue.StopAsync(default);
    }

    [Fact]
    public async Task ParallelJobsHaveIndependentCancellationAndMediaStatus()
    {
        await Import();
        await _db.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(Input.Replace(":7,",":8,").Replace("Testfilm","Andere"))),default);
        _host.ParallelDownloads = 2;
        using var queue = Queue(new NetzkinoGrants(() => true));
        _http.Respond = _ => Reply("\0\0\0\u0018ftypisomTEST"u8.ToArray());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        _host.Probe = async (_,token) =>
        {
            if (Interlocked.Increment(ref count) == 2) entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return "Test";
        };
        var id = queue.Enqueue(7,_admin);
        var other = queue.Enqueue(8,_admin);
        await queue.StartAsync(default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.All(_db.Jobs(), j => Assert.Equal(3,j.Step));
            queue.Control(id,"cancel",_admin);
            release.TrySetResult();
            for (var i = 0; i < 200 && _db.Jobs(true).Count < 2; i++) await Task.Delay(25);
            Assert.Equal("Cancelled",_db.Jobs(true).Single(j => j.Id == id).State);
            Assert.Equal("Done",_db.Jobs(true).Single(j => j.Id == other).State);
            Assert.Equal(1,_host.Scans);
        }
        finally { await queue.StopAsync(default); }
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
        _host.VerifyDownloadSha256 = true;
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

    [Theory]
    [InlineData(false, "legacy-digest")]
    [InlineData(false, null)]
    [InlineData(true, null)]
    public async Task RecoveryUsesProbeWithoutEnabledComparisonAndReference(bool enabled, string? digest)
    {
        await Import();
        _host.VerifyDownloadSha256 = enabled;
        using var queue = Queue();
        var id = queue.Enqueue(7,_admin);
        var paths = DownloadPaths.For(_host.Targets()[0].Root,_db.DownloadFilm(7)!,id);
        Directory.CreateDirectory(paths.Folder);
        await File.WriteAllBytesAsync(paths.Final,"test"u8.ToArray());
        _db.SaveJob(Assert.Single(_db.Jobs()) with
        {
            State="Indexing", Digest=digest, Bytes=4, Total=4, Destination=paths.Final
        });
        await queue.StartAsync(default);
        var job = await Wait("Done");
        await queue.StopAsync(default);
        Assert.Contains(job.Events!, e => e.Step == 3);
        Assert.DoesNotContain(job.Events!, e => e.Step == 4);
        Assert.Equal(0,_http.Calls);
    }

    [Fact]
    public async Task UpgradeFivePreservesQueueAndAddsFavorites()
    {
        await Import();
        using var queue = Queue();
        var id = queue.Enqueue(7,_admin);
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_root, "netzkinoview.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE favorites; DROP TABLE category_names; DROP TABLE watchlist; PRAGMA user_version=5";
            cmd.ExecuteNonQuery();
        }
        _db.Initialize();
        Assert.True(File.Exists(Path.Combine(_root,"netzkinoview-v5.backup.db")));
        Assert.Equal(id,Assert.Single(_db.Jobs()).Id);
        _db.Favorite(7,true);
        Assert.True(Assert.Single(_db.Browse(new(){Favorites=true},new(),DateTimeOffset.UtcNow).Items).Favorite);
        _db.Favorite(7,false);
        Assert.Empty(_db.Browse(new(){Favorites=true},new(),DateTimeOffset.UtcNow).Items);
    }

    [Fact]
    public async Task LocalTransferHonorsRateLimitAndReportsIntervalSpeed()
    {
        await Import();
        using var queue = Queue();
        var id = queue.Enqueue(7,_admin);
        var job = Assert.Single(_db.Jobs());
        var paths = DownloadPaths.For(_host.Targets()[0].Root,_db.DownloadFilm(7)!,id);
        Directory.CreateDirectory(paths.Stage);
        var data = new byte[1536*1024];
        _http.Respond = _ => Reply(data);
        using var client = _http.CreateClient("test");
        long speed = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var hash = await MediaTransfer.CopyAsync(client,DownloadPolicy.Source("test"),paths,job,
            (_,rate) => speed = Math.Max(speed,rate),default,1024);
        Assert.True(watch.ElapsedMilliseconds >= 1400);
        Assert.InRange(speed,1L,1153434L);
        Assert.Null(hash);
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
