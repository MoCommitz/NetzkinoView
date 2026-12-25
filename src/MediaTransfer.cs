using System.Diagnostics;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http.Headers;

namespace Jellyfin.Plugin.NetzkinoView;

public static class MediaTransfer
{
    public static async Task AppendFileAsync(Stream file, IncrementalHash hash, Action<long> progress, CancellationToken token)
    {
        var buffer = new byte[131072];
        var clock = Stopwatch.StartNew();
        long bytes = 0;
        int n;
        while ((n = await file.ReadAsync(buffer, token)) > 0)
        {
            hash.AppendData(buffer, 0, n);
            bytes += n;
            if (clock.ElapsedMilliseconds < 500) continue;
            progress(bytes);
            clock.Restart();
        }
        progress(bytes);
    }

    public static async Task<string?> CopyAsync(HttpClient client, Uri uri, DownloadPaths paths, DownloadJob job,
        Action<DownloadJob, long> checkpoint, CancellationToken token, int limitKiB = 0, bool verify = false)
    {
        DownloadPaths.CheckLinks(paths.Stage);
        var part = new FileInfo(paths.Part);
        if (part.LinkTarget != null) throw new IOException();
        long offset = part.Exists ? part.Length : 0;
        if (offset < job.Bytes || (offset > 0 && (job.Total == null || offset > job.Total ||
            !EntityTagHeaderValue.TryParse(job.Tag, out var saved) || saved.IsWeak || saved.Tag == "*")))
            throw new InvalidDataException("Keine sichere Fortsetzung.");
        using var hash = verify ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        await using var output = new FileStream(paths.Part, part.Exists ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (output.Length != offset) throw new IOException();
        if (hash == null)
        {
            output.Position = offset;
            job = job with { Bytes = offset, Hashed = 0 };
        }
        else if (offset > 0)
        {
            job = job with { Bytes = offset, Hashed = 0 };
            checkpoint(job, 0);
            await AppendFileAsync(output, hash, n => checkpoint(job with { Hashed = n }, 0), token);
            job = job with { Hashed = offset };
        }
        if (offset > 0 && offset == job.Total)
        {
            checkpoint(job with { Bytes = offset }, 0);
            return hash == null ? null : Convert.ToHexString(hash.GetHashAndReset());
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(job.Tag!));
        }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.Headers.RetryAfter != null && !response.IsSuccessStatusCode)
            throw new InvalidDataException("Später erneut versuchen.");
        if ((int)response.StatusCode >= 500 || (int)response.StatusCode is 408 or 429)
            throw new HttpRequestException("Temporary", null, response.StatusCode);
        var headers = response.Content.Headers;
        var tag = response.Headers.ETag is { IsWeak: false } etag && etag.Tag != "*" ? etag.Tag : null;
        if (headers.ContentEncoding.Count != 0 || headers.ContentLength is not > 0)
            throw new InvalidDataException("Unbekannte Dateigröße.");
        long total = headers.ContentLength.Value;
        if (offset > 0)
        {
            var range = headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent || tag != job.Tag ||
                range?.Unit != "bytes" || range.From != offset || range.To != job.Total - 1 ||
                range.Length != job.Total || total != job.Total - offset)
                throw new InvalidDataException("Ungültige Fortsetzung.");
            total = job.Total!.Value;
        }
        else if (response.StatusCode != HttpStatusCode.OK || headers.ContentRange != null)
            throw new InvalidDataException("Unerwartete Antwort.");

        var volume = DownloadPaths.Volume(paths.Stage);
        DownloadPaths.CheckSpace(volume, total - offset);
        DownloadPaths.CheckSpace(paths.Root, total - offset);
        job = job with { Bytes = offset, Total = total, Tag = tag };
        checkpoint(job, 0);
        await using var input = await response.Content.ReadAsStreamAsync(token);

        var buffer = new byte[131072];
        var watch = Stopwatch.StartNew();
        long last = 0;
        long lastBytes = offset;
        double due = 0;
        long bytes = offset;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            int n;
            try { n = await input.ReadAsync(buffer.AsMemory(0, limitKiB is > 0 and < 128 ? limitKiB * 1024 : buffer.Length), idle.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new HttpRequestException("Timeout"); }
            if (n == 0) break;
            if (n > total - bytes) throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0, n), token);
            hash?.AppendData(buffer, 0, n);
            bytes += n;
            if (limitKiB > 0)
            {
                var now = watch.Elapsed.TotalSeconds;
                // Allow at most 50 ms of catch-up after slow network reads.
                due = Math.Max(now - 0.05, due) + n / (1024d * limitKiB);
                var delay = due - now;
                if (delay >= 0.01) await Task.Delay(TimeSpan.FromSeconds(delay), token);
            }
            if (watch.ElapsedMilliseconds - last >= 1000)
            {
                var elapsed = watch.ElapsedMilliseconds;
                DownloadPaths.CheckSpace(volume, total - bytes);
                checkpoint(job with { Bytes = bytes, Hashed = verify ? bytes : 0 }, (bytes - lastBytes) * 1000 / (elapsed - last));
                last = elapsed;
                lastBytes = bytes;
            }
        }
        await output.FlushAsync(token);
        checkpoint(job with { Bytes = bytes, Hashed = verify ? bytes : 0 }, 0);
        if (bytes != total) throw new HttpRequestException("Incomplete");
        return hash == null ? null : Convert.ToHexString(hash.GetHashAndReset());
    }
}
