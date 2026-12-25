using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed record LocalMovie(string Title, int? Year, string? Imdb);

public interface ILocalMovies
{
    IEnumerable<LocalMovie> Read(CancellationToken token);
}

public sealed class JellyfinMovies(ILibraryManager manager) : ILocalMovies
{
    public IEnumerable<LocalMovie> Read(CancellationToken token)
    {
        const int size = 200;
        var ids = new HashSet<Guid>();
        int? total = null;
        int offset = 0;
        do
        {
            token.ThrowIfCancellationRequested();
            var result = manager.GetItemsResult(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie],
                SourceTypes = [SourceType.Library],
                IsVirtualItem = false,
                Recursive = true,
                GroupByPresentationUniqueKey = false,
                EnableTotalRecordCount = true,
                StartIndex = offset,
                Limit = size,
                OrderBy = [(ItemSortBy.SortName, SortOrder.Ascending)]
            });
            total ??= result.TotalRecordCount;
            if (total != result.TotalRecordCount || (offset < total && result.Items.Count == 0))
                throw new InvalidDataException("Bibliothek während der Abfrage geändert.");

            foreach (var item in result.Items)
            {
                token.ThrowIfCancellationRequested();
                if (!ids.Add(item.Id)) throw new InvalidDataException("Wiederholte Bibliotheksseite.");
                offset++;
                if (item.IsVirtualItem || item.IsShortcut || item.SourceType != SourceType.Library ||
                    string.IsNullOrWhiteSpace(item.Path) || item.LocationType != LocationType.FileSystem ||
                    item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)) continue;
                item.ProviderIds.TryGetValue("Imdb", out var imdb);
                yield return new(item.Name, item.ProductionYear, imdb);
            }
        } while (offset < total);
        if (offset != total) throw new InvalidDataException("Unvollständige Bibliotheksabfrage.");
    }
}

public sealed record LibraryReport(string? Completed, int Scanned, int Exact, int Possible, int Unchecked);

public sealed class LibraryMatcher(Catalog catalog, ILocalMovies movies)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public bool Running => _gate.CurrentCount == 0;

    private static string? Imdb(string? id)
    {
        var key = id?.Trim().ToLowerInvariant();
        return key is { Length: > 2 } && key.StartsWith("tt", StringComparison.Ordinal)
            && key.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0 ? key : null;
    }

    internal static string Normalize(string title)
    {
        var result = new StringBuilder();
        bool space = false;
        foreach (var rune in title.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune)) { space = result.Length > 0; continue; }
            if (space) result.Append(' ');
            result.Append(Rune.ToUpperInvariant(rune));
            space = false;
        }
        return result.ToString();
    }

    public async Task<LibraryReport> RefreshAsync(CancellationToken token)
    {
        if (!await _gate.WaitAsync(0, token)) throw new ImportBusyException();
        try
        {
            var byId = new Dictionary<string, int>();
            var byTitle = new Dictionary<(string, int), List<string?>>();
            int scanned = 0;
            foreach (var movie in movies.Read(token))
            {
                token.ThrowIfCancellationRequested();
                scanned++;
                var id = Imdb(movie.Imdb);
                if (id != null) byId[id] = byId.GetValueOrDefault(id) + 1;
                if (movie.Year is not > 0 || string.IsNullOrWhiteSpace(movie.Title)) continue;
                var key = (Normalize(movie.Title), movie.Year.Value);
                if (key.Item1.Length == 0) continue;
                if (!byTitle.TryGetValue(key, out var candidates)) byTitle[key] = candidates = [];
                candidates.Add(id);
            }

            return await catalog.StoreMatchesAsync(scanned, (title, year, imdb) =>
            {
                var id = Imdb(imdb);
                if (id != null && byId.TryGetValue(id, out var exact)) return ("exact", exact);
                if (year is > 0 && byTitle.TryGetValue((Normalize(title), year.Value), out var candidates))
                {
                    // A conflicting provider ID rules out a title-only match.
                    int count = candidates.Count(candidate => id == null || candidate == null);
                    if (count > 0) return (count > 1 ? "ambiguous" : "possible", count);
                }
                return ("none", 0);
            }, token);
        }
        finally { _gate.Release(); }
    }
}
