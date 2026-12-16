using Monitor.App.Models;
using Monitor.App.Repositories;

// No remote applications, production configuration, database, or cache files are used.
namespace Monitor.App.Infrastructure.Config
{
    public static class AppPaths
    {
        public static string DataDirectory { get; } = Directory.CreateTempSubdirectory("sentinel-uu-").FullName;
        public static void EnsureDataDirectory() => Directory.CreateDirectory(DataDirectory);
        public static void Cleanup()
        {
            File.Delete(Path.Combine(DataDirectory, "uu_peers.json"));
            File.Delete(Path.Combine(DataDirectory, "uu_device_profiles.json"));
            Directory.Delete(DataDirectory);
        }
    }
    public class AppSettings
    {
        public string? UuLocalDeviceName { get; set; }
        public bool RemoteMonitorEnabled { get; set; } = true;
        public int RemoteMonitorInterval { get; set; } = 3;
        public List<MemberDeviceBinding> MemberDevices { get; set; } = new();
        public string[] MemberRoster { get; set; } = [];
        public string? FindRosterMember(string? name) => MemberRoster.FirstOrDefault(
            member => string.Equals(member, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        public int Saves { get; private set; }
        public void Save() => Saves++;
    }
}

namespace Monitor.App.Infrastructure.System
{
    internal sealed record UuDeviceProfile(string? Name, string? Platform, DateTimeOffset ObservedAt);
    internal sealed class UuDeviceCatalog
    {
        internal static Func<string, Task<UuDeviceProfile?>> Lookup = _ => Task.FromResult<UuDeviceProfile?>(null);
        internal Task<UuDeviceProfile?> LookupAsync(string id, CancellationToken ct) => Lookup(id);
    }
    public class DetectionResult
    {
        public bool IsDetected { get; set; } = true;
        public string? RemoteType { get; set; } = "UU远程";
        public List<string> ActiveToolIds { get; set; } = new() { "uuremote" };
        public List<string> ActiveToolNames { get; set; } = new() { "UU远程" };
        public List<string> RunningToolNames { get; set; } = new();
        public List<string> MatchedSignals { get; set; } = new();
        public bool SunloginRunning { get; set; }
        public string? SunloginAgentStatus { get; set; }
        public string? ErrorMessage { get; set; }
        public string? Message { get; set; }
        public string CheckedAt { get; set; } = "test";
        public string Source { get; set; } = "test";
        public string Confidence { get; set; } = "high";
        public bool ProbeUnavailable { get; set; }
        internal UuUdpSnapshot? UuUdpSnapshot { get; set; }
    }
    public class ProcessDetector
    {
        public ProcessDetector(Func<int[], bool> uu, Func<IReadOnlySet<int>, bool> todesk) { }
        public ProcessDetector(Func<int[], bool?> uu, Func<IReadOnlySet<int>, bool?> todesk) { }
        internal ProcessDetector(Func<int[], UuUdpProbeResult> uu, Func<IReadOnlySet<int>, bool?> todesk) { }
        public static DetectionResult Result = new();
        public static (int Width, int Height)? FindUuSessionWindow() => null;
        public DetectionResult Detect() => Result;
    }
#if !REMOTE_IDENTITY_FIX
    internal sealed class UuNetworkActivity : IDisposable
    {
        public bool Observe(int[] pids) => false;
        public bool? ObserveStatus(int[] pids) => false;
        public UuUdpProbeResult ObserveSnapshot(int[] pids, UuFlow? preferred = null) => new(false, null);
        public void Stop() { }
        public void Dispose() { }
    }
#endif
    internal static class TodeskInboundProbe
    {
        public static bool HasSessionWorker(IReadOnlySet<int> pids) => false;
        public static bool? ProbeSessionWorker(IReadOnlySet<int> pids) => false;
    }
#if !REMOTE_IDENTITY_FIX
    internal sealed class UuFileOpenTracker : IDisposable
    {
        public event Action? CandidateArrived { add { } remove { } }
        public long? NextCheckTicks(long ticks) => null;
        public bool IsPending(long ticks) => false;
        public bool HasWindowConflict(long ticks) => false;
        public long PreviousCutoffTicks => long.MinValue;
        public string? FindFreshCompletedOpen(long fromExclusiveTicks, long toInclusiveTicks) => null;
        public static string? MaskDeviceId(string? id) => null;
        public void ObservePids(int[] pids) { }
        public void BeginSession(long ticks, bool handoff = false) { }
        public long? FindHandoff(long ticks, string currentId) => null;
        public (long From, long To, long GuardTo) CloseRange(long cutoff) => (0, cutoff, cutoff);
        public string? ReadClosedDevice(long from, long to, long guardTo) => null;
        public bool HasUiRejection => false;
        public void EndSession(long ticks) { }
        public void Stop() { }
        public void Dispose() { }
    }
    internal sealed class SunloginPopupWatcher : IDisposable
    {
        public void SetActive(bool running) { }
        public long CloseWatermark => 0;
        public string? ReadClosedDevice(long from, long to) => null;
        public void BeginSession(long ticks) { }
        public void EndSession(long ticks) { }
        public void TryCaptureNotificationAreaFallback() { }
        public void CommitHandoff(string name, long ticks) { }
        public void Stop() { }
        public void Dispose() { }
    }
    public sealed record PeerCandidate(string Tool, string DeviceId, string? DeviceName, double Confidence = 0, string? Source = null)
    {
        public bool IsConfirmed { get; init; }
        internal long? ObservationTicks { get; init; }
    }
    public class PeerIdentityResolver
    {
        internal UuConnectionObservation? CurrentUuConnection => null;
        internal bool IsUuFileEvidenceAbsent => false;
        internal const string ProvisionalUuSource = "file-trace-provisional";
        internal bool HasUuConflict => false;
        internal bool HasSunloginConflict => false;
        public static List<PeerCandidate> Initial = new(), Current = new();
        public static int RefreshCalls;
        internal PeerIdentityResolver(UuFileOpenTracker uu, SunloginPopupWatcher sunlogin) { }
        public List<PeerCandidate> ResolveAll(IEnumerable<string> tools, long? sampleTicks = null, bool bypassUuCache = false) => Initial;
        public List<PeerCandidate> ResolveUuUiOnly(long? sampleTicks = null, long? cutoffTicks = null, bool bypassCache = false)
        {
            if (cutoffTicks.HasValue) return [];
            RefreshCalls++;
            return Current;
        }
        public List<PeerCandidate> ResolveSunloginOnly(long? sampleTicks = null) => ResolveUuUiOnly(sampleTicks);
    }
#endif
    public record PeerNetworkInfo(string? DeviceName, string? Ip);
    public static class PeerNetworkResolver
    {
        public static PeerNetworkInfo Result = new(null, null);
        public static PeerNetworkInfo Resolve(IEnumerable<string> tools) => Result;
    }
}

public class MemoryRemoteRepo : IRemoteSessionRepository
{
    public List<RemoteSession> Rows { get; } = new();
    public int IdentityUpdates { get; private set; }
    public bool FailAddOnce, FailIdentityOnce;
    public int AddAttempts;
    public int AddRemoteSession(string remoteType, string source = "process", string? operatorName = null,
        string? peerDeviceId = null, string? peerDeviceName = null, string? operatorSource = null,
        (string Tool, string Id)? confirmedDevice = null, DateTimeOffset? startedAt = null)
    {
        AddAttempts++;
        if (FailAddOnce) { FailAddOnce = false; throw new InvalidOperationException("isolated insert failure"); }
        Rows.Add(new() { Id = Rows.Count + 1, IsActive = true, RemoteType = remoteType,
            StartTime = (startedAt?.LocalDateTime ?? DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss"),
            OperatorName = operatorName, PeerDeviceId = peerDeviceId, PeerDeviceName = peerDeviceName,
            OperatorSource = operatorSource, Source = source,
            ConfirmedDeviceTool = confirmedDevice?.Tool, ConfirmedDeviceId = confirmedDevice?.Id });
        return Rows.Count;
    }
    public void EndRemoteSession(int id, string endReason = "normal", DateTimeOffset? endedAt = null)
    { Rows[id - 1].IsActive = false; Rows[id - 1].EndReason = endReason; Rows[id - 1].EndTime = endedAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"); }
    public void TouchRemoteSession(int id) { }
    public void UpdateOperatorName(int id, string name) => Rows[id - 1].OperatorName = name;
    public bool UpdateOperator(int id, string name, string source, bool completedOnly = false)
    {
        var row = Rows.Find(row => row.Id == id);
        if (row == null || (completedOnly && (row.IsActive || string.IsNullOrEmpty(row.EndTime)))) return false;
        row.OperatorName = name;
        row.OperatorSource = source;
        return true;
    }
    public void UpdateRemoteType(int id, string type) => Rows[id - 1].RemoteType = type;
    public void UpdateSessionIdentity(int id, string type, string? peerId, string? peerName, string? name, string source, (string Tool, string Id)? confirmedDevice = null, bool completedOnly = false)
    {
        if (FailIdentityOnce) { FailIdentityOnce = false; throw new InvalidOperationException("isolated identity write failure"); }
        IdentityUpdates++;
        var row = Rows[id - 1];
        row.RemoteType = type; row.PeerDeviceId = peerId; row.PeerDeviceName = peerName;
        if (!completedOnly || row.OperatorSource != "manual") { row.OperatorName = name; row.OperatorSource = source; }
        row.ConfirmedDeviceTool = confirmedDevice?.Tool ?? row.ConfirmedDeviceTool;
        row.ConfirmedDeviceId = confirmedDevice?.Id ?? row.ConfirmedDeviceId;
    }
    public RemoteSession? GetActiveRemoteSession() => Rows.FirstOrDefault(r => r.IsActive);
    public List<RemoteSession> GetActiveRemoteSessions() => Rows.Where(r => r.IsActive).ToList();
    public void EndAllActiveRemoteSessions(string reason)
    { foreach (var row in Rows.Where(r => r.IsActive)) EndRemoteSession(row.Id, reason); }
    public List<RemoteSession> GetRecentRemoteSessions(int limit = 20, bool includeActive = true) =>
        Rows.Where(session => includeActive || !session.IsActive).Take(limit).ToList();
    public List<RemoteSession> GetStatisticsSessions(DateTime from, DateTime until) => Rows;
    public List<RemoteSession> GetRemoteSessions(string filterMode = "all", string search = "", int limit = 0) => Rows;
    public HistoryPage<RemoteSession> GetRemoteHistoryPage(string range, string search, int pageIndex, int pageSize)
        => throw new NotSupportedException();
    public void DeleteRemoteSession(int id) => throw new NotSupportedException();
    public int DeleteRemoteSessions(List<int> ids) => throw new NotSupportedException();
}

namespace Serilog
{
    public static class Log
    {
#if REMOTE_IDENTITY_FIX
        public static List<(string Message, object?[] Args)> Events { get; } = new();
        public static bool IsEnabled(Serilog.Events.LogEventLevel level) => true;
        public static void Information(string message, params object?[] args) => Events.Add((message, args));
        public static void Debug(string message, params object?[] args) => Events.Add((message, args));
#else
        public static void Information(string message, params object?[] args) { }
        public static void Debug(string message, params object?[] args) { }
#endif
        public static void Error(string message, params object?[] args) { }
        public static void Error(Exception e, string message, params object?[] args) { }
        public static void Warning(string message, params object?[] args) { }
        public static void Warning(Exception? e, string message, params object?[] args) { }
    }
}
#if REMOTE_IDENTITY_FIX
namespace Serilog.Events
{
    public enum LogEventLevel { Debug }
}
#endif
