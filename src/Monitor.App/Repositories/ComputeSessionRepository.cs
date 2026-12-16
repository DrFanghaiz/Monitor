using Dapper;
using Monitor.App.Infrastructure.Database;
using Monitor.App.Models;

namespace Monitor.App.Repositories;

public class ComputeSessionRepository : IComputeSessionRepository
{
    private readonly DbConnectionFactory _factory;

    public ComputeSessionRepository(DbConnectionFactory factory) => _factory = factory;

    public int AddComputeSession(int processCount, string? topProcess, string? editor, string? project,
        DateTime? startTime = null)
    {
        using var conn = _factory.CreateConnection();
        // 4.7.19：允许由调用方指定开始时间。监控服务会把「观察期」的起点写回来，
        // 这样为了过滤抖动而延迟落库的 6 秒不会让历史时长凭空变短。
        conn.Execute(
            @"INSERT INTO compute_sessions(start_time, process_count, top_process, editor, project, is_active, last_seen_at)
              VALUES(COALESCE(NULLIF(@StartTime, ''), datetime('now','localtime')),
                     @ProcessCount, @TopProcess, @Editor, @Project, 1, datetime('now','localtime'));",
            new
            {
                StartTime = startTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                ProcessCount = processCount,
                TopProcess = topProcess ?? "",
                Editor = editor ?? "",
                Project = project ?? ""
            });
        return conn.ExecuteScalar<int>("SELECT last_insert_rowid();");
    }

    public void UpdateComputeSession(int id, int processCount, string? topProcess, string? editor, string? project)
    {
        using var conn = _factory.CreateConnection();
        conn.Execute(
            @"UPDATE compute_sessions
              SET process_count=@ProcessCount, top_process=@TopProcess,
                  editor=CASE WHEN @Editor='' THEN editor ELSE @Editor END,
                  project=CASE WHEN @Project='' THEN project ELSE @Project END
              WHERE id=@Id;",
            new
            {
                Id = id,
                ProcessCount = processCount,
                TopProcess = topProcess ?? "",
                Editor = editor ?? "",
                Project = project ?? ""
            });
    }

    public void UpdateComputeAttribution(int id, string attribution, string? operatorName,
        string? peerDeviceName, string? peerIp, int? remoteSessionId)
    {
        using var conn = _factory.CreateConnection();
        conn.Execute(
            @"UPDATE compute_sessions
              SET attribution=@Attribution, operator_name=@OperatorName,
                  peer_device_name=@PeerDeviceName, peer_ip=@PeerIp,
                  remote_session_id=@RemoteSessionId
              WHERE id=@Id;",
            new
            {
                Id = id,
                Attribution = attribution ?? "",
                OperatorName = operatorName ?? "",
                PeerDeviceName = peerDeviceName ?? "",
                PeerIp = peerIp ?? "",
                RemoteSessionId = remoteSessionId
            });
    }

    public void TouchComputeSession(int id)
    {
        using var conn = _factory.CreateConnection();
        conn.Execute("UPDATE compute_sessions SET last_seen_at=datetime('now','localtime') WHERE id=@Id AND is_active=1;",
            new { Id = id });
    }

    public void EndComputeSession(int id)
    {
        using var conn = _factory.CreateConnection();
        conn.Execute(
            @"UPDATE compute_sessions
              SET end_time=datetime('now','localtime'),
                  duration_seconds=CAST((julianday(datetime('now','localtime')) - julianday(start_time)) * 86400 AS INTEGER),
                  is_active=0
              WHERE id=@Id AND is_active=1;",
            new { Id = id });
    }

    public void EndAllActiveComputeSessions()
    {
        using var conn = _factory.CreateConnection();
        conn.Execute(
            @"UPDATE compute_sessions
              SET end_time=COALESCE(NULLIF(last_seen_at, ''), start_time),
                  duration_seconds=MAX(0, CAST((julianday(COALESCE(NULLIF(last_seen_at, ''), start_time)) - julianday(start_time)) * 86400 AS INTEGER)),
                  is_active=0
              WHERE is_active=1;");
    }

    internal const string SelectColumns = """
        SELECT id AS Id, start_time AS StartTime, end_time AS EndTime,
               duration_seconds AS DurationSeconds, is_active AS IsActive,
               process_count AS ProcessCount, top_process AS TopProcess,
               attribution AS Attribution, operator_name AS OperatorName,
               peer_device_name AS PeerDeviceName, peer_ip AS PeerIp,
               remote_session_id AS RemoteSessionId, editor AS Editor, project AS Project,
               created_at AS CreatedAt
        FROM compute_sessions
        """;

    public List<ComputeSession> GetRecentComputeSessions(int limit = 50)
    {
        using var conn = _factory.CreateConnection();
        return conn.Query<ComputeSession>(SelectColumns + " ORDER BY datetime(start_time) DESC, id DESC LIMIT @Limit",
            new { Limit = limit }).AsList();
    }

    internal const string HistorySearch = """
            history_contains(top_process, @Search) OR history_contains(editor, @Search)
            OR history_contains(project, @Search) OR history_contains(operator_name, @Search)
            OR history_contains(peer_device_name, @Search) OR history_contains(
                CASE attribution
                    WHEN 'remote' THEN '远程 · ' || COALESCE(NULLIF(trim(operator_name), ''),
                                      NULLIF(trim(peer_device_name), ''), '未绑定')
                    WHEN 'local' THEN '本机 · ' || @LocalUser
                    WHEN 'unknown' THEN '归属未确认'
                    ELSE '无归属'
                END, @Search)
            """;

    public HistoryPage<ComputeSession> GetComputeHistoryPage(string range, string search, int pageIndex, int pageSize)
    {
        using var conn = _factory.CreateConnection();
        return HistoryQuery.Read<ComputeSession>(conn, SelectColumns, HistorySearch, range, search, pageIndex, pageSize);
    }

    public ComputeSummary GetComputeSummary(int days)
    {
        days = Math.Max(1, days);
        var cutoff = DateTime.Today.AddDays(-(days - 1));
        var now = DateTime.Now;
        using var conn = _factory.CreateConnection();
        var rows = conn.Query<(string? StartTime, string? EndTime, bool IsActive, string? Attribution, string? OperatorName, string? Editor, string? Project)>(
            @"SELECT start_time AS StartTime, end_time AS EndTime, is_active AS IsActive,
                     attribution AS Attribution, operator_name AS OperatorName, editor AS Editor, project AS Project
              FROM compute_sessions
              WHERE is_active = 1
                 OR end_time IS NULL
                 OR datetime(end_time) >= @Cutoff;",
            new { Cutoff = cutoff.ToString("yyyy-MM-dd HH:mm:ss") });

        var included = new List<(string User, string Editor, string Project, int Seconds)>();
        foreach (var r in rows)
        {
            if (!DateTime.TryParse(r.StartTime, out var begin)) continue;
            DateTime end;
            if (r.IsActive || string.IsNullOrWhiteSpace(r.EndTime))
                end = now;
            else if (!DateTime.TryParse(r.EndTime, out end))
                continue;

            if (end <= cutoff || begin >= now || end <= begin) continue;
            var clippedStart = begin < cutoff ? cutoff : begin;
            var clippedEnd = end > now ? now : end;
            var secs = (int)Math.Round((clippedEnd - clippedStart).TotalSeconds);
            if (secs <= 0 && !r.IsActive) continue;
            var user = r.Attribution switch
            {
                "local" => "本机使用",
                "remote" when !string.IsNullOrWhiteSpace(r.OperatorName)
                    && !System.Net.IPAddress.TryParse(r.OperatorName.Trim(), out _) => r.OperatorName.Trim(),
                _ => "归属未确认"
            };
            var project = string.IsNullOrWhiteSpace(r.Project) ? "项目未识别" : r.Project.Trim();
            var editor = string.IsNullOrWhiteSpace(r.Editor) ? "编辑器未识别" : r.Editor.Trim();
            included.Add((user, editor, project, Math.Max(0, secs)));
        }

        IEnumerable<ComputeUsage> Group(string dimension, Func<(string User, string Editor, string Project, int Seconds), string> key) =>
            included.GroupBy(key, StringComparer.OrdinalIgnoreCase)
                .Select(group => new ComputeUsage(dimension, group.Key, group.Count(), group.Sum(row => (long)row.Seconds)))
                .OrderByDescending(group => group.TotalSeconds).ThenBy(group => group.Value, StringComparer.OrdinalIgnoreCase);
        return new ComputeSummary
        {
            Count = included.Count,
            TotalSeconds = included.Sum(row => (long)row.Seconds),
            Usage = [.. Group("使用人", row => row.User), .. Group("编辑器", row => row.Editor), .. Group("项目", row => row.Project)]
        };
    }
}
