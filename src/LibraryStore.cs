using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed partial class Catalog
{
    // Match results become unknown immediately if an import changes the film identity.
    private const string MatchJoin = """
         LEFT JOIN library_matches ON film=films.id AND matched_title=films.title
         AND matched_year IS films.year AND matched_imdb IS films.imdb
        """;

    public LibraryReport LibraryStatus()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT completed FROM library_status),coalesce((SELECT scanned FROM library_status),0),
                count(*) FILTER(WHERE match_kind='exact'),
                count(*) FILTER(WHERE match_kind IN ('possible','ambiguous')),
                count(*) FILTER(WHERE match_kind IS NULL)
            FROM films
            """ + MatchJoin;
        using var row = cmd.ExecuteReader();
        row.Read();
        return new(row[0] as string, row.GetInt32(1), row.GetInt32(2), row.GetInt32(3), row.GetInt32(4));
    }

    internal async Task<LibraryReport> StoreMatchesAsync(int scanned,
        Func<string, int?, string?, (string Kind, int Count)> match, CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            var films = new List<(long Id, string Title, int? Year, string? Imdb)>();
            cmd.CommandText = "SELECT id,title,year,imdb FROM films";
            using (var row = cmd.ExecuteReader())
                while (row.Read())
                    films.Add((row.GetInt64(0), row.GetString(1), row.IsDBNull(2) ? null : row.GetInt32(2), row[3] as string));

            cmd.CommandText = "DELETE FROM library_matches";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO library_matches VALUES($id,$title,$year,$imdb,$kind,$count)";
            foreach (var f in films)
            {
                token.ThrowIfCancellationRequested();
                var result = match(f.Title, f.Year, f.Imdb);
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$id", f.Id);
                cmd.Parameters.AddWithValue("$title", f.Title);
                cmd.Parameters.AddWithValue("$year", (object?)f.Year ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$imdb", (object?)f.Imdb ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$kind", result.Kind);
                cmd.Parameters.AddWithValue("$count", result.Count);
                cmd.ExecuteNonQuery();
            }
            cmd.Parameters.Clear();
            cmd.CommandText = "INSERT OR REPLACE INTO library_status VALUES(1,$time,$scanned)";
            cmd.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$scanned", scanned);
            cmd.ExecuteNonQuery();
            token.ThrowIfCancellationRequested();
            tx.Commit();
            return LibraryStatus();
        }
        finally { _writer.Release(); }
    }
}
