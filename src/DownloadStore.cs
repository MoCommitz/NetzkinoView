using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed record JobEvent(DateTimeOffset Time, int Step, string Text);

public sealed record DownloadJob(Guid Id, long FilmId, Guid Owner, string Target, string Title,
    string Identity, string Created, string State = "Queued", long Bytes = 0, long? Total = null,
    string? Tag = null, string? Message = null, string? Digest = null, string? Destination = null,
    int Step = 0, long Hashed = 0, string? Quality = null, JobEvent[]? Events = null, bool ChecksumMismatch = false,
    bool VerificationSkipped = false, DateTimeOffset? Started = null, long ActiveMs = 0,
    long StepMs = 0, DateTimeOffset? SampledAt = null, long? RemainingSeconds = null, DateTimeOffset? IndexAfter = null)
{
    public DownloadJob Record(string text) => this with
    {
        Events = (Events ?? []).TakeLast(39).Append(new JobEvent(DateTimeOffset.UtcNow, Step, text)).ToArray()
    };
}

public sealed partial class Catalog
{
    // Reserve the first request atomically, including across simultaneous completions and restarts.
    public DateTimeOffset? ReserveIndex(string target, DateTimeOffset now, int minutes)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT started FROM index_requests WHERE target=$target";
        cmd.Parameters.AddWithValue("$target",target);
        if (cmd.ExecuteScalar() is long previous)
        {
            var start = DateTimeOffset.FromUnixTimeMilliseconds(previous);
            var next = start.AddMinutes(Math.Clamp(minutes,0,1440));
            if (start <= now && next > now) return next;
        }
        cmd.CommandText = "INSERT OR REPLACE INTO index_requests VALUES($target,$now)";
        cmd.Parameters.AddWithValue("$now",now.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
        tx.Commit();
        return null;
    }

    public Film? DownloadFilm(long id)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT raw FROM films WHERE id=$id AND misses=0";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is string raw ? Film.Parse(JsonSerializer.Deserialize<JsonElement>(raw)) : null;
    }

    public List<DownloadJob> Jobs(bool history = false)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = history
            ? "SELECT payload FROM downloads WHERE state IN ('Done','Cancelled') ORDER BY rowid DESC LIMIT 25"
            : "SELECT payload FROM downloads WHERE state NOT IN ('Done','Cancelled') ORDER BY rowid";
        using var rows = cmd.ExecuteReader();
        var result = new List<DownloadJob>();
        while (rows.Read()) result.Add(JsonSerializer.Deserialize<DownloadJob>(rows.GetString(0))!);
        return result;
    }

    public void SaveJob(DownloadJob job, bool insert = false, string? subscription = null)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        using var tx = subscription == null ? null : db.BeginTransaction();
        cmd.Transaction = tx;
        if (subscription != null)
        {
            cmd.CommandText = """
                UPDATE watchlist SET target=NULL,status='Download beauftragt'
                WHERE imdb=$imdb AND owner=$owner AND target=$target
                AND NOT EXISTS (SELECT 1 FROM downloads d JOIN films f ON f.id=d.film
                    WHERE f.imdb=$imdb AND d.state!='Cancelled')
                """;
            cmd.Parameters.AddWithValue("$imdb", subscription);
            cmd.Parameters.AddWithValue("$owner", job.Owner.ToString("N"));
            cmd.Parameters.AddWithValue("$target", job.Target);
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException();
            cmd.Parameters.Clear();
        }
        cmd.CommandText = insert
            ? "INSERT INTO downloads VALUES($id,'netzkino',$film,$target,$state,$payload)"
            : "UPDATE downloads SET state=$state,payload=$payload WHERE id=$id";
        if (insert)
        {
            cmd.Parameters.AddWithValue("$film", job.FilmId);
            cmd.Parameters.AddWithValue("$target", job.Target);
        }
        cmd.Parameters.AddWithValue("$id", job.Id.ToString("N"));
        cmd.Parameters.AddWithValue("$state", job.State);
        cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(job));
        try
        {
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException();
            tx?.Commit();
        }
        catch (SqliteException e) when (e.SqliteExtendedErrorCode == 2067)
        {
            throw new InvalidOperationException("Auftrag bereits vorhanden.");
        }
    }
}
