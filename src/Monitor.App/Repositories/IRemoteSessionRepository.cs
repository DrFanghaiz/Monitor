using Monitor.App.Models;

namespace Monitor.App.Repositories;

public interface IRemoteSessionRepository
{
    int AddRemoteSession(string remoteType, string source = "process", string? operatorName = null,
        string? peerDeviceId = null, string? peerDeviceName = null, string? operatorSource = null,
        (string Tool, string Id)? confirmedDevice = null, DateTimeOffset? startedAt = null);
    void EndRemoteSession(int id, string endReason = "normal", DateTimeOffset? endedAt = null);
    void TouchRemoteSession(int id);
    void UpdateOperatorName(int id, string operatorName);
    bool UpdateOperator(int id, string operatorName, string operatorSource, bool completedOnly = false);
    void UpdateRemoteType(int id, string remoteType);
    void UpdateSessionIdentity(int id, string remoteType, string? peerDeviceId, string? peerDeviceName,
        string? operatorName, string operatorSource, (string Tool, string Id)? confirmedDevice = null, bool completedOnly = false);
    RemoteSession? GetActiveRemoteSession();
    List<RemoteSession> GetActiveRemoteSessions();
    void EndAllActiveRemoteSessions(string endReason);
    List<RemoteSession> GetRecentRemoteSessions(int limit = 20, bool includeActive = true);

    /// <summary>按范围(today/this month/all)与关键字查询远程会话。</summary>
    /// <summary>查询远程会话。<paramref name="limit"/> 大于 0 时只返回最新的若干条（历史页用 500）。</summary>
    List<RemoteSession> GetStatisticsSessions(DateTime from, DateTime until);
    List<RemoteSession> GetRemoteSessions(string filterMode = "all", string search = "", int limit = 0);
    HistoryPage<RemoteSession> GetRemoteHistoryPage(string range, string search, int pageIndex, int pageSize);
    void DeleteRemoteSession(int id);
    int DeleteRemoteSessions(List<int> ids);
}
