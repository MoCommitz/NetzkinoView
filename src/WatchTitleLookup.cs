using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed class WatchTitleLookup(Catalog catalog, IProviderManager providers, ILogger<WatchTitleLookup> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<Subscription?> ResolveAsync(string imdb, bool includeImdb, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var item = catalog.Subscriptions(includeImdb, imdb).SingleOrDefault();
            if (item == null || item.Title != null || item.ImdbTitle != null) return item;

            var info = new MovieInfo();
            info.ProviderIds["Imdb"] = imdb;
            var query = new RemoteSearchQuery<MovieInfo> { SearchInfo = info, IncludeDisabledProviders = false };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            RemoteSearchResult? match;
            try
            {
                var results = await providers.GetRemoteSearchResults<Movie, MovieInfo>(query, timeout.Token);
                match = results.FirstOrDefault(result => !string.IsNullOrWhiteSpace(result.Name)
                    && result.ProviderIds.TryGetValue("Imdb", out var id) && id == imdb);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("NetzkinoView Titelsuche: {ErrorType}", ex.GetType().Name);
                return item;
            }
            if (match?.Name is not string title) return item;
            catalog.SaveWatchTitle(imdb, title.Trim(), match.ProductionYear);
            return catalog.Subscriptions(includeImdb, imdb).SingleOrDefault();
        }
        finally { _gate.Release(); }
    }
}
