using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed class PluginConfiguration : BasePluginConfiguration
{
    public bool EnableImdb { get; set; }
    public string DownloadTarget { get; set; } = "";
    public int ParallelDownloads { get; set; } = 1;
    public int LibraryIntervalMinutes { get; set; } = 30;
    public int LimitKiB { get; set; }
    public bool VerifyDownloadSha256 { get; set; }
    public bool ConfirmDownloadRights { get; set; }
    private string _country = "DE";
    private int _expiryDays = 30;

    public string Country
    {
        get => _country;
        set => _country = value is { Length: 2 } && value.All(char.IsAsciiLetter)
            ? value.ToUpperInvariant() : "DE";
    }

    public int ExpiryDays
    {
        get => _expiryDays;
        set => _expiryDays = Math.Clamp(value, 1, 365);
    }
}

public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static Plugin Instance { get; private set; } = null!;

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer)
    {
        Instance = this;
    }

    private const string PluginName = "NetzkinoView";
    public override string Name => PluginName;
    public override Guid Id => new("7c7b33fb-8528-47d8-a9bd-61831275ae27");
    public override string Description => "Filme entdecken, den lokalen Katalog durchsuchen und Lizenzzeiträume prüfen.";

    public IEnumerable<PluginPageInfo> GetPages() => [DashboardPage()];

    public static PluginPageInfo DashboardPage() => new()
        {
            Name = PluginName,
            DisplayName = PluginName,
            EnableInMainMenu = true,
            MenuIcon = "movie",
            EmbeddedResourcePath = "Jellyfin.Plugin.NetzkinoView.config.html"
        };
}

public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton(_ => new Catalog(Plugin.Instance.DataFolderPath));
        services.AddHostedService<DatabaseStartup>();
        services.AddSingleton<IDownloadGrants>(_ => new NetzkinoGrants(() => Plugin.Instance.Configuration.ConfirmDownloadRights));
        services.AddSingleton<IDownloadHost, JellyfinDownloadHost>();
        services.AddSingleton<DownloadQueue>();
        services.AddSingleton<SubscriptionService>();
        services.AddSingleton<WatchTitleLookup>();
        services.AddHostedService(sp => sp.GetRequiredService<DownloadQueue>());
        services.AddHttpClient("NetzkinoView.Transfer", c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = System.Net.DecompressionMethods.None
            }).RemoveAllLoggers();
        services.AddSingleton<ILocalMovies, JellyfinMovies>();
        services.AddSingleton<LibraryMatcher>();
        services.AddHttpClient("NetzkinoView.IMDb", c => c.Timeout = TimeSpan.FromSeconds(45))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            }).RemoveAllLoggers();
        services.AddSingleton(sp => new ImdbService(sp.GetRequiredService<Catalog>(),
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ILogger<ImdbService>>(),
            () => Plugin.Instance.Configuration.EnableImdb));
        services.AddHostedService(sp => sp.GetRequiredService<ImdbService>());
        services.AddHttpClient("NetzkinoView.Capi", c => c.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
            }).RemoveAllLoggers();
        services.AddSingleton(sp => new NetzkinoClient(sp.GetRequiredService<IHttpClientFactory>(), TimeProvider.System));
        services.AddSingleton<SyncCoordinator>();
        services.AddHostedService(sp => sp.GetRequiredService<SyncCoordinator>());
        services.AddHttpClient("NetzkinoView.Posters", c => c.Timeout = TimeSpan.FromSeconds(12))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                MaxConnectionsPerServer = 4
            }).RemoveAllLoggers();
    }
}

public sealed class DatabaseStartup(Catalog catalog, ILogger<DatabaseStartup> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try { catalog.Initialize(); }
        catch (Exception ex)
        {
            logger.LogError("NetzkinoView: Datenbankstart fehlgeschlagen ({ErrorType}).", ex.GetType().Name);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
