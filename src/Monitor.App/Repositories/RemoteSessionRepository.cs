using Dapper;
using Monitor.App.Infrastructure.Database;
using Monitor.App.Models;

namespace Monitor.App.Repositories;

public class RemoteSessionRepository : IRemoteSessionRepository
{
    private readonly DbConnectionFactory _factory;

    public RemoteSessionRepository(DbConnectionFactory factory) => _factory = factory;

    public int AddRemoteSession(string remoteType, string source = "process", string? operatorName = null,
        string? peerDeviceId = null, string? peerDeviceName = null, string? operatorSource = null,
        (string Tool, string Id)? confirmedDevice = null, DateTimeOffset? startedAt = null)
    {
        using var conn = _factory.CreateConnection();
        var sql = @"INSERT INTO remote_sessions
                        (remote_type, start_time, source, operator_name, last_seen_at,
                         peer_device_id, peer_device_name, operator_source, confirmed_device_tool, confirmed_device_id)
                    VALUES (@Type, COALESCE(@StartedAt, datetime('now', 'localtime')), @Source, @OperatorName, datetime('now', 'localtime'),
                            @PeerDeviceId, @PeerDeviceName, @OperatorSource, @ConfirmedTool, @ConfirmedId);
                    SELECT last_insert_rowid();";
        return conn.ExecuteScalar<int>(sql, new
        {
            Type = remoteType,
            StartedAt = startedAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            Source = source,
            OperatorName = (object?)operatorName ?? DBNull.Value,
            PeerDeviceId = (object?)peerDeviceId ?? DBNull.Value,
            PeerDeviceName = (object?)peerDeviceName ?? DBNull.Value,
            OperatorSource = (object?)operatorSource ?? DBNull.Value,
            ConfirmedTool = confirmedDevice?.Tool,
            ConfirmedId = confirmedDevice?.Id
        });
    }

    public void EndRemoteSession(int id, string endReason = "normal", DateTimeOffset? endedAt = null)
    {
        using var conn = _factory.CreateConnection();
        var sql = @"UPDATE remote_sessions SET
                    end_time = MAX(start_time, COALESCE(@EndedAt, datetime('now', 'localtime'))),
                    duration_seconds = MAX(0, CAST(strftime('%s', COALESCE(@EndedAt, datetime('now', 'localtime'))) AS INTEGER)
                        - CAST(strftime('%s', start_time) AS INTEGER)),
                    is_active = 0,
                    end_reason = @EndReason
                    WHERE id = @Id";
        conn.Execute(sql, new { Id = id, EndReason = endReason, EndedAt = endedAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) });
    }

    public void TouchRemoteSession(int id)
    {
        using var conn = _factory.CreateConnection();
        var sql = @"UPDATE remote_sessions SET
                    last_seen_at = datetime('now', 'localtime')
                    WHERE id = @Id";
        conn.Execute(sql, new { Id = id });
    }

    public void UpdateOperatorName(int id, string operatorName)
    {
        using var conn = _factory.CreateConnection();
        conn.Execute(
            "UPDATE remote_sessions SET operator_name = @Name WHERE id = @Id",
            new { Id = id, Name = operatorName });
    }

    public bool UpdateOperator(int id, string operatorName, string operatorSource, bool completedOnly = false)
    {
        using var conn = _factory.CreateConnection();
        return conn.Execute(
            "UPDATE remote_sessions SET operator_name = @Name, operator_source = @Source WHERE id = @Id"
            + (completedOnly ? " AND is_active = 0 AND end_time <> ''" : ""),
            new { Id = id, Name = operatorName, Source = operatorSource }) == 1;
    }

    public void UpdateSessionIdentity(int id, string remoteType, string? peerDeviceId, string? peerDeviceName,
        string? operatorName, string operatorSource, (string Tool, string Id)? confirmedDevice = null, bool completedOnly = false)
    {
        using var conn = _factory.CreateConnection();
        conn.Execute(
            @"UPDATE remote_sessions SET
                remote_type = @Type,
                peer_device_id = @PeerId,
                peer_device_name = @PeerName,
                operator_name = CASE WHEN @CompletedOnly AND operator_source = 'manual' THEN operator_name ELSE @OperatorName END,
                operator_source = CASE WHEN @CompletedOnly AND operator_source = 'manual' THEN operator_source ELSE @Source END,
                confirmed_device_tool = COALESCE(@ConfirmedTool, confirmed_device_tool),
                confirmed_device_id = COALESCE(@ConfirmedId, confirmed_device_id)
              WHERE id = @Id AND (NOT @CompletedOnly OR is_active = 0)",
            new
            {
                Id = id,
                CompletedOnly = completedOnly,
                Type = remoteType,
                PeerId = (object?)peerDeviceId ?? DBNull.Value,
                PeerName = (object?)peerDeviceName ?? DBNull.Value,
                OperatorName = (object?)operatorName ?? DBNull.Value,
                Source = operatorSource,
                ConfirmedTool = confirmedDevice?.Tool,
                ConfirmedId = confirmedDevice?.Id
            });
    }

    public void UpdateRemoteType(int id, string remoteType)
    {
        using var conn = _factory.CreateConnection();
        conn.Execute(
            "UPDATE remote_sessions SET remote_type = @Type WHERE id = @Id",
            new { Id = id, Type = remoteType });
    }

    public RemoteSession? GetActiveRemoteSession()
    {
        var sessions = GetActiveRemoteSessions();
        return sessions.FirstOrDefault();
    }

    public List<RemoteSession> GetActiveRemoteSessions()
    {
        using var conn = _factory.CreateConnection();
        return conn.Query<RemoteSession>(
            @"SELECT id AS Id, remote_type AS RemoteType, start_time AS StartTime,
                     end_time AS EndTime, duration_seconds AS DurationSeconds,
                     is_active AS IsActive, created_at AS CreatedAt,
                     operator_name AS OperatorName, source AS Source,
                     end_reason AS EndReason, last_seen_at AS LastSeenAt,
                     peer_device_id AS PeerDeviceId, peer_device_name AS PeerDeviceName,
                     operator_source AS OperatorSource, confirmed_device_tool AS ConfirmedDeviceTool,
                     confirmed_device_id AS ConfirmedDeviceId
              FROM remote_sessions WHERE is_active = 1").AsList();
    }

    public void EndAllActiveRemoteSessions(string endReason)
    {
        using var conn = _factory.CreateConnection();
        // 4.7.19 修复：结束时间以最后一次心跳（last_seen_at）为准。
        // 旧代码用「现在」结算残留会话，进程被杀/关机时「下次启动的那一刻」并不代表会话真的持续到那时，
        // 实测把 6 秒的心跳记录记成了 73 分钟（id=33），历史与统计的时长因此系统性虚高。
        // last_seen_at 为空时才退回当前时间；时长做 0 下限保护。
        var sql = @"UPDATE remote_sessions SET
                    end_time = COALESCE(NULLIF(last_seen_at, ''), datetime('now', 'localtime')),
                    duration_seconds = MAX(0, CAST((julianday(COALESCE(NULLIF(last_seen_at, ''), datetime('now', 'localtime'))) - julianday(start_time)) * 86400 AS INTEGER)),
                    is_active = 0,
                    end_reason = @EndReason
                    WHERE is_active = 1";
        conn.Execute(sql, new { EndReason = endReason });
    }

    public List<RemoteSession> GetRecentRemoteSessions(int limit = 20, bool includeActive = true)
    {
        using var conn = _factory.CreateConnection();
        var where = includeActive ? "" : " WHERE is_active = 0";
        return conn.Query<RemoteSession>(SelectColumns + where + " ORDER BY start_time DESC LIMIT @Limit",
            new { Limit = limit }).AsList();
    }

    internal const string SelectColumns = @"SELECT id AS Id, remote_type AS RemoteType, start_time AS StartTime,
                     end_time AS EndTime, duration_seconds AS DurationSeconds,
                     is_active AS IsActive, created_at AS CreatedAt,
                     operator_name AS OperatorName, source AS Source,
                     end_reason AS EndReason, last_seen_at AS LastSeenAt,
                     peer_device_id AS PeerDeviceId, peer_device_name AS PeerDeviceName,
                     operator_source AS OperatorSource, confirmed_device_tool AS ConfirmedDeviceTool,
                     confirmed_device_id AS ConfirmedDeviceId
              FROM remote_sessions";

    public List<RemoteSession> GetStatisticsSessions(DateTime from, DateTime until)
    {
        // 以结束时间判断是否跨入统计区间，保留仍在进行和未写入结束时间的会话。
        using var conn = _factory.CreateConnection();
        const string sql = """
            SELECT start_time AS StartTime, end_time AS EndTime, is_active AS IsActive,
                   operator_name AS OperatorName, remote_type AS RemoteType
            FROM remote_sessions
            WHERE start_time < @Until AND (is_active = 1 OR end_time IS NULL OR end_time = '' OR end_time > @From)
            ORDER BY start_time DESC
            """;
        return conn.Query<RemoteSession>(sql, new
        {
            From = from.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            Until = until.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
        }).AsList();
    }

    public List<RemoteSession> GetRemoteSessions(string filterMode = "all", string search = "", int limit = 0)
    {
        using var conn = _factory.CreateConnection();
        var sql = SelectColumns;
        var where = new List<string>();

        if (filterMode == "today")
            where.Add("date(start_time) = date('now', 'localtime')");
        else if (filterMode == "this month")
            where.Add("strftime('%Y-%m', start_time) = strftime('%Y-%m', 'now', 'localtime')");

        var hasSearch = !string.IsNullOrWhiteSpace(search);
        if (hasSearch)
            where.Add("(operator_name LIKE @Q OR remote_type LIKE @Q OR peer_device_id LIKE @Q OR peer_device_name LIKE @Q)");

        if (where.Count > 0)
            sql += " WHERE " + string.Join(" AND ", where);
        sql += " ORDER BY start_time DESC";

        // 4.7.19：历史页只要最近 500 条。以前无 LIMIT，122 条时无感，但表会一直长，
        // 每次打开历史页都要把整张表读进内存再排序。
        if (limit > 0)
            sql += " LIMIT @Limit";

        return conn.Query<RemoteSession>(sql, new { Q = "%" + (search ?? "").Trim() + "%", Limit = limit }).AsList();
    }

    internal const string HistorySearch = """
            history_contains(operator_name, @Search) OR history_contains(remote_type, @Search)
            OR history_contains(peer_device_id, @Search) OR history_contains(peer_device_name, @Search)
            """;

    public HistoryPage<RemoteSession> GetRemoteHistoryPage(string range, string search, int pageIndex, int pageSize)
    {
        using var conn = _factory.CreateConnection();
        return HistoryQuery.Read<RemoteSession>(conn, SelectColumns, HistorySearch, range, search, pageIndex, pageSize);
    }

    private const string DeleteCompletedSessionSql =
        "DELETE FROM remote_sessions WHERE id = @Id AND is_active = 0 AND end_time <> ''";

    public void DeleteRemoteSession(int id)
    {
        using var conn = _factory.CreateConnection();
        conn.Execute(DeleteCompletedSessionSql, new { Id = id });
    }

    public int DeleteRemoteSessions(List<int> ids)
    {
        if (ids.Count == 0) return 0;
        using var conn = _factory.CreateConnection();
        using var tx = conn.BeginTransaction();
        var deleted = conn.Execute(DeleteCompletedSessionSql, ids.Distinct().Select(id => new { Id = id }), tx);
        tx.Commit();
        return deleted;
    }
}
