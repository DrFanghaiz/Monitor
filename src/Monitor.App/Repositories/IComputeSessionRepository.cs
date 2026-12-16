using Monitor.App.Models;

namespace Monitor.App.Repositories;

public interface IComputeSessionRepository
{
    /// <summary>开始一次计算会话；startTime 为空时用当前本地时间。</summary>
    int AddComputeSession(int processCount, string? topProcess, string? editor, string? project, DateTime? startTime = null);
    void UpdateComputeSession(int id, int processCount, string? topProcess, string? editor, string? project);
    void UpdateComputeAttribution(int id, string attribution, string? operatorName,
        string? peerDeviceName, string? peerIp, int? remoteSessionId);
    void TouchComputeSession(int id);
    void EndComputeSession(int id);
    void EndAllActiveComputeSessions();
    List<ComputeSession> GetRecentComputeSessions(int limit = 50);
    HistoryPage<ComputeSession> GetComputeHistoryPage(string range, string search, int pageIndex, int pageSize);
    ComputeSummary GetComputeSummary(int days);
}
