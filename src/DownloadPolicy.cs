using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.NetzkinoView;

// Storage confirmation is separate from the mandatory catalog checks.
public interface IDownloadGrants
{
    bool AllowsStorage(Film film, string country, DateTimeOffset now);
}

public sealed class NetzkinoGrants(Func<bool> confirmed) : IDownloadGrants
{
    public bool AllowsStorage(Film film, string country, DateTimeOffset now) => confirmed();
}

public sealed record DownloadTarget(string Key, string Label, string Root);
public interface IDownloadHost
{
    int ParallelDownloads => 1;
    int LibraryIntervalMinutes => 30;
    int LimitKiB => 0;
    bool VerifyDownloadSha256 => false;
    string Country { get; }
    string Selected { get; }
    bool IsAdmin(Guid user);
    IReadOnlyList<DownloadTarget> Targets();
    Task<string> ValidateAsync(string path, CancellationToken token);
    bool IsIndexed(string path);
    void NotifyFolder(string folder);
    Task<bool> IndexAsync(string path, CancellationToken token);
}

public sealed class JellyfinDownloadHost(ILibraryManager library, ILibraryMonitor monitor,
    IUserManager users, IMediaEncoder encoder) : IDownloadHost
{
    public int ParallelDownloads => Plugin.Instance.Configuration.ParallelDownloads;
    public int LibraryIntervalMinutes => Plugin.Instance.Configuration.LibraryIntervalMinutes;
    public int LimitKiB => Plugin.Instance.Configuration.LimitKiB;
    public bool VerifyDownloadSha256 => Plugin.Instance.Configuration.VerifyDownloadSha256;
    public string Country => Plugin.Instance.Configuration.Country;
    public string Selected => Plugin.Instance.Configuration.DownloadTarget;

    public bool IsAdmin(Guid user) => user != Guid.Empty && users.GetUserById(user) is { } account
        && account.HasPermission(PermissionKind.IsAdministrator) && !account.HasPermission(PermissionKind.IsDisabled);

    public IReadOnlyList<DownloadTarget> Targets()
    {
        var folders = library.GetVirtualFolders(false);
        var roots = folders.SelectMany(f => f.Locations).Where(Path.IsPathFullyQualified)
            .Select(Path.GetFullPath).ToArray();
        var result = new List<DownloadTarget>();
        foreach (var f in folders.Where(f => f.CollectionType == CollectionTypeOptions.movies))
        {
            for (int i = 0; i < f.Locations.Length; i++)
            {
                var location = f.Locations[i];
                if (!Path.IsPathFullyQualified(location) || !Directory.Exists(location)) continue;
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
                var parent = Path.GetDirectoryName(root);
                if (parent == null || roots.Any(r => DownloadPaths.Inside(r, parent))) continue;
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(f.ItemId + "|" + root)));
                result.Add(new(key, f.Name + " · " + location, root));
            }
        }
        return result;
    }

    public async Task<string> ValidateAsync(string path, CancellationToken token)
    {
        var info = await encoder.GetMediaInfo(new MediaInfoRequest
        {
            MediaType = DlnaProfileType.Video,
            MediaSource = new MediaSourceInfo { Path = path, Protocol = MediaProtocol.File }
        }, token);
        if (info.RunTimeTicks is not > 0 || info.MediaStreams == null ||
            !info.MediaStreams.Any(s => s.Type == MediaStreamType.Video && s.Width > 0 && s.Height > 0) ||
            !info.MediaStreams.Any(s => s.Type == MediaStreamType.Audio) ||
            info.MediaStreams.Any(s => s.CodecTag is "encv" or "enca"))
            throw new InvalidDataException("Medienprüfung fehlgeschlagen.");
        var video = info.MediaStreams.First(s => s.Type == MediaStreamType.Video && s.Width > 0 && s.Height > 0);
        return $"{video.Width} × {video.Height} · {video.Codec}";
    }

    public bool IsIndexed(string path) => library.FindByPath(path, false) != null;
    public void NotifyFolder(string folder) => monitor.ReportFileSystemChanged(folder);

    public async Task<bool> IndexAsync(string path, CancellationToken token)
    {
        if (IsIndexed(path)) return true;
        NotifyFolder(Path.GetDirectoryName(path)!);
        for (int i = 0; i < 6; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            if (IsIndexed(path)) return true;
        }
        return false;
    }
}

public sealed record DownloadPaths(string Root, string Stage, string Folder, string Name)
{
    public string Part => Path.Combine(Stage, "media.part");
    public string Prepared => Path.Combine(Stage, Name);
    public string Final => Path.Combine(Folder, Name);

    public static bool Inside(string root, string path)
    {
        var rel = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public static DownloadPaths For(string root, Film film, Guid id)
    {
        if (!Path.IsPathFullyQualified(root) || Path.GetDirectoryName(root) is not { } parent)
            throw new InvalidDataException();
        var title = Regex.Replace(film.Title.Normalize(), @"[\p{C}<>:""/\\|?*]+", " ").Trim(' ', '.');
        if (title.Length == 0) throw new InvalidDataException();
        if (Regex.IsMatch(title, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase))
            title = "_" + title;
        if (title.Length > 160) title = title[..160];
        while (Encoding.UTF8.GetByteCount(title) > 160) title = title[..^1];
        title = title.TrimEnd(' ', '.');
        if (title.Length == 0) throw new InvalidDataException();
        if (char.IsHighSurrogate(title[^1])) title = title[..^1];
        var stem = title + (film.Year is >= 1800 and <= 2200 ? $" ({film.Year})" : "");
        var suffix = film.Imdb != null && Regex.IsMatch(film.Imdb, @"^tt[0-9]{1,18}$") ? $" [imdbid-{film.Imdb}]" : "";
        var folder = Path.GetFullPath(Path.Combine(root, stem + suffix));
        if (!Inside(root, folder)) throw new InvalidDataException();
        return new(root, Path.Combine(parent, ".netzkinoview-" + id.ToString("N")), folder, stem + ".mp4");
    }

    public static void CheckLinks(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.LinkTarget != null || (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new IOException("Verknüpfungen sind nicht zulässig.");
    }

    public static DriveInfo Volume(string path) =>
        DriveInfo.GetDrives().Where(d => Inside(d.Name, path))
            .OrderByDescending(d => d.Name.Length).FirstOrDefault() ?? throw new IOException();
    public static long Available(string path) => Volume(path).AvailableFreeSpace;

    public static void CheckSpace(string path, long required) => CheckSpace(Volume(path), required);

    public static void CheckSpace(DriveInfo volume, long required)
    {
        if (required < 0 || volume.AvailableFreeSpace - 512L * 1024 * 1024 < required)
            throw new IOException("Zu wenig Speicherplatz.");
    }

    public void CheckStage()
    {
        CheckLinks(Stage);
        foreach (var file in Directory.EnumerateFileSystemEntries(Stage))
            if (file != Part || new FileInfo(file).LinkTarget != null || Directory.Exists(file))
                throw new IOException("Unerwartete Datei im Arbeitsordner.");
    }
}

public static class DownloadPolicy
{
    public static string? Blocked(Film film, string country, DateTimeOffset time, IDownloadGrants grants)
    {
        if (film.Drm != false) return "DRM aktiv oder unbekannt.";
        if (!film.Offers.Contains("avod", StringComparer.OrdinalIgnoreCase) ||
            film.Offers.Contains("plus-exclusive", StringComparer.OrdinalIgnoreCase)) return "Kein freies Angebot.";
        if (!film.Countries.Contains(country, StringComparer.OrdinalIgnoreCase)) return "Land nicht freigegeben.";
        var now = time.ToUnixTimeMilliseconds();
        if (film.Start == null || film.End == null || now < film.Start || now > film.End) return "Lizenz nicht gültig.";
        if (string.IsNullOrWhiteSpace(film.Streaming)) return "Keine Datei.";
        if (!grants.AllowsStorage(film, country, time)) return "Manuelle Downloads sind in den Einstellungen deaktiviert.";
        return null;
    }

    public static Uri Source(string path)
    {
        var segments = path.Split('/');
        if (segments.Any(s => string.IsNullOrWhiteSpace(s) || s.Trim() is "." or ".." ||
            s.Any(c => char.IsControl(c) || "\\%?#:".Contains(c)))) throw new InvalidDataException();
        return new Uri("https://pmd.netzkino-seite.netzkino.de/" +
            string.Join("/", segments.Select(Uri.EscapeDataString)) + ".mp4");
    }
}
