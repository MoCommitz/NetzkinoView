using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed class DownloadQueue(Catalog catalog, IDownloadHost host, IDownloadGrants grants,
    IHttpClientFactory clients, ILogger<DownloadQueue> logger) : BackgroundService
{
    private readonly object _gate = new();
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);
    private CancellationTokenSource? _active;
    private Guid _current;
    private string? _requested;
    private long _speed;
    public long Speed(Guid id) { lock (_gate) return id == _current ? Interlocked.Read(ref _speed) : 0; }

    private static string Identity(Film film) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new
        {
            film.Id, film.Title, film.Year, film.Imdb, film.Streaming
        }))));

    private DownloadTarget Target(string key) =>
        host.Targets().SingleOrDefault(t => t.Key == key) ?? throw new InvalidOperationException("Ziel nicht verfügbar.");

    public string? Reason(long id)
    {
        var film = catalog.DownloadFilm(id);
        if (film == null) return "Aktueller Katalogeintrag fehlt.";
        return DownloadPolicy.Blocked(film, host.Country, DateTimeOffset.UtcNow, grants)
            ?? (string.IsNullOrEmpty(host.Selected) ? "Zielbibliothek auswählen." : null);
    }

    private (Uri Source, DownloadPaths Paths, Film Film) Resolve(DownloadJob job)
    {
        if (!host.IsAdmin(job.Owner) || host.Selected != job.Target) throw new InvalidOperationException();
        var film = catalog.DownloadFilm(job.FilmId) ?? throw new InvalidOperationException();
        if (Identity(film) != job.Identity ||
            DownloadPolicy.Blocked(film, host.Country, DateTimeOffset.UtcNow, grants) != null)
            throw new InvalidOperationException();
        var paths = DownloadPaths.For(Target(job.Target).Root, film, job.Id);
        DownloadPaths.CheckLinks(paths.Folder);
        DownloadPaths.CheckLinks(paths.Stage);
        if (Path.Exists(paths.Folder) || !Directory.Exists(paths.Root)) throw new IOException();
        return (DownloadPolicy.Source(film.Streaming!), paths, film);
    }

    public Guid Enqueue(long id, Guid owner)
    {
        var film = catalog.DownloadFilm(id) ?? throw new InvalidOperationException();
        var job = new DownloadJob(Guid.NewGuid(), id, owner, host.Selected, film.Title,
            Identity(film), DateTimeOffset.UtcNow.ToString("O"));
        Resolve(job);
        lock (_gate)
        {
            catalog.SaveJob(job, true);
            _wake.Writer.TryWrite(true);
        }
        return job.Id;
    }

    public void Control(Guid id, string action, Guid owner)
    {
        if (!host.IsAdmin(owner)) throw new InvalidOperationException();
        lock (_gate)
        {
            var job = catalog.Jobs().SingleOrDefault(j => j.Id == id) ?? throw new InvalidOperationException();
            if (job.State == "Running" && id == _current && action is "pause" or "cancel")
            {
                _requested = action == "pause" ? "Paused" : "Cancelled";
                _active?.Cancel();
                return;
            }
            if (job.State == "IndexPending" && action == "index")
                job = job with { State = "Indexing", Owner = owner };
            else if (job.State is "Paused" or "Failed" && action == "resume")
            {
                job = job with { Owner = owner, State = "Queued" };
                Resolve(job);
            }
            else if (job.State is "Paused" or "Queued" or "Failed" or "Review" && action == "cancel")
            {
                if (job.State != "Review") CleanPart(job);
                job = job with { State = "Cancelled" };
            }
            else if (job.State == "Queued" && action == "pause") job = job with { State = "Paused" };
            else throw new InvalidOperationException();
            catalog.SaveJob(job with { Message = null });
            _wake.Writer.TryWrite(true);
        }
    }

    private void CleanPart(DownloadJob job)
    {
        if (job.Destination == null) return;
        try
        {
            var parent = Path.GetDirectoryName(Target(job.Target).Root)!;
            var stage = Path.Combine(parent, ".netzkinoview-" + job.Id.ToString("N"));
            DownloadPaths.CheckLinks(stage);
            var part = new FileInfo(Path.Combine(stage, "media.part"));
            if (part.Exists && part.LinkTarget == null) part.Delete();
            if (Directory.Exists(stage) && !Directory.EnumerateFileSystemEntries(stage).Any())
                Directory.Delete(stage, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning("NetzkinoView: temporäre Datei für {Job} prüfen.", job.Id);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!catalog.Ready) return;
        try { await RunQueue(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError("NetzkinoView: Downloadverwaltung gestoppt ({ErrorType}).", ex.GetType().Name);
        }
    }

    private async Task RunQueue(CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            foreach (var job in catalog.Jobs().Where(j => j.State == "Running"))
                catalog.SaveJob(job with { State = "Paused", Message = "Serverneustart" });
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                DownloadJob? job;
                lock (_gate)
                {
                    job = catalog.Jobs().FirstOrDefault(j => j.State is "Queued" or "Indexing" or "Finalizing");
                    if (job != null)
                    {
                        if (job.State == "Queued") catalog.SaveJob(job = job with { State = "Running" });
                        _current = job.Id;
                        _requested = null;
                        _active = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    }
                }
                if (job == null) await _wake.Reader.ReadAsync(stoppingToken);
                else await ExecuteJob(job, _active!.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError("NetzkinoView: Warteschlange {ErrorType}", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            finally
            {
                lock (_gate)
                {
                    _active?.Dispose();
                    _active = null;
                    _current = Guid.Empty;
                    _speed = 0;
                }
            }
        }
    }

    private static async Task<string> Digest(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token));
    }

    private async Task ExecuteJob(DownloadJob job, CancellationToken token)
    {
        void Save(DownloadJob next, long speed = 0)
        {
            catalog.SaveJob(next);
            job = next;
            Interlocked.Exchange(ref _speed, speed);
        }
        try
        {
            if (job.State == "Running")
            {
                var (source, paths, film) = Resolve(job);
                if (job.Destination == null)
                {
                    if (Path.Exists(paths.Stage)) throw new IOException();
                    Directory.CreateDirectory(paths.Stage);
                    Save(job with { Destination = paths.Final });
                }
                if (job.Destination != paths.Final || !Directory.Exists(paths.Stage)) throw new IOException();
                paths.CheckStage();
                // Check target write access before transferring any media.
                using (new FileStream(Path.Combine(paths.Root, ".nk-" + job.Id.ToString("N") + ".part"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
                DownloadPaths.CheckSpace(paths.Root, 0);
                using var client = clients.CreateClient("NetzkinoView.Transfer");
                for (int attempt = 0; ; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    if (Resolve(job).Paths != paths) throw new InvalidOperationException();
                    try
                    {
                        await MediaTransfer.CopyAsync(client, source, paths, job, (next, speed) =>
                        {
                            Save(next, speed);
                            if (DownloadPolicy.Blocked(film, host.Country, DateTimeOffset.UtcNow, grants) != null)
                                throw new InvalidOperationException();
                        }, token);
                        break;
                    }
                    catch (Exception e) when (attempt < 2 && !token.IsCancellationRequested &&
                        e is HttpRequestException or TaskCanceledException)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1 << attempt), token);
                    }
                }
                var header = new byte[12];
                await using (var file = File.OpenRead(paths.Part))
                {
                    if (file.Length != job.Total) throw new InvalidDataException();
                    await file.ReadExactlyAsync(header, token);
                }
                if (!header.AsSpan(4,4).SequenceEqual("ftyp"u8) ||
                    Encoding.ASCII.GetString(header, 8, 4) is not ("mp42" or "mp41" or "isom" or "iso2" or "avc1"))
                    throw new InvalidDataException();
                await host.ValidateAsync(paths.Part, token);
                var hash = await Digest(paths.Part, token);
                if (Resolve(job).Paths != paths) throw new InvalidOperationException();
                paths.CheckStage();
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    Save(job with { State = "Finalizing", Digest = hash });
                }
                File.Move(paths.Part, paths.Prepared, false);
                Directory.Move(paths.Stage, paths.Folder);
                Save(job with { State = "Indexing" });
            }
            else
            {
                // A restart or scan retry can only validate an existing file, never re-download it.
                var target = Target(job.Target);
                if (!host.IsAdmin(job.Owner) || job.Destination == null ||
                    !DownloadPaths.Inside(target.Root, job.Destination)) throw new InvalidOperationException();
                DownloadPaths.CheckLinks(Path.GetDirectoryName(job.Destination)!);
                var file = new FileInfo(job.Destination);
                if (!file.Exists || file.LinkTarget != null || file.Length != job.Total ||
                    await Digest(job.Destination, token) != job.Digest) throw new InvalidDataException();
                Save(job with { State = "Indexing" });
            }
            if (!await host.IndexAsync(job.Destination!, token)) throw new IOException();
            Save(job with { State = "Done", Message = null });
        }
        catch (Exception ex)
        {
            logger.LogWarning("NetzkinoView Auftrag {Id}: {ErrorType}", job.Id, ex.GetType().Name);
            lock (_gate)
            {
                var state = job.State switch
                {
                    "Finalizing" => "Review",
                    "Indexing" => "IndexPending",
                    _ when token.IsCancellationRequested => _requested ?? "Paused",
                    _ => "Failed"
                };
                if (state == "Cancelled") CleanPart(job);
                var message = state switch
                {
                    "Review" => "Ablage manuell prüfen.",
                    "IndexPending" => "Bibliotheksaufnahme ausstehend.",
                    "Failed" when ex is InvalidOperationException => "Freigabe, Nutzer oder Ziel geändert.",
                    "Failed" when ex is InvalidDataException => "Datei oder Fortsetzung nicht verifiziert.",
                    "Failed" when ex is HttpRequestException or TaskCanceledException => "Übertragung fehlgeschlagen.",
                    "Failed" => "Ziel, Speicher und Schreibrechte prüfen.",
                    _ => null
                };
                Save(job with { State = state, Message = message });
            }
        }
    }
}
