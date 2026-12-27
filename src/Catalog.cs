using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed record Snapshot(long Films, long Categories, long Links, long Licensed, long Expiring,
    long UnknownDrm, string? LastImport);

public sealed partial class Catalog(string directory)
{
    private readonly SemaphoreSlim _writer = new(1, 1);
    public bool Ready { get; private set; }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "netzkinoview.db"),
            ForeignKeys = true,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    public void Initialize()
    {
        Directory.CreateDirectory(directory);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        var version = (long)cmd.ExecuteScalar()!;
        if (version > 8) throw new InvalidDataException("Unbekannte Schemaversion.");
        if (version is >= 1 and <= 7)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, $"netzkinoview-v{version}.backup.db"), Pooling = false
            }.ToString());
            backup.Open();
            db.BackupDatabase(backup);
        }
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        if (version == 0)
        {
            cmd.CommandText = """
                CREATE TABLE films(
                    id INTEGER PRIMARY KEY, title TEXT NOT NULL, year INTEGER, imdb TEXT, fsk INTEGER,
                    drm INTEGER, start INTEGER, end INTEGER, countries TEXT NOT NULL, offers TEXT NOT NULL,
                    genres TEXT NOT NULL, stars TEXT NOT NULL, director TEXT, streaming TEXT,
                    raw TEXT NOT NULL, first_seen TEXT NOT NULL, last_seen TEXT NOT NULL, changed TEXT NOT NULL);
                CREATE INDEX imdb_idx ON films(imdb);
                CREATE TABLE categories(id INTEGER PRIMARY KEY);
                CREATE TABLE membership(
                    film INTEGER REFERENCES films(id), category INTEGER REFERENCES categories(id),
                    PRIMARY KEY(film, category));
                CREATE TABLE imports(id INTEGER PRIMARY KEY, completed TEXT NOT NULL, films INTEGER NOT NULL);
                PRAGMA user_version=1;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 2)
        {
            cmd.CommandText = """
                ALTER TABLE films ADD COLUMN misses INTEGER NOT NULL DEFAULT 0;
                CREATE TABLE sync_runs(id TEXT PRIMARY KEY, started TEXT NOT NULL, finished TEXT,
                    state TEXT NOT NULL, added INTEGER DEFAULT 0, updated INTEGER DEFAULT 0,
                    seen INTEGER DEFAULT 0, failures TEXT DEFAULT '[]');
                CREATE TABLE sync_categories(slug TEXT PRIMARY KEY, attempt TEXT NOT NULL,
                    success TEXT, error TEXT, count INTEGER);
                PRAGMA user_version=2;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 3)
        {
            cmd.CommandText = """
                CREATE TABLE imdb_titles(tconst TEXT PRIMARY KEY, rating REAL, votes INTEGER,
                    original_title TEXT, title_type TEXT, start_year INTEGER, minutes INTEGER);
                CREATE TABLE imdb_status(id INTEGER PRIMARY KEY CHECK(id=1), completed TEXT NOT NULL);
                PRAGMA user_version=3;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 4)
        {
            cmd.CommandText = """
                CREATE TABLE library_matches(film INTEGER PRIMARY KEY REFERENCES films(id),
                    matched_title TEXT NOT NULL, matched_year INTEGER, matched_imdb TEXT,
                    match_kind TEXT NOT NULL, candidates INTEGER NOT NULL);
                CREATE TABLE library_status(singleton INTEGER PRIMARY KEY CHECK(singleton=1),
                    completed TEXT NOT NULL, scanned INTEGER NOT NULL);
                PRAGMA user_version=4;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 5)
        {
            cmd.CommandText = """
                CREATE TABLE downloads(id TEXT PRIMARY KEY, source TEXT NOT NULL, film INTEGER NOT NULL,
                    target TEXT NOT NULL, state TEXT NOT NULL, payload TEXT NOT NULL);
                CREATE UNIQUE INDEX active_download ON downloads(source,film,target)
                    WHERE state NOT IN ('Done','Cancelled');
                PRAGMA user_version=5;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 6)
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS watchlist(
                    imdb TEXT PRIMARY KEY, owner TEXT NOT NULL, target TEXT, status TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS category_names(category INTEGER PRIMARY KEY, label TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS favorites(film INTEGER PRIMARY KEY REFERENCES films(id));
                PRAGMA user_version=6;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 7)
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS index_requests(target TEXT PRIMARY KEY, started INTEGER NOT NULL);
                PRAGMA user_version=7;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 8)
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS watch_titles(
                    imdb TEXT PRIMARY KEY REFERENCES watchlist(imdb) ON DELETE CASCADE,
                    title TEXT NOT NULL, year INTEGER);
                PRAGMA user_version=8;
                """;
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = "UPDATE sync_runs SET state='Interrupted' WHERE state='Running'";
        cmd.ExecuteNonQuery();
        tx.Commit();
        Ready = true;
    }

    public async Task ImportAsync(Stream input, CancellationToken token)
    {
        if (!Ready) throw new InvalidOperationException();
        if (!await _writer.WaitAsync(0, token)) throw new ImportBusyException();
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            var seen = new HashSet<long>();
            var now = DateTimeOffset.UtcNow.ToString("O");
            await foreach (var post in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(input, cancellationToken: token))
            {
                token.ThrowIfCancellationRequested();
                var f = Film.Parse(post);
                var first = seen.Add(f.Id);
                Upsert(cmd, post, f, now, first, true);
            }

            if (seen.Count == 0) throw new InvalidDataException("Leerer Katalog.");
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$count", seen.Count);
            cmd.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
            cmd.CommandText = """
                DELETE FROM categories WHERE id NOT IN (SELECT category FROM membership);
                INSERT INTO imports(completed,films) VALUES($time,$count);
                """;
            cmd.ExecuteNonQuery();
            token.ThrowIfCancellationRequested();
            tx.Commit();
        }
        finally { _writer.Release(); }
    }

    private static void Upsert(SqliteCommand cmd, JsonElement post, Film f, string now, bool first, bool changed)
    {
        cmd.Parameters.Clear();
        void Set(string key, object? value) => cmd.Parameters.AddWithValue("$" + key, value ?? DBNull.Value);
        Set("id", f.Id);
        Set("title", f.Title);
        Set("year", f.Year);
        Set("imdb", f.Imdb);
        Set("fsk", f.Fsk);
        Set("drm", f.Drm);
        Set("start", f.Start);
        Set("end", f.End);
        Set("countries", JsonSerializer.Serialize(f.Countries));
        Set("offers", JsonSerializer.Serialize(f.Offers));
        Set("genres", JsonSerializer.Serialize(f.Genres));
        Set("stars", JsonSerializer.Serialize(f.Stars));
        Set("director", f.Director);
        Set("streaming", f.Streaming);
        Set("raw", post.GetRawText());
        Set("now", now);
        Set("changed", changed);
        cmd.CommandText = """
            INSERT INTO films(id,title,year,imdb,fsk,drm,start,end,countries,offers,genres,stars,
                director,streaming,raw,first_seen,last_seen,changed)
            VALUES($id,$title,$year,$imdb,$fsk,$drm,$start,$end,$countries,$offers,$genres,$stars,
                $director,$streaming,$raw,$now,$now,$now)
            ON CONFLICT(id) DO UPDATE SET title=$title,year=$year,imdb=$imdb,fsk=$fsk,drm=$drm,
                start=$start,end=$end,countries=$countries,offers=$offers,genres=$genres,stars=$stars,
                director=$director,streaming=$streaming,raw=$raw,last_seen=$now,misses=0,
                changed=CASE WHEN $changed AND raw<>$raw THEN $now ELSE changed END;
            """ + (first ? " DELETE FROM membership WHERE film=$id;" : "");
        cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
        Set("id", f.Id);
        cmd.CommandText = """
            INSERT OR IGNORE INTO categories VALUES($category);
            INSERT OR IGNORE INTO membership VALUES($id,$category);
            """;
        var category = cmd.Parameters.Add("$category", SqliteType.Integer);
        foreach (var id in f.Categories)
        {
            category.Value = id;
            cmd.ExecuteNonQuery();
        }
    }

    public Snapshot Status(string country, int days, DateTimeOffset time)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            WITH current AS (
                SELECT end FROM films WHERE start <= $time AND end >= $time
                AND EXISTS (SELECT 1 FROM json_each(countries) WHERE value = $country COLLATE NOCASE)
            )
            SELECT (SELECT count(*) FROM films), (SELECT count(*) FROM categories),
                (SELECT count(*) FROM membership), (SELECT count(*) FROM current),
                (SELECT count(*) FROM current WHERE end <= $until),
                (SELECT count(*) FROM films WHERE drm IS NULL),
                (SELECT completed FROM imports ORDER BY id DESC LIMIT 1)
            """;
        cmd.Parameters.AddWithValue("$country", country);
        cmd.Parameters.AddWithValue("$time", time.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$until", time.AddDays(Math.Clamp(days, 1, 365)).ToUnixTimeMilliseconds());
        using var row = cmd.ExecuteReader();
        row.Read();
        return new(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3),
            row.GetInt64(4), row.GetInt64(5), row.IsDBNull(6) ? null : row.GetString(6));
    }
}

public sealed class ImportBusyException : Exception;
