using Microsoft.Data.Sqlite;
using Serilog;

namespace Monitor.App.Infrastructure.Database;

public class SchemaInitializer
{
    public static void Initialize(DbConnectionFactory factory)
    {
        using var conn = factory.CreateConnection();
        using var cmd = conn.CreateCommand();

        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS remote_sessions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                remote_type TEXT NOT NULL,
                start_time TEXT NOT NULL,
                end_time TEXT,
                duration_seconds INTEGER DEFAULT 0,
                is_active INTEGER DEFAULT 1,
                created_at TEXT DEFAULT (datetime('now', 'localtime'))
            );

            CREATE TABLE IF NOT EXISTS compute_sessions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                start_time TEXT NOT NULL,
                end_time TEXT,
                duration_seconds INTEGER DEFAULT 0,
                is_active INTEGER DEFAULT 1,
                last_seen_at TEXT DEFAULT '',
                process_count INTEGER DEFAULT 0,
                top_process TEXT DEFAULT '',
                attribution TEXT DEFAULT '',
                operator_name TEXT DEFAULT '',
                peer_device_name TEXT DEFAULT '',
                peer_ip TEXT DEFAULT '',
                editor TEXT DEFAULT '',
                project TEXT DEFAULT '',
                remote_session_id INTEGER,
                created_at TEXT DEFAULT (datetime('now', 'localtime'))
            );

            CREATE TABLE IF NOT EXISTS compute_processes (
                pid INTEGER NOT NULL,
                start_utc_ticks INTEGER NOT NULL,
                process_name TEXT NOT NULL,
                start_time TEXT NOT NULL,
                first_seen_at TEXT NOT NULL,
                last_seen_at TEXT NOT NULL,
                is_observed INTEGER NOT NULL DEFAULT 1,
                candidate_name TEXT,
                candidate_remote_session_id INTEGER,
                candidate_tool TEXT,
                candidate_observed_from TEXT,
                candidate_observed_to TEXT,
                confirmed_name TEXT,
                PRIMARY KEY (pid, start_utc_ticks)
            );

            CREATE TABLE IF NOT EXISTS schema_meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TEXT DEFAULT (datetime('now', 'localtime'))
            );
        ";
        cmd.ExecuteNonQuery();

        DropLegacyTables(conn);
        MigrateRemoteSessions(conn);
        MigrateComputeSessions(conn);
        NormalizeActiveRemoteSessions(conn);
        RepairHistory(conn);
        CreateIndexes(conn);
        SetSchemaVersion(conn, "9");
    }

    /// <summary>移除已下线的本地手动计时、预约与审计数据表（预约/审计 0 使用，启动时删除）。</summary>
    private static void DropLegacyTables(SqliteConnection conn)
    {
        foreach (var table in new[] { "usage_records", "reservations", "audit_log" })
        {
            try
            {
                using var check = conn.CreateCommand();
                check.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name=@Name";
                check.Parameters.AddWithValue("@Name", table);
                if (check.ExecuteScalar() == null)
                    continue;

                using var drop = conn.CreateCommand();
                drop.CommandText = $"DROP TABLE IF EXISTS {table}";
                drop.ExecuteNonQuery();
                Log.Information("Dropped legacy {Table} table", table);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to drop legacy {Table} table", table);
            }
        }
    }

    private static void MigrateRemoteSessions(SqliteConnection conn)
    {
        var existing = GetExistingColumns(conn, "remote_sessions");

        AddColumnIfMissing(conn, "remote_sessions", "operator_name", "TEXT DEFAULT ''", existing);
        AddColumnIfMissing(conn, "remote_sessions", "source", "TEXT DEFAULT 'process'", existing);
        AddColumnIfMissing(conn, "remote_sessions", "end_reason", "TEXT DEFAULT ''", existing);
        AddColumnIfMissing(conn, "remote_sessions", "last_seen_at", "TEXT DEFAULT ''", existing);
        AddColumnIfMissing(conn, "remote_sessions", "peer_device_id", "TEXT DEFAULT ''", existing);
        AddColumnIfMissing(conn, "remote_sessions", "peer_device_name", "TEXT DEFAULT ''", existing);
        AddColumnIfMissing(conn, "remote_sessions", "operator_source", "TEXT DEFAULT ''", existing);
        AddColumnIfMissing(conn, "remote_sessions", "confirmed_device_tool", "TEXT", existing);
        AddColumnIfMissing(conn, "remote_sessions", "confirmed_device_id", "TEXT", existing);
    }

    /// <summary>
    /// 计算会话补充字段（schema 6）：
    /// editor/project 让历史记录能显示“哪个 IDE、哪个项目”，
    /// remote_session_id 把计算任务挂到触发它的那次远程会话上——
    /// 典型场景是远程进来启动计算任务后立刻断开远控，任务仍然属于那次远控。
    /// </summary>
    private static void MigrateComputeSessions(SqliteConnection conn)
    {
        var existing = GetExistingColumns(conn, "compute_sessions");
        AddColumnIfMissing(conn, "compute_sessions", "last_seen_at", "TEXT DEFAULT ''", existing);
        AddColumnIfMissing(conn, "compute_sessions", "editor", "TEXT DEFAULT ''", existing);
        AddColumnIfMissing(conn, "compute_sessions", "project", "TEXT DEFAULT ''", existing);
        AddColumnIfMissing(conn, "compute_sessions", "remote_session_id", "INTEGER", existing);
    }

    private static void NormalizeActiveRemoteSessions(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        // 4.7.19：启动时的“收尾”同样要以最后一次心跳为准。
        // 旧实现用「现在」结算，等于把「上次关机到这次开机」的空档也记成远程占用时长。
        cmd.CommandText = @"
            UPDATE remote_sessions
            SET
                end_time = COALESCE(NULLIF(last_seen_at, ''), datetime('now', 'localtime')),
                duration_seconds = MAX(0, CAST((julianday(COALESCE(NULLIF(last_seen_at, ''), datetime('now', 'localtime'))) - julianday(start_time)) * 86400 AS INTEGER)),
                is_active = 0,
                end_reason = 'app_restarted'
            WHERE is_active = 1
              AND id NOT IN (
                  SELECT id
                  FROM remote_sessions
                  WHERE is_active = 1
                  ORDER BY datetime(start_time) DESC, id DESC
                  LIMIT 1
              );
        ";
        cmd.ExecuteNonQuery();
    }

    private static void CreateIndexes(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE INDEX IF NOT EXISTS idx_remote_sessions_start_time ON remote_sessions(start_time);
            CREATE INDEX IF NOT EXISTS idx_remote_sessions_last_seen ON remote_sessions(last_seen_at);
            CREATE UNIQUE INDEX IF NOT EXISTS idx_remote_sessions_one_active ON remote_sessions(is_active) WHERE is_active = 1;
            CREATE INDEX IF NOT EXISTS idx_compute_sessions_start_time ON compute_sessions(start_time);
            CREATE INDEX IF NOT EXISTS idx_compute_sessions_one_active ON compute_sessions(is_active) WHERE is_active = 1;
            CREATE INDEX IF NOT EXISTS idx_compute_processes_observed ON compute_processes(is_observed) WHERE is_observed = 1;
        ";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 4.7.19（schema 7）：修复历史数据里被旧逻辑写坏的部分。
    /// 只跑一次（靠 schema_meta 的版本号判断），三项都只做「按现有证据重算/清噪」，不凭空造数据：
    /// 1) created_at 以前用 CURRENT_TIMESTAMP 存的是 UTC，与 start_time 的本地时间差 4~8 小时；
    /// 2) 被 app_restarted / deduplicated 结算的会话，结束时间改回 last_seen_at 并重算时长；
    /// 3) 计算会话里时长 ≤2 秒、或进程数为 0 的碎片行（旧逻辑瞬时进程也会开一条会话）直接删除。
    /// </summary>
    private static void RepairHistory(SqliteConnection conn)
    {
        if (GetSchemaVersion(conn) is { } version && int.TryParse(version, out var parsed) && parsed >= 7)
            return;

        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE remote_sessions
                SET created_at = datetime(created_at, 'localtime')
                WHERE created_at IS NOT NULL AND created_at <> '';

                UPDATE compute_sessions
                SET created_at = datetime(created_at, 'localtime')
                WHERE created_at IS NOT NULL AND created_at <> '';

                UPDATE remote_sessions
                SET end_time = last_seen_at,
                    duration_seconds = MAX(0, CAST((julianday(last_seen_at) - julianday(start_time)) * 86400 AS INTEGER))
                WHERE last_seen_at IS NOT NULL AND last_seen_at <> ''
                  AND is_active = 0
                  AND end_time IS NOT NULL
                  AND datetime(end_time) > datetime(last_seen_at);

                DELETE FROM compute_sessions
                WHERE is_active = 0
                  AND (COALESCE(duration_seconds, 0) <= 2 OR COALESCE(process_count, 0) = 0);
            ";
            cmd.ExecuteNonQuery();
            Log.Information("History repair (schema 7) applied");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "History repair failed");
        }
    }

    private static string? GetSchemaVersion(SqliteConnection conn)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM schema_meta WHERE key = 'schema_version'";
            return cmd.ExecuteScalar() as string;
        }
        catch
        {
            return null;
        }
    }

    private static void SetSchemaVersion(SqliteConnection conn, string version)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO schema_meta(key, value, updated_at)
            VALUES('schema_version', @Version, datetime('now', 'localtime'))
            ON CONFLICT(key) DO UPDATE SET
                value = excluded.value,
                updated_at = excluded.updated_at;
        ";
        cmd.Parameters.AddWithValue("@Version", version);
        cmd.ExecuteNonQuery();
    }

    private static HashSet<string> GetExistingColumns(SqliteConnection conn, string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            columns.Add(reader.GetString(reader.GetOrdinal("name")));
        }
        return columns;
    }

    private static void AddColumnIfMissing(SqliteConnection conn, string table,
        string column, string type, HashSet<string> existing)
    {
        if (existing.Contains(column))
        {
            Log.Debug("Column {Column} already exists in {Table}, skipping", column, table);
            return;
        }

        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
            cmd.ExecuteNonQuery();
            Log.Information("Added column {Column} to {Table}", column, table);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to add column {Column} to {Table}", column, table);
            throw;
        }
    }
}
