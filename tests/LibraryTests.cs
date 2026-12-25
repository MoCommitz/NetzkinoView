using System.Reflection;
using System.Text;
using Jellyfin.Plugin.NetzkinoView;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using Xunit;

public sealed class LibraryTests : IDisposable
{
    private readonly string _path = Directory.CreateTempSubdirectory("NkLibrary-").FullName;
    private readonly Catalog _db;
    private const string Films = """
        [{"id":1,"title":"Anderer Titel","custom_fields":{"IMDb-Link":"tt001"}},
         {"id":2,"title":"Café – Berlin","custom_fields":{"Jahr":2000}},
         {"id":3,"title":"Drei","custom_fields":{"Jahr":1999,"IMDb-Link":"tt003"}},
         {"id":4,"title":"Vier","custom_fields":{"Jahr":1998}},
         {"id":5,"title":"Fünf"},
         {"id":6,"title":"Sechs","custom_fields":{"Jahr":2004,"IMDb-Link":"tt006"}}]
        """;

    public LibraryTests()
    {
        _db = new Catalog(_path);
        _db.Initialize();
    }

    public void Dispose() => Directory.Delete(_path, true);
    private Task Import(string posts = Films) => _db.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(posts)), default);
    private MoviePage Find(string? filter = null) =>
        _db.Browse(new BrowseQuery { Library = filter }, new(), DateTimeOffset.UtcNow);

    private sealed class Shelf(params LocalMovie[] movies) : ILocalMovies
    {
        public IEnumerable<LocalMovie> Read(CancellationToken token) => movies;
    }

    [Fact]
    public void DashboardNavigationAndAdminPolicy()
    {
        var page = Plugin.DashboardPage();
        Assert.True(page.EnableInMainMenu);
        Assert.Equal("NetzkinoView", page.DisplayName);
        Assert.Equal("movie", page.MenuIcon);
        Assert.Contains(page.EmbeddedResourcePath, typeof(Plugin).Assembly.GetManifestResourceNames());
        Assert.Equal(Policies.RequiresElevation, typeof(LibraryController).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
    }

    [Fact]
    public async Task OnlyExactIdsHideAndConflictingIdsAreExcluded()
    {
        await Import();
        Assert.Equal(6, Find("unchecked").Total);
        Assert.Equal(6, Find("hide").Total);
        var match = new LibraryMatcher(_db, new Shelf(
            new LocalMovie("One", 1986, "TT001"), new LocalMovie("Eins", null, "tt001"),
            new LocalMovie("  CAFE\u0301    berlin ", 2000, "tt002"),
            new LocalMovie("Drei", 1999, "tt999"),
            new LocalMovie("Vier", 1998, "tt004"), new LocalMovie("Vier", 1998, null),
            new LocalMovie("Fünf", null, null), new LocalMovie("Sechs", 2005, null)));
        var report = await match.RefreshAsync(default);
        Assert.Equal(8, report.Scanned);
        Assert.Equal(1, report.Exact);
        Assert.Equal(2, report.Possible);
        Assert.Equal(0, report.Unchecked);
        Assert.Equal(5, Find("hide").Total);
        Assert.Equal(2, Assert.Single(Find("exact").Items).MatchCount);
        Assert.Equal(2, Find("possible").Total);
        Assert.Equal("ambiguous", Find().Items.Single(f => f.Id == 4).LibraryMatch);
        Assert.Equal(3, Find("none").Total);
        Assert.Equal(report, new Catalog(_path).LibraryStatus());
        await Import("""[{"id":1,"title":"Anderer Titel","custom_fields":{"IMDb-Link":"tt9999"}}]""");
        Assert.Equal(1, Find("unchecked").Total);
        Assert.Equal(0, Find("exact").Total);
    }

    [Fact]
    public async Task CancellationPreservesLastResultAndNextRunReplacesIt()
    {
        await Import();
        var match = new LibraryMatcher(_db, new Shelf(new LocalMovie("Sechs", 2004, null)));
        var before = await match.RefreshAsync(default);
        Assert.Equal(1, before.Possible);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => match.RefreshAsync(new CancellationToken(true)));
        Assert.Equal(before, _db.LibraryStatus());
        await new LibraryMatcher(_db, new Shelf()).RefreshAsync(default);
        Assert.Equal(6, Find("none").Total);
    }

    [Fact]
    public async Task SchemaThreeBackupRetainsFilms()
    {
        await Import();
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_path, "netzkinoview.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE downloads; DROP TABLE library_matches; DROP TABLE library_status; PRAGMA user_version=3";
            cmd.ExecuteNonQuery();
        }
        _db.Initialize();
        Assert.True(File.Exists(Path.Combine(_path, "netzkinoview-v3.backup.db")));
        Assert.Equal(6, Find("unchecked").Total);
    }

    private sealed class Item : Movie
    {
        public override LocationType LocationType => LocationType.FileSystem;
        public override SourceType SourceType => SourceType.Library;
    }

    public class FakeManager : DispatchProxy
    {
        public readonly List<int> Offsets = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Assert.Equal("GetItemsResult", method!.Name);
            var query = Assert.IsType<InternalItemsQuery>(args![0]);
            int offset = query.StartIndex!.Value;
            Offsets.Add(offset);
            Assert.Equal("Movie", Assert.Single(query.IncludeItemTypes).ToString());
            var items = Enumerable.Range(offset, Math.Min(203-offset, query.Limit!.Value))
                .Select(i => (BaseItem)new Item
                {
                    Id = Guid.NewGuid(), Name = "Film " + i, Path = i == 0 ? "/films/a.strm" : "/films/" + i + ".mp4",
                    IsVirtualItem = i == 1, IsShortcut = i == 2, ProductionYear = 2000,
                    ProviderIds = new() { ["Imdb"] = "tt" + i }
                }).ToList();
            return new QueryResult<BaseItem>(offset, 203, items);
        }
    }

    [Fact]
    public void PagesMoviesUsingJellyfinAndSkipsPlaceholders()
    {
        var manager = DispatchProxy.Create<ILibraryManager, FakeManager>();
        var films = new JellyfinMovies(manager).Read(default).ToList();
        Assert.Equal(new[] { 0, 200 }, ((FakeManager)manager).Offsets);
        Assert.Equal(200, films.Count);
        Assert.Equal("tt202", films.Last().Imdb);
    }
}
