namespace Monitor.App.Infrastructure.Config
{
    public static class AppPaths
    {
        public static string DataDirectory => AppContext.BaseDirectory;
    }

    public class AppSettings
    {
        public bool PublishComputeDetails { get; set; }
        public bool PublishOperatorNames { get; set; }
        public string BackupPath { get; set; } = "backups";
        public bool AutoBackup { get; set; } = true;
        public int BackupRetentionDays { get; set; } = 30;
        public string UuLocalDeviceName { get; set; } = "";
        public bool RemoteMonitorEnabled { get; set; } = true;
        public int RemoteMonitorInterval { get; set; } = 3;
        public List<MemberDeviceBinding> MemberDevices { get; set; } = new();
        public string[] MemberRoster { get; set; } = [];
        public string? FindRosterMember(string? name) => MemberRoster.FirstOrDefault(
            member => string.Equals(member, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        public bool ComputeMonitorEnabled { get; set; } = true;
        public int ComputeMonitorInterval { get; set; } = 2;
        public List<string> ComputeJobProcesses { get; set; } = new();
        public void Save() { }
    }
}
namespace Monitor.App.Infrastructure.System
{
    public class HardwareSensors : IDisposable
    {
        public float? FrequencyMhz, TemperatureC, PowerW, MemoryAvailableMb, MemoryUsedMb;
        public string? CpuName, GpuName;
        public int CoreCount;
        public float? GpuLoadPercent, GpuTemperatureC, GpuPowerW, GpuMemoryUsedMb, GpuMemoryTotalMb;
        public IReadOnlyList<Monitor.App.Models.GpuReading> Gpus { get; set; } = [];
        public void Update() { }
        public void Dispose() { }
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
    internal sealed record UuDeviceProfile(string? Name, string? Platform, DateTimeOffset ObservedAt);
    internal sealed class UuDeviceCatalog
    {
        public Task<UuDeviceProfile?> LookupAsync(string id, CancellationToken ct) => Task.FromResult<UuDeviceProfile?>(null);
    }
    internal static class UuPeerNameCache
    {
        public static UuDeviceProfile? Get(string id) => null;
        public static UuDeviceProfile Observe(string id, string? name, DateTimeOffset at, UuDeviceProfile? cli) => new(name, null, at);
    }
    public class ProcessDetector
    {
        public ProcessDetector(Func<int[], bool> uu, Func<IReadOnlySet<int>, bool> todesk) { }
        public ProcessDetector(Func<int[], bool?> uu, Func<IReadOnlySet<int>, bool?> todesk) { }
        internal ProcessDetector(Func<int[], UuUdpProbeResult> uu, Func<IReadOnlySet<int>, bool?> todesk) { }
        public static DetectionResult Result = new();
        public DetectionResult Detect() => Result;
    }
    internal sealed class UuNetworkActivity : IDisposable
    {
        public bool Observe(int[] pids) => false;
        public bool? ObserveStatus(int[] pids) => false;
        public UuUdpProbeResult ObserveSnapshot(int[] pids, UuFlow? preferred = null) => new(false, null);
        public void Stop() { }
        public void Dispose() { }
    }
    internal static class TodeskInboundProbe
    {
        public static bool HasSessionWorker(IReadOnlySet<int> pids) => false;
        public static bool? ProbeSessionWorker(IReadOnlySet<int> pids) => false;
    }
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
    { public bool IsConfirmed { get; init; }
        internal long? ObservationTicks { get; init; } }
    public class PeerIdentityResolver
    {
        internal UuConnectionObservation? CurrentUuConnection => null;
        internal bool IsUuFileEvidenceAbsent => false;
        internal const string ProvisionalUuSource = "file-trace-provisional";
        internal bool HasUuConflict => false;
        internal bool HasSunloginConflict => false;
        public static List<PeerCandidate> Initial = new(), Late = new();
        public static int LateCalls;
        internal PeerIdentityResolver(UuFileOpenTracker uu, SunloginPopupWatcher sunlogin) { }
        public List<PeerCandidate> ResolveAll(IEnumerable<string> tools, long? sampleTicks = null, bool bypassUuCache = false) => Initial;
        public List<PeerCandidate> ResolveUuUiOnly(long? sampleTicks = null, long? cutoffTicks = null, bool bypassCache = false)
        {
            if (cutoffTicks.HasValue) return [];
            LateCalls++;
            return Late;
        }
        public List<PeerCandidate> ResolveSunloginOnly(long? sampleTicks = null) => ResolveUuUiOnly(sampleTicks);
    }
    public record PeerNetworkInfo(string? DeviceName, string? Ip);
    public static class PeerNetworkResolver { public static PeerNetworkInfo Resolve(IEnumerable<string> tools) => new(null, null); }
}
namespace Serilog
{
    public static class Log
    {
        public static void Information(string message, params object?[] args) { }
        public static void Debug(string message, params object?[] args) { }
        public static void Error(string message, params object?[] args) { }
        public static void Error(Exception e, string message, params object?[] args) { }
        public static void Warning(string message, params object?[] args) { }
        public static void Warning(Exception e, string message, params object?[] args) { }
    }
}
