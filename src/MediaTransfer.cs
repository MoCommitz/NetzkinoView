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

    public static async Task<string> CopyAsync(HttpClient client, Uri uri, DownloadPaths paths, DownloadJob job,
        Action<DownloadJob, long> checkpoint, CancellationToken token, int limitKiB = 0)
    {
        DownloadPaths.CheckLinks(paths.Stage);
        var part = new FileInfo(paths.Part);
        if (part.LinkTarget != null) throw new IOException();
        long offset = part.Exists ? part.Length : 0;
        if (offset < job.Bytes || (offset > 0 && (job.Total == null || offset > job.Total ||
            !EntityTagHeaderValue.TryParse(job.Tag, out var saved) || saved.IsWeak || saved.Tag == "*")))
            throw new InvalidDataException("Keine sichere Fortsetzung.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(paths.Part, part.Exists ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (output.Length != offset) throw new IOException();
        if (offset > 0)
        {
            job = job with { Bytes = offset, Hashed = 0 };
            checkpoint(job, 0);
            await AppendFileAsync(output, hash, n => checkpoint(job with { Hashed = n }, 0), token);
            job = job with { Hashed = offset };
        }
        if (offset > 0 && offset == job.Total)
        {
            checkpoint(job with { Bytes = offset }, 0);
            return Convert.ToHexString(hash.GetHashAndReset());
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

        DownloadPaths.CheckSpace(paths.Stage, total - offset);
        DownloadPaths.CheckSpace(paths.Root, total - offset);
        job = job with { Bytes = offset, Total = total, Tag = tag };
        checkpoint(job, 0);
        await using var input = await response.Content.ReadAsStreamAsync(token);

        var buffer = new byte[131072];
        var watch = Stopwatch.StartNew();
        long last = 0;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            int n;
            try { n = await input.ReadAsync(buffer.AsMemory(0, limitKiB is > 0 and < 128 ? limitKiB * 1024 : buffer.Length), idle.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new HttpRequestException("Timeout"); }
            if (n == 0) break;
            if (n > total - job.Bytes) throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0, n), token);
            hash.AppendData(buffer, 0, n);
            job = job with { Bytes = job.Bytes + n, Hashed = job.Bytes + n };
            if (limitKiB > 0)
            {
                var delay = (job.Bytes - offset) / (1024d * limitKiB) - watch.Elapsed.TotalSeconds;
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), token);
            }
            if (watch.ElapsedMilliseconds - last >= 1000)
            {
                last = watch.ElapsedMilliseconds;
                DownloadPaths.CheckSpace(paths.Stage, total - job.Bytes);
                checkpoint(job, (long)((job.Bytes - offset) / watch.Elapsed.TotalSeconds));
            }
        }
        await output.FlushAsync(token);
        checkpoint(job, 0);
        if (job.Bytes != total) throw new HttpRequestException("Incomplete");
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
