using Monitor.App.Models;
using Monitor.App.Repositories;

public class MemoryComputeRepo : IComputeSessionRepository
{
    public List<ComputeSession> Rows = new();
    public bool FailAddOnce;
    public int AddComputeSession(int count, string? top, string? editor, string? project, DateTime? startTime = null)
    { if (FailAddOnce) { FailAddOnce=false; throw new InvalidOperationException("isolated insert failure"); } Rows.Add(new() { Id=Rows.Count+1, IsActive=true, ProcessCount=count, StartTime=(startTime??DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss"), TopProcess=top, Editor=editor, Project=project }); return Rows.Count; }
    public void UpdateComputeSession(int id, int count, string? top, string? editor, string? project) { }
    public bool FailAttributionOnce;
    public void UpdateComputeAttribution(int id, string attr, string? op, string? peer, string? ip, int? remote)
    { if (FailAttributionOnce) { FailAttributionOnce=false; throw new InvalidOperationException("isolated write failure"); } var row=Rows[id-1]; row.Attribution=attr; row.OperatorName=op; row.PeerDeviceName=peer; row.PeerIp=ip; row.RemoteSessionId=remote; }
    public int Touches;
    public void TouchComputeSession(int id) => Touches++;
    public void EndComputeSession(int id) => Rows[id-1].IsActive=false;
    public void EndAllActiveComputeSessions() { foreach(var row in Rows) row.IsActive=false; }
    public List<ComputeSession> GetRecentComputeSessions(int limit=50) => Rows;
    public HistoryPage<ComputeSession> GetComputeHistoryPage(string range, string search, int pageIndex, int pageSize)
        => throw new NotSupportedException();
    public ComputeSummary GetComputeSummary(int days) => new();
}
public class MemoryRemoteRepo : IRemoteSessionRepository
{
    public List<RemoteSession> Rows = new();
    public int AddRemoteSession(string remoteType, string source="process", string? operatorName=null, string? peerDeviceId=null, string? peerDeviceName=null, string? operatorSource=null, (string Tool, string Id)? confirmedDevice=null, DateTimeOffset? startedAt=null)
    { Rows.Add(new() { Id=Rows.Count+1, IsActive=true, RemoteType=remoteType, StartTime=(startedAt?.LocalDateTime ?? DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss"), OperatorName=operatorName, PeerDeviceId=peerDeviceId, PeerDeviceName=peerDeviceName }); return Rows.Count; }
    public void EndRemoteSession(int id, string endReason="normal", DateTimeOffset? endedAt = null) => Rows[id-1].IsActive=false;
    public void TouchRemoteSession(int id) { }
    public void UpdateOperatorName(int id, string op) => Rows[id-1].OperatorName=op;
    public bool UpdateOperator(int id, string op, string source, bool completedOnly = false)
    {
        var row = Rows.Find(row => row.Id == id);
        if (row == null || (completedOnly && (row.IsActive || string.IsNullOrEmpty(row.EndTime)))) return false;
        row.OperatorName = op;
        row.OperatorSource = source;
        return true;
    }
    public void UpdateRemoteType(int id, string tool) => Rows[id-1].RemoteType=tool;
    public void UpdateSessionIdentity(int id, string tool, string? peerId, string? peerName, string? op, string source, (string Tool, string Id)? confirmedDevice=null, bool completedOnly = false)
    { var row=Rows[id-1]; row.RemoteType=tool; row.PeerDeviceId=peerId; row.PeerDeviceName=peerName; row.OperatorName=op; }
    public RemoteSession? GetActiveRemoteSession() => Rows.FirstOrDefault(r=>r.IsActive);
    public List<RemoteSession> GetActiveRemoteSessions() => Rows.Where(r=>r.IsActive).ToList();
    public void EndAllActiveRemoteSessions(string reason) { foreach(var row in Rows) row.IsActive=false; }
    public List<RemoteSession> GetRecentRemoteSessions(int limit = 20, bool includeActive = true) =>
        Rows.Where(session => includeActive || !session.IsActive).Take(limit).ToList();
    public List<RemoteSession> GetStatisticsSessions(DateTime from, DateTime until) => Rows;
    public List<RemoteSession> GetRemoteSessions(string filterMode="all", string search="", int limit=0) => Rows;
    public HistoryPage<RemoteSession> GetRemoteHistoryPage(string range, string search, int pageIndex, int pageSize)
        => throw new NotSupportedException();
    public void DeleteRemoteSession(int id) { }
    public int DeleteRemoteSessions(List<int> ids) => 0;
}
