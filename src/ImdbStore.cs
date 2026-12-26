namespace Jellyfin.Plugin.NetzkinoView;

public sealed record ImdbSnapshot(string? Completed, int Titles, int Rated);

public sealed partial class Catalog
{
    public ImdbSnapshot ImdbStatus()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT completed FROM imdb_status),count(*),count(rating)
            FROM (SELECT imdb FROM films WHERE imdb IS NOT NULL UNION SELECT imdb FROM watchlist) ids
            LEFT JOIN imdb_titles ON imdb_titles.tconst=ids.imdb
            """;
        using var row = cmd.ExecuteReader();
        row.Read();
        return new(row[0] as string, row.GetInt32(1), row.GetInt32(2));
    }

    private (HashSet<string> Films, Dictionary<string, ImdbTitle> All) ImdbKeys()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT imdb,1 FROM films WHERE imdb IS NOT NULL UNION ALL SELECT imdb,0 FROM watchlist";
        using var row = cmd.ExecuteReader();
        var films = new HashSet<string>(StringComparer.Ordinal);
        var titles = new Dictionary<string, ImdbTitle>(StringComparer.Ordinal);
        while (row.Read())
        {
            var id = row.GetString(0);
            if (row.GetBoolean(1)) films.Add(id);
            titles.TryAdd(id,new ImdbTitle());
        }
        return (films,titles);
    }

    public async Task EnrichAsync(Func<Dictionary<string, ImdbTitle>, CancellationToken, Task> load,
        CancellationToken token)
    {
        if (!Ready) throw new InvalidOperationException();
        var (films,titles) = ImdbKeys();
        if (titles.Count == 0) throw new InvalidOperationException("Keine IMDb-IDs im Katalog.");
        await load(titles, token);
        token.ThrowIfCancellationRequested();

        // No SQLite write lock during network access. Discard a stale snapshot.
        await _writer.WaitAsync(token);
        try
        {
            var current = ImdbKeys();
            if (!films.SetEquals(current.Films))
                throw new InvalidOperationException("IMDb-IDs haben sich geändert.");
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM imdb_titles";
            cmd.ExecuteNonQuery();
            cmd.CommandText = """
                INSERT INTO imdb_titles(tconst,rating,votes,original_title,title_type,start_year,minutes)
                VALUES($id,$rating,$votes,$original,$type,$year,$minutes)
                """;
            foreach (var (id, t) in titles)
            {
                token.ThrowIfCancellationRequested();
                if (!current.All.ContainsKey(id)) continue;
                cmd.Parameters.Clear();
                void Set(string name, object? value) => cmd.Parameters.AddWithValue("$" + name, value ?? DBNull.Value);
                Set("id", id);
                Set("rating", t.Rating);
                Set("votes", t.Votes);
                Set("original", t.OriginalTitle);
                Set("type", t.Type);
                Set("year", t.Year);
                Set("minutes", t.Minutes);
                cmd.ExecuteNonQuery();
            }
            cmd.Parameters.Clear();
            cmd.CommandText = "INSERT OR REPLACE INTO imdb_status(id, completed) VALUES(1,$time)";
            cmd.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
            token.ThrowIfCancellationRequested();
            tx.Commit();
        }
        finally { _writer.Release(); }
    }
}
