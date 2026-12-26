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
    private sealed class Transfer(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public string? Requested;
        public long Speed;
        public DownloadJob? Snapshot;
    }
    private readonly Dictionary<Guid, Transfer> _active = new();
    public DownloadJob Current(DownloadJob saved)
    {
        lock (_gate)
            return _active.TryGetValue(saved.Id, out var transfer) &&
                Volatile.Read(ref transfer.Snapshot) is { } live && live.State == saved.State ? live : saved;
    }
    public long Speed(Guid id)
    {
        lock (_gate) return _active.TryGetValue(id, out var transfer) ? Interlocked.Read(ref transfer.Speed) : 0;
    }

    public async Task<long?> SizeAsync(long id, CancellationToken token)
    {
        var film = catalog.DownloadFilm(id);
        if (film == null || DownloadPolicy.Blocked(film, host.Country, DateTimeOffset.UtcNow, grants) != null)
            return null;
        using var client = clients.CreateClient("NetzkinoView.Transfer");
        using var request = new HttpRequestMessage(HttpMethod.Head, DownloadPolicy.Source(film.Streaming!));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        return response.StatusCode == System.Net.HttpStatusCode.OK && response.Content.Headers.ContentLength > 0
            ? response.Content.Headers.ContentLength : null;
    }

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

    public Guid Enqueue(long id, Guid owner, string? subscription = null, string? expectedTarget = null)
    {
        var film = catalog.DownloadFilm(id) ?? throw new InvalidOperationException();
        var job = new DownloadJob(Guid.NewGuid(), id, owner, host.Selected, film.Title,
            Identity(film), DateTimeOffset.UtcNow.ToString("O"));
        if (subscription != null && (subscription != film.Imdb || expectedTarget != job.Target))
            throw new InvalidOperationException();
        Resolve(job);
        lock (_gate)
        {
            catalog.SaveJob(job.Record(subscription == null ? "Eingereiht" : "Über IMDb-Abo eingereiht"), true, subscription);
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
            if (job.State == "Running" && _active.TryGetValue(id, out var transfer) && action is "pause" or "cancel")
            {
                transfer.Requested = action == "pause" ? "Paused" : "Cancelled";
                transfer.Cancellation.Cancel();
                return;
            }
            if (job.State == "IndexPending" && action == "index")
                job = job with { State = "Indexing", Owner = owner, IndexAfter = null };
            else if (job.State is "Paused" or "Failed" && !job.ChecksumMismatch && action == "resume")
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
            catalog.SaveJob((job with { Message = null }).Record(action switch
            {
                "resume" => "Fortsetzung angefordert", "index" => "Erneuter Scan angefordert",
                "pause" => "Pausiert", _ => "Abgebrochen"
            }));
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

    private string PublishedPath(DownloadJob job)
    {
        if (!host.IsAdmin(job.Owner) || job.Destination == null ||
            !DownloadPaths.Inside(Target(job.Target).Root, job.Destination)) throw new InvalidOperationException();
        DownloadPaths.CheckLinks(Path.GetDirectoryName(job.Destination)!);
        var file = new FileInfo(job.Destination);
        if (!file.Exists || file.LinkTarget != null || file.Length != job.Total) throw new InvalidDataException();
        return job.Destination;
    }

    private void Reconcile(DownloadJob pending)
    {
        try
        {
            if (!host.IsIndexed(PublishedPath(pending))) return;
            lock (_gate)
            {
                var current = catalog.Jobs().FirstOrDefault(j => j.Id == pending.Id);
                if (current is not { State: "IndexPending", Step: 6 } || current.Destination != pending.Destination) return;
                catalog.SaveJob((current with { State = "Done", Message = null, IndexAfter = null }).Record("In Jellyfin gefunden"));
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug("NetzkinoView: Bibliotheksstatus {Id} nicht verfügbar ({Type})", pending.Id, ex.GetType().Name);
        }
    }

    private void FlushDeferred(DownloadJob[] pending, DateTimeOffset now)
    {
        foreach (var group in pending.Where(j => j.IndexAfter <= now).GroupBy(j => j.Target))
        {
            try
            {
                var ready = new List<DownloadJob>();
                foreach (var job in group)
                {
                    try
                    {
                        if (host.IsIndexed(PublishedPath(job))) Reconcile(job);
                        else ready.Add(job);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
                    {
                        FinishDeferred(job,null,"Datei, Ziel oder Berechtigung prüfen.");
                    }
                }
                if (ready.Count == 0) continue;
                var folder = ready.Count == 1 ? Path.GetDirectoryName(ready[0].Destination!)! : Target(group.Key).Root;
                var next = catalog.ReserveIndex(group.Key,now,host.LibraryIntervalMinutes);
                if (next == null) host.NotifyFolder(folder);
                foreach (var job in ready)
                    FinishDeferred(job,next,next == null ? "Bibliotheksaktualisierung angefordert." : "Bibliotheksaktualisierung vorgemerkt.");
            }
            catch (Exception ex)
            {
                logger.LogWarning("NetzkinoView: Sammelaktualisierung {Type}",ex.GetType().Name);
            }
        }
    }

    private void FinishDeferred(DownloadJob job, DateTimeOffset? next, string message)
    {
        lock (_gate)
        {
            var current = catalog.Jobs().FirstOrDefault(j => j.Id == job.Id);
            if (current?.State != "IndexPending" || current.IndexAfter != job.IndexAfter) return;
            catalog.SaveJob((current with { IndexAfter = next, Message = message }).Record(message));
        }
    }

    private async Task RunQueue(CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            foreach (var job in catalog.Jobs().Where(j => j.State == "Running"))
                catalog.SaveJob((job with { State = "Paused", Message = "Serverneustart" }).Record("Nach Serverneustart pausiert"));
        }
        var tasks = new List<Task>();
        var nextCheck = DateTimeOffset.MinValue;
        var checkDelay = 1;
        DownloadJob[] pending = [];
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { Schedule(); }
                catch (Exception ex)
                {
                    logger.LogError("NetzkinoView: Warteschlange {ErrorType}", ex.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }
                var now = DateTimeOffset.UtcNow;
                var due = pending.Min(j => j.IndexAfter);
                if (due <= now)
                {
                    FlushDeferred(pending,now);
                    nextCheck = now.AddMinutes(1);
                    checkDelay = 1;
                }
                else if (pending.Length == 0)
                {
                    nextCheck = DateTimeOffset.MinValue;
                    checkDelay = 1;
                }
                else if (DateTimeOffset.UtcNow >= nextCheck)
                {
                    foreach (var item in pending)
                    {
                        stoppingToken.ThrowIfCancellationRequested();
                        Reconcile(item);
                    }
                    nextCheck = DateTimeOffset.UtcNow.AddMinutes(checkDelay);
                    checkDelay = Math.Min(15, checkDelay * 2);
                }
                if (due > now && due < nextCheck) nextCheck = due.Value;
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                if (tasks.Count > 0) wake.CancelAfter(TimeSpan.FromSeconds(3));
                else if (pending.Length > 0)
                    wake.CancelAfter(TimeSpan.FromSeconds(Math.Clamp((nextCheck - DateTimeOffset.UtcNow).TotalSeconds,1,900)));
                try { await _wake.Reader.ReadAsync(wake.Token); }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
            }
        }
        finally { await Task.WhenAll(tasks); }

        void Schedule()
        {
            tasks.RemoveAll(t => t.IsCompletedSuccessfully);
            lock (_gate)
            {
                var slots = Math.Clamp(host.ParallelDownloads, 1, 4) - _active.Count;
                var jobs = catalog.Jobs();
                pending = jobs.Where(j => j.State == "IndexPending" && j.Step == 6 && !_active.ContainsKey(j.Id)).ToArray();
                foreach (var item in jobs.Where(j => !_active.ContainsKey(j.Id) &&
                    j.State is "Queued" or "Indexing" or "Finalizing").Take(slots))
                {
                    var job = item;
                    if (job.State == "Queued") catalog.SaveJob(job = job with { State = "Running", Message = null });
                    var transfer = new Transfer(CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
                    _active.Add(job.Id, transfer);
                    tasks.Add(Task.Run(async () =>
                    {
                        try { await ExecuteJob(job, transfer); }
                        catch (Exception ex) { logger.LogError("Auftrag {Id}: {ErrorType}", job.Id, ex.GetType().Name); }
                        finally
                        {
                            lock (_gate)
                            {
                                _active.Remove(job.Id);
                                transfer.Cancellation.Dispose();
                                _wake.Writer.TryWrite(true);
                            }
                        }
                    }));
                }
            }
        }
    }

    private async Task ExecuteJob(DownloadJob job, Transfer transfer)
    {
        var token = transfer.Cancellation.Token;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var previousMs = job.ActiveMs;
        var started = job.Started ?? DateTimeOffset.UtcNow;
        var verify = host.VerifyDownloadSha256;
        long stepStart = 0;
        ProgressEstimate estimate = new();
        bool prefix = false;
        long lastWrite = -5000;
        void Save(DownloadJob next, long speed = 0, bool progressOnly = false)
        {
            var elapsed = clock.ElapsedMilliseconds;
            var readingPrefix = verify && next.Step == 2 && next.Hashed < next.Bytes;
            if (prefix != readingPrefix) estimate = new();
            prefix = readingPrefix;
            long? remaining = null;
            if (next.Step is 2 or 4 && next.State is "Running" or "Indexing" or "Finalizing")
            {
                var total = prefix ? next.Bytes : next.Total ?? 0;
                var done = prefix || next.Step == 4 ? next.Hashed : next.Bytes;
                remaining = estimate.Observe(done, total, elapsed);
            }
            next = next with { Started = started, ActiveMs = previousMs + elapsed, StepMs = elapsed - stepStart,
                SampledAt = DateTimeOffset.UtcNow, RemainingSeconds = remaining };
            if (!progressOnly || elapsed - lastWrite >= 5000)
            {
                catalog.SaveJob(next);
                lastWrite = elapsed;
            }
            job = next;
            Volatile.Write(ref transfer.Snapshot, next);
            Interlocked.Exchange(ref transfer.Speed, speed);
        }
        void Step(int number, string text)
        {
            stepStart = clock.ElapsedMilliseconds;
            estimate = new();
            Save((job with { Step = number, Hashed = 0 }).Record(text));
            logger.LogInformation("NetzkinoView {Id} {Step}/6: {Text}", job.Id, number, text);
        }
        async Task<string> Verify(string path)
        {
            Step(4, "SHA-256 der Datei prüfen");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var file = File.OpenRead(path);
            await MediaTransfer.AppendFileAsync(file, hash, n => Save(job with { Hashed = n }, progressOnly: true), token);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        try
        {
            if (job.State == "Running")
            {
                job = job with { VerificationSkipped = !verify, Digest = verify ? job.Digest : null };
                Step(1, "Freigabe, Ziel und Speicher prüfen");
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
                string? hash;
                for (int attempt = 0; ; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    if (Resolve(job).Paths != paths) throw new InvalidOperationException();
                    try
                    {
                        var label = verify ? "Download und SHA-256" : "Download";
                        Step(2, attempt == 0 ? label : $"{label} · Versuch {attempt + 1}");
                        hash = await MediaTransfer.CopyAsync(client, source, paths, job, (next, speed) =>
                        {
                            Save(next, speed, progressOnly: speed > 0 || (verify && next.Hashed < next.Bytes));
                            if (DownloadPolicy.Blocked(film, host.Country, DateTimeOffset.UtcNow, grants) != null)
                                throw new InvalidOperationException();
                        }, token, Math.Clamp(host.LimitKiB, 0, 1000000), verify);
                        break;
                    }
                    catch (Exception e) when (attempt < 2 && !token.IsCancellationRequested &&
                        e is HttpRequestException or TaskCanceledException)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1 << attempt), token);
                    }
                }
                if (job.Digest != null && job.Digest != hash)
                {
                    job = job with { ChecksumMismatch = true };
                    throw new InvalidDataException();
                }
                if (verify) Save(job with { Digest = hash });
                Step(3, "Medienprüfung");
                var header = new byte[12];
                await using (var file = File.OpenRead(paths.Part))
                {
                    if (file.Length != job.Total) throw new InvalidDataException();
                    await file.ReadExactlyAsync(header, token);
                }
                if (!header.AsSpan(4,4).SequenceEqual("ftyp"u8) ||
                    Encoding.ASCII.GetString(header, 8, 4) is not ("mp42" or "mp41" or "isom" or "iso2" or "avc1"))
                    throw new InvalidDataException();
                var quality = await host.ValidateAsync(paths.Part, token);
                Save((job with { Quality = quality }).Record("Medienprüfung bestanden"));
                if (!verify)
                {
                    paths.CheckStage();
                    if (new FileInfo(paths.Part).Length != job.Total) throw new InvalidDataException();
                    Step(4, "Dateivergleich laut Einstellung übersprungen");
                }
                else if (await Verify(paths.Part) != hash)
                {
                    job = job with { ChecksumMismatch = true };
                    throw new InvalidDataException();
                }
                Step(5, verify ? "Prüfsumme bestätigt, Datei ablegen" : "Datei ablegen");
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
            else if (job.State == "Indexing" && job.Step == 6)
            {
                // Only the library acknowledgement is missing. Never repeat the media transfer or hash.
                PublishedPath(job);
            }
            else
            {
                // A restart or scan retry can only validate an existing file, never re-download it.
                var destination = PublishedPath(job);
                if (verify && job.Digest != null)
                {
                    job = job with { VerificationSkipped = false };
                    if (await Verify(destination) != job.Digest) throw new InvalidDataException();
                }
                else
                {
                    Step(3, "Medienprüfung vor erneutem Bibliotheksscan");
                    await host.ValidateAsync(destination, token);
                }
                Save(job with { State = "Indexing" });
            }
            Step(6, "Jellyfin-Bibliothek aktualisieren");
            if (!host.IsIndexed(job.Destination!))
            {
                var next = catalog.ReserveIndex(job.Target,DateTimeOffset.UtcNow,host.LibraryIntervalMinutes);
                if (next != null)
                {
                    const string message = "Bibliotheksaktualisierung vorgemerkt.";
                    Save((job with { State = "IndexPending", Message = message, IndexAfter = next }).Record(message));
                    return;
                }
                if (!await host.IndexAsync(job.Destination!, token)) throw new IOException();
            }
            Save((job with { State = "Done", Message = null }).Record("Abgeschlossen"));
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
                    _ when token.IsCancellationRequested => transfer.Requested ?? "Paused",
                    _ => "Failed"
                };
                if (state == "Cancelled") CleanPart(job);
                var message = state switch
                {
                    "Review" => "Ablage manuell prüfen.",
                    "IndexPending" when ex is InvalidDataException or InvalidOperationException => "Datei, Ziel oder Berechtigung prüfen.",
                    "IndexPending" => "Jellyfin hat die Aufnahme noch nicht bestätigt.",
                    "Failed" when ex is InvalidOperationException => "Freigabe, Nutzer oder Ziel geändert.",
                    "Failed" when job.Step == 3 => "Medienprüfung fehlgeschlagen. MP4, Bild und Ton prüfen.",
                    "Failed" when job.ChecksumMismatch => "SHA-256 stimmt nicht überein. Auftrag abbrechen und neu starten.",
                    "Failed" when ex is InvalidDataException => "Datei oder Fortsetzung nicht verifiziert.",
                    "Failed" when ex is HttpRequestException or TaskCanceledException => "Übertragung fehlgeschlagen.",
                    "Failed" => "Ziel, Speicher und Schreibrechte prüfen.",
                    _ => null
                };
                Save((job with { State = state, Message = message }).Record(message ?? (state == "Paused" ? "Pausiert" : "Abgebrochen")));
            }
        }
    }
}
