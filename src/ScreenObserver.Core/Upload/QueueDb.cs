using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ScreenObserver.Core.Upload;

/// <summary>
/// SQLite-backed upload queue (queue.db). Insert-only enqueue with dedup,
/// crash-safe state transitions, WAL mode for concurrent reader/writer.
/// </summary>
public sealed class QueueDb : IDisposable
{
    private readonly string _connectionString;
    private readonly object _lock = new();
    private SqliteConnection? _connection;

    public QueueDb(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
    }

    private SqliteConnection Open()
    {
        lock (_lock)
        {
            if (_connection is not null) return _connection;
            var conn = new SqliteConnection(_connectionString);
            conn.Open();
            Execute(conn, "PRAGMA journal_mode=WAL");
            Execute(conn, """
                CREATE TABLE IF NOT EXISTS upload_queue (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    relative_path TEXT NOT NULL UNIQUE,
                    absolute_path TEXT NOT NULL,
                    bytes INTEGER NOT NULL,
                    state TEXT NOT NULL DEFAULT 'pending',
                    attempts INTEGER NOT NULL DEFAULT 0,
                    last_error TEXT,
                    queued_at TEXT NOT NULL,
                    uploaded_at TEXT,
                    file_sha256 TEXT
                );
                """);
            Execute(conn, "CREATE INDEX IF NOT EXISTS ix_queue_state ON upload_queue(state)");
            Execute(conn, "CREATE INDEX IF NOT EXISTS ix_queue_state_attempts ON upload_queue(state, attempts)");
            _connection = conn;
            return conn;
        }
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Insert a task (no-op when the relative path is already queued). Returns null when deduped.</summary>
    public UploadTask? Enqueue(string relativePath, string absolutePath, long bytes, string? sha256)
    {
        lock (_lock)
        {
            var conn = Open();
            using (var exists = conn.CreateCommand())
            {
                exists.CommandText = "SELECT COUNT(*) FROM upload_queue WHERE relative_path = $p";
                exists.Parameters.AddWithValue("$p", relativePath);
                var count = Convert.ToInt64(exists.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (count > 0) return null;
            }
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO upload_queue (relative_path, absolute_path, bytes, state, attempts, queued_at, file_sha256)
                VALUES ($p, $a, $b, 'pending', 0, $q, $s);
                SELECT id FROM upload_queue WHERE relative_path = $p;
                """;
            cmd.Parameters.AddWithValue("$p", relativePath);
            cmd.Parameters.AddWithValue("$a", absolutePath);
            cmd.Parameters.AddWithValue("$b", bytes);
            cmd.Parameters.AddWithValue("$q", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$s", (object?)sha256 ?? DBNull.Value);
            var id = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            return new UploadTask(id, relativePath, absolutePath, bytes, UploadState.Pending, 0, null,
                DateTime.UtcNow, null, sha256);
        }
    }

    /// <summary>Fetch up to <paramref name="limit"/> tasks that are due (pending, or failed with retries left).</summary>
    public List<UploadTask> DequeueNext(int limit, int maxAttempts)
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            // maxAttempts = 0 means unlimited retries.
            cmd.CommandText = maxAttempts > 0
                ? """
                    SELECT * FROM upload_queue
                    WHERE state = 'pending' OR (state = 'failed' AND attempts < $max)
                    ORDER BY id LIMIT $limit
                    """
                : """
                    SELECT * FROM upload_queue
                    WHERE state = 'pending' OR state = 'failed'
                    ORDER BY id LIMIT $limit
                    """;
            cmd.Parameters.AddWithValue("$max", maxAttempts);
            cmd.Parameters.AddWithValue("$limit", limit);
            return ReadAll(cmd);
        }
    }

    /// <summary>All tasks in a given state (for diagnostics / the settings UI).</summary>
    public List<UploadTask> ListByState(UploadState state, int limit)
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM upload_queue WHERE state = $s ORDER BY id DESC LIMIT $limit";
            cmd.Parameters.AddWithValue("$s", StateToString(state));
            cmd.Parameters.AddWithValue("$limit", limit);
            return ReadAll(cmd);
        }
    }

    /// <summary>Queued (pending/failed) tasks in enqueue order — used by the upload agent loop.</summary>
    public List<UploadTask> ListPending(int limit)
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM upload_queue WHERE state = 'pending' OR state = 'uploading' ORDER BY id LIMIT $limit";
            cmd.Parameters.AddWithValue("$limit", limit);
            return ReadAll(cmd);
        }
    }

    public int CountByState(UploadState state)
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM upload_queue WHERE state = $s";
            cmd.Parameters.AddWithValue("$s", StateToString(state));
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    public void MarkUploading(long id)
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE upload_queue SET state = 'uploading' WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void MarkDone(long id)
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE upload_queue SET state = 'done', uploaded_at = $t, last_error = NULL WHERE id = $id";
            cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void MarkFailed(long id, string error, int maxAttempts)
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            // Attempts increments; with maxAttempts>0 the DequeueNext filter stops retrying at the cap.
            cmd.CommandText = """
                UPDATE upload_queue
                SET state = 'failed', attempts = attempts + 1, last_error = $e
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$e", error);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Force a state (user actions: skip task, retry, flush).</summary>
    public void MarkState(long id, UploadState state)
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE upload_queue SET state = $s WHERE id = $id";
            cmd.Parameters.AddWithValue("$s", StateToString(state));
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Reset all failed tasks back to pending (manual retry from the settings UI).</summary>
    public int RetryAllFailed()
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE upload_queue SET state = 'pending', attempts = 0, last_error = 'manual retry' WHERE state IN ('failed', 'aborted')";
            return cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Drop done rows to keep the database small.</summary>
    public int RemoveDone()
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM upload_queue WHERE state = 'done'";
            return cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Flush (queue flush): remove every not-yet-uploaded row. Done rows are kept for audit.</summary>
    public int FlushPending()
    {
        lock (_lock)
        {
            var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM upload_queue WHERE state IN ('pending', 'uploading', 'failed', 'aborted')";
            return cmd.ExecuteNonQuery();
        }
    }

    public void Compact()
    {
        lock (_lock)
        {
            var conn = Open();
            Execute(conn, "VACUUM");
        }
    }

    private static List<UploadTask> ReadAll(SqliteCommand cmd)
    {
        var list = new List<UploadTask>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new UploadTask(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                ParseState(reader.GetString(4)),
                reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : DateTime.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.IsDBNull(8) ? null : DateTime.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }
        return list;
    }

    private static string StateToString(UploadState state) => state switch
    {
        UploadState.Pending => "pending",
        UploadState.Uploading => "uploading",
        UploadState.Done => "done",
        UploadState.Skipped => "skipped",
        UploadState.Failed => "failed",
        UploadState.Aborted => "aborted",
        _ => "pending",
    };

    private static UploadState ParseState(string text) => text switch
    {
        "pending" => UploadState.Pending,
        "uploading" => UploadState.Uploading,
        "done" => UploadState.Done,
        "skipped" => UploadState.Skipped,
        "failed" => UploadState.Failed,
        "aborted" => UploadState.Aborted,
        _ => UploadState.Pending,
    };

    public void Close()
    {
        lock (_lock)
        {
            _connection?.Dispose();
            _connection = null;
        }
    }

    public void Dispose() => Close();
}
