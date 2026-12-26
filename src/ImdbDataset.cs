using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed class ImdbTitle
{
    public double? Rating { get; set; }
    public long? Votes { get; set; }
    public string? OriginalTitle { get; set; }
    public string? Type { get; set; }
    public int? Year { get; set; }
    public int? Minutes { get; set; }
}

public static class ImdbDataset
{
    private const string Ratings = "tconst\taverageRating\tnumVotes";
    private const string Basics = "tconst\ttitleType\tprimaryTitle\toriginalTitle\tisAdult\tstartYear\tendYear\truntimeMinutes\tgenres";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // Keep only the compressed trailer, so even a stream cut just before its
    // checksum cannot silently replace a previously successful import.
    private sealed class Meter(Stream source) : Stream
    {
        private readonly byte[] _tail = new byte[4];
        public long Received { get; private set; }
        public uint Size => BinaryPrimitives.ReadUInt32LittleEndian(_tail);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var n = await source.ReadAsync(buffer, token);
            Received += n;
            if (Received > 1024L * 1024 * 1024) throw new InvalidDataException();
            var take = Math.Min(4, n);
            _tail.AsSpan(take).CopyTo(_tail);
            buffer.Span.Slice(n - take, take).CopyTo(_tail.AsSpan(4 - take));
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static async Task ReadAsync(Stream source, bool basics, Dictionary<string, ImdbTitle> wanted,
        CancellationToken token, long? contentLength = null, Action<long>? progress = null)
    {
        using var meter = new Meter(source);
        using var gzip = new GZipStream(meter, CompressionMode.Decompress);
        var buffer = new byte[256 * 1024];
        int used = 0, lines = 0;
        long total = 0;
        var found = new HashSet<string>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = await gzip.ReadAsync(buffer.AsMemory(used), token);
            if (read == 0) break;
            total += read;
            if (total > 3L * 1024 * 1024 * 1024) throw new InvalidDataException();
            progress?.Invoke(meter.Received);
            int start = 0;
            used += read;
            while (start < used)
            {
                int n = buffer.AsSpan(start, used - start).IndexOf((byte)'\n');
                if (n < 0) break;
                Parse(buffer.AsSpan(start, n), lines++ == 0, basics, wanted, found);
                start += n + 1;
            }
            used -= start;
            if (used == buffer.Length) throw new InvalidDataException();
            buffer.AsSpan(start, used).CopyTo(buffer);
        }
        if (used > 0) Parse(buffer.AsSpan(0, used), lines++ == 0, basics, wanted, found);
        if (lines < 2 || meter.Size != total || (contentLength.HasValue && contentLength != meter.Received))
            throw new InvalidDataException("Unvollständiger IMDb-Datensatz.");
    }

    private static void Parse(ReadOnlySpan<byte> line, bool header, bool basics,
        Dictionary<string, ImdbTitle> wanted, HashSet<string> found)
    {
        if (line.EndsWith("\r"u8)) line = line[..^1];
        if (header)
        {
            if (Utf8.GetString(line).TrimStart('\uFEFF') != (basics ? Basics : Ratings))
                throw new InvalidDataException("Unbekannter IMDb-Header.");
            return;
        }

        // Skip unrelated titles before decoding their metadata or allocating strings.
        int tab = line.IndexOf((byte)'\t');
        if (tab is < 3 or > 24 || !line.StartsWith("tt"u8)) throw new InvalidDataException();
        Span<char> key = stackalloc char[24];
        int length = Encoding.ASCII.GetChars(line[..tab], key);
        if (!wanted.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(key[..length], out var item)) return;
        var fields = Utf8.GetString(line).Split('\t');
        if (fields.Length != (basics ? 9 : 3) || !found.Add(fields[0])) throw new InvalidDataException();
        static string? Known(string s) => s is "" or @"\N" ? null : s;
        static int? Number(string s) => Known(s) == null ? null :
            int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : throw new InvalidDataException();
        if (basics)
        {
            item.Type = Known(fields[1]);
            item.OriginalTitle = Known(fields[3]) ?? Known(fields[2]);
            item.Year = Number(fields[5]);
            item.Minutes = Number(fields[7]);
        }
        else
        {
            if (Known(fields[1]) != null)
            {
                if (!double.TryParse(fields[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rating)
                    || !double.IsFinite(rating) || rating is < 1 or > 10) throw new InvalidDataException();
                item.Rating = rating;
            }
            item.Votes = Number(fields[2]);
        }
    }
}
