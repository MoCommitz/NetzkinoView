using System.Security.Cryptography;
using System.Text.Json;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed record CategoryResult(string Slug, int Count, string? Error);
public sealed record SyncReport(string Id, string State, string Started, string? Finished,
    string? LastSuccess, int Seen, int Added, int Updated, int Missing, string[] Failures);

public sealed partial class Catalog
{
    internal void BeginSync(string id)
    {
        if (!Ready) throw new InvalidOperationException();
        if (!_writer.Wait(0)) throw new ImportBusyException();
        try
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO sync_runs(id,started,state) VALUES($id,$time,'Running')";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        catch { _writer.Release(); throw; }
    }

    internal void ReleaseSync() => _writer.Release();

    public SyncReport? LatestSync()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT id,state,started,finished,(SELECT max(finished) FROM sync_runs WHERE state='Success'),
                seen,added,updated,(SELECT count(*) FROM films WHERE misses>=2),failures
            FROM sync_runs ORDER BY rowid DESC LIMIT 1
            """;
        using var row = cmd.ExecuteReader();
        return !row.Read() ? null : new(row.GetString(0), row.GetString(1), row.GetString(2),
            row[3] as string, row[4] as string, row.GetInt32(5), row.GetInt32(6), row.GetInt32(7),
            row.GetInt32(8), JsonSerializer.Deserialize<string[]>(row.GetString(9))!);
    }

    internal static DateTimeOffset Modified(JsonElement post) =>
        post.TryGetProperty("modified", out var value) && value.ValueKind == JsonValueKind.String
            && value.TryGetDateTimeOffset(out var stamp) ? stamp : DateTimeOffset.MinValue;

    private static byte[] Fingerprint(JsonElement post)
    {
        var film = Film.Parse(post);
        string? Value(string name) => post.TryGetProperty(name, out var value) ? value.ToString() : null;
        return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Film = film with { Categories = film.Categories.Order().ToArray() },
            Description = Value("content"), Image = Value("thumbnail"), Slug = Value("slug"),
            Extra = post.TryGetProperty("custom_fields", out var fields) && fields.ValueKind == JsonValueKind.Object
                ? fields.EnumerateObject().Where(x => x.Name is "Duration" or "productionCountry" or "GEO_Availability_Exclusion")
                    .OrderBy(x => x.Name).Select(x => new { x.Name, x.Value }).ToArray() : null
        }));
    }

    internal void FinishSync(string id, string state, Dictionary<long, JsonElement> posts,
        List<CategoryResult> results, CancellationToken token)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        var now = DateTimeOffset.UtcNow.ToString("O");
        int added = 0, updated = 0;
        if (state == "Success")
        {
            cmd.CommandText = "UPDATE films SET misses=min(2,misses+1)";
            cmd.ExecuteNonQuery();
        }

        foreach (var (key, post) in posts)
        {
            token.ThrowIfCancellationRequested();
            cmd.Parameters.Clear();
            cmd.CommandText = "SELECT raw FROM films WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", key);
            bool changed = false;
            if (cmd.ExecuteScalar() is string previous)
            {
                using var old = JsonDocument.Parse(previous);
                if (Modified(old.RootElement) > Modified(post))
                {
                    cmd.CommandText = "UPDATE films SET misses=0,last_seen=$time WHERE id=$id";
                    cmd.Parameters.AddWithValue("$time", now);
                    cmd.ExecuteNonQuery();
                    continue;
                }
                changed = !Fingerprint(old.RootElement).SequenceEqual(Fingerprint(post));
                if (changed) updated++;
            }
            else added++;

            // A partial run may add links but must not remove earlier associations.
            Upsert(cmd, post, Film.Parse(post), now, state == "Success", changed);
        }

        foreach (var result in results)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = """
                INSERT INTO sync_categories(slug,attempt,success,error,count)
                VALUES($slug,$time,CASE WHEN $error IS NULL THEN $time END,$error,$count)
                ON CONFLICT(slug) DO UPDATE SET attempt=$time,error=$error,
                    success=coalesce(excluded.success,success),count=coalesce(excluded.count,count)
                """;
            cmd.Parameters.AddWithValue("$slug", result.Slug);
            cmd.Parameters.AddWithValue("$time", now);
            cmd.Parameters.AddWithValue("$error", (object?)result.Error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$count", result.Error == null ? result.Count : DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        cmd.Parameters.Clear();
        cmd.CommandText = """
            DELETE FROM categories WHERE id NOT IN (SELECT category FROM membership);
            UPDATE sync_runs SET state=$state,finished=$time,seen=$seen,added=$added,updated=$updated,
                failures=$errors WHERE id=$id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$time", now);
        cmd.Parameters.AddWithValue("$state", state);
        cmd.Parameters.AddWithValue("$seen", posts.Count);
        cmd.Parameters.AddWithValue("$added", added);
        cmd.Parameters.AddWithValue("$updated", updated);
        cmd.Parameters.AddWithValue("$errors", JsonSerializer.Serialize(results.Where(r => r.Error != null)
            .Select(r => r.Slug + " (" + r.Error + ")")));
        cmd.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        tx.Commit();
    }
}
