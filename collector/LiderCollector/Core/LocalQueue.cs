using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace LiderCollector.Core;

/// <summary>
/// SQLite-backed offline queue.  When the server is unreachable, payloads are persisted
/// here and replayed in FIFO order once connectivity is restored.
/// Thread-safe; all operations serialize through a single connection with WAL mode.
/// </summary>
public sealed class LocalQueue : IDisposable, IQueueStore, LiderCollector.Dlp.IQueueSink
{
    private readonly SqliteConnection _conn;
    private readonly object _lock = new();

    /// <summary>Set when the queue file was unreadable at start: the damaged file was moved aside (kept for analysis) and a fresh queue started instead of crash-looping.</summary>
    public string? QuarantinedFile { get; private set; }

    public LocalQueue(string dbPath)
    {
        SqliteConnection? c = null;
        try { c = OpenRaw(dbPath); if (!QuickCheck(c)) { c.Dispose(); c = null; } }
        catch { c?.Dispose(); c = null; }
        if (c is null)
        {
            QuarantinedFile = Quarantine(dbPath);
            c = OpenRaw(dbPath);
        }
        _conn = c;
    }

    private static SqliteConnection OpenRaw(string dbPath)
    {
        var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWriteCreate;Pooling=False;");
        try
        {
            conn.Open();
            Run(conn, "PRAGMA journal_mode=WAL;");
            Run(conn, "PRAGMA synchronous=FULL;");     // a queued item survives a power loss / service kill (WAL + FULL: committed = on disk)
            Run(conn, """
                CREATE TABLE IF NOT EXISTS queue (
                    id        INTEGER PRIMARY KEY AUTOINCREMENT,
                    endpoint  TEXT    NOT NULL,
                    payload   TEXT    NOT NULL,
                    created   INTEGER NOT NULL DEFAULT (unixepoch()),
                    attempts  INTEGER NOT NULL DEFAULT 0
                );
                """);
            return conn;
        }
        catch { conn.Dispose(); throw; }   // never leave a handle on a damaged file: it has to be moved aside
    }

    private static void Run(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    private static bool QuickCheck(SqliteConnection c)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA quick_check;";
        return string.Equals(cmd.ExecuteScalar()?.ToString(), "ok", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Quarantine(string dbPath)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            string moved = dbPath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            if (File.Exists(dbPath)) File.Move(dbPath, moved);
            foreach (var ext in new[] { "-wal", "-shm" }) try { File.Delete(dbPath + ext); } catch { }
            return moved;
        }
        catch { return null; }
    }

    /// <summary>Bytes the queued payloads occupy (the disk the queue consumes is at least this).</summary>
    public long SizeBytes()
    {
        lock (_lock)
        {
            var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(SUM(LENGTH(payload)), 0) FROM queue;";
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
        }
    }

    /// <summary>
    /// Retention limits: items older than <paramref name="maxAgeSeconds"/> go first, then the OLDEST items until the count and the byte size are within bounds. Returns what was dropped and why
    /// (age | items | size) so the loss is reported, never silent. A limit of 0 switches that limit off.
    /// </summary>
    public (int Dropped, string? Reason) EnforceLimits(long maxItems, long maxBytes, long maxAgeSeconds)
    {
        lock (_lock)
        {
            int dropped = 0; string? reason = null;
            int Exec(string sql, params (string, object)[] p) { var c = _conn.CreateCommand(); c.CommandText = sql; foreach (var (k, v) in p) c.Parameters.AddWithValue(k, v); return c.ExecuteNonQuery(); }
            if (maxAgeSeconds > 0) { int n = Exec("DELETE FROM queue WHERE created < unixepoch() - $a;", ("$a", maxAgeSeconds)); if (n > 0) { dropped += n; reason = "age"; } }
            if (maxItems > 0)
            {
                var c = _conn.CreateCommand(); c.CommandText = "SELECT COUNT(*) FROM queue;"; long count = Convert.ToInt64(c.ExecuteScalar() ?? 0L);
                if (count > maxItems) { int n = Exec("DELETE FROM queue WHERE id IN (SELECT id FROM queue ORDER BY id LIMIT $n);", ("$n", count - maxItems)); if (n > 0) { dropped += n; reason = "items"; } }
            }
            if (maxBytes > 0)
            {
                // keep the NEWEST items whose cumulative size fits the budget, drop everything older (one statement)
                int n = Exec("DELETE FROM queue WHERE id IN (SELECT id FROM (SELECT id, SUM(LENGTH(payload)) OVER (ORDER BY id DESC) AS keep FROM queue) WHERE keep > $m);", ("$m", maxBytes));
                if (n > 0) { dropped += n; reason = "size"; }
            }
            return (dropped, reason);
        }
    }

    /// <summary>Enqueue a payload for later delivery to the given API endpoint path.</summary>
    public void Enqueue(string endpoint, object payload)
    {
        string json = JsonSerializer.Serialize(payload);
        lock (_lock)
        {
            var cmd = _conn.CreateCommand();
            cmd.CommandText = "INSERT INTO queue (endpoint, payload) VALUES ($ep, $pl);";
            cmd.Parameters.AddWithValue("$ep", endpoint);
            cmd.Parameters.AddWithValue("$pl", json);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Peek at the oldest pending items (up to <paramref name="count"/>).
    /// Returns id + endpoint + payload JSON; does NOT remove them.
    /// </summary>
    public IReadOnlyList<QueueItem> Peek(int count = 10)
    {
        lock (_lock)
        {
            var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT id, endpoint, payload, attempts FROM queue ORDER BY id LIMIT $n;";
            cmd.Parameters.AddWithValue("$n", count);
            using var reader = cmd.ExecuteReader();
            var list = new List<QueueItem>();
            while (reader.Read())
                list.Add(new QueueItem(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3)));
            return list;
        }
    }

    /// <summary>Remove a successfully delivered item by id.</summary>
    public void Acknowledge(long id)
    {
        lock (_lock)
        {
            var cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM queue WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Increment the attempt counter so runaway retries can be detected.</summary>
    public void IncrementAttempts(long id)
    {
        lock (_lock)
        {
            var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE queue SET attempts = attempts + 1 WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Remove items that have failed too many times (poison messages).</summary>
    public int PurgeExceeded(int maxAttempts = 20)
    {
        lock (_lock)
        {
            var cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM queue WHERE attempts >= $max;";
            cmd.Parameters.AddWithValue("$max", maxAttempts);
            return cmd.ExecuteNonQuery();
        }
    }

    public long Count()
    {
        lock (_lock)
        {
            var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM queue;";
            return (long)(cmd.ExecuteScalar() ?? 0L);
        }
    }

    /// <summary>Unix time the oldest waiting item was queued, or null when the queue is empty.</summary>
    public long? OldestCreated()
    {
        lock (_lock)
        {
            var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT MIN(created) FROM queue;";
            var v = cmd.ExecuteScalar();
            return v is null or DBNull ? null : Convert.ToInt64(v);
        }
    }

    private void Execute(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _conn.Dispose();

    public record QueueItem(long Id, string Endpoint, string PayloadJson, int Attempts);
}
