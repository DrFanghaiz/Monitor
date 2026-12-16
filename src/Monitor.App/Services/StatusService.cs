using Monitor.App.Models;

namespace Monitor.App.Services;

public class StatusService
{
    private readonly RemoteMonitorService _remoteMonitor;
    private readonly ComputeMonitorService _computeMonitor;
    private readonly Infrastructure.Config.AppSettings _settings;
    private int _remoteExpired;
    private int _computeExpired;

    public StatusService(RemoteMonitorService remoteMonitor,
        ComputeMonitorService computeMonitor, Infrastructure.Config.AppSettings settings)
    {
        _remoteMonitor = remoteMonitor;
        _computeMonitor = computeMonitor;
        _settings = settings;
    }

    public AppStatus GetFullStatus() => ReadStatus(includeProcesses: true);

    internal AppStatus GetSummaryStatus() => ReadStatus(includeProcesses: false);

    internal AppStatus GetPublicSnapshot() =>
        ReadStatus(_settings.PublishComputeDetails || _settings.PublishOperatorNames);

    private AppStatus ReadStatus(bool includeProcesses)
    {
        var (remoteStatus, compute) = ReadSnapshots(includeProcesses);

        var computerStatus = remoteStatus.Status == "error" || compute.Status == "error"
            ? "error"
            : ConnectionState.Evaluate(remoteStatus.Status, remoteStatus.IsRemote, compute.Status, compute.IsBusy) switch
            {
                "remote_and_compute" or "remote" => "remote_controlled",
                "compute" => "computing",
                "ready" => "idle",
                _ => "unknown"
            };

        return new AppStatus
        {
            Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ComputerStatus = computerStatus,
            LocalUse = new LocalUseInfo(),
            RemoteControl = new RemoteControlInfo
            {
                IsRemote = remoteStatus.IsRemote,
                RemoteType = remoteStatus.RemoteType,
                StartTime = remoteStatus.StartTime,
                ElapsedSeconds = remoteStatus.ElapsedSeconds,
                ElapsedFormatted = remoteStatus.ElapsedFormatted,
                Status = remoteStatus.Status,
                Source = remoteStatus.Source,
                Confidence = remoteStatus.Confidence,
                OperatorName = remoteStatus.OperatorName,
                PeerDeviceId = remoteStatus.PeerDeviceId,
                PeerDeviceName = remoteStatus.PeerDeviceName,
                PeerPlatform = remoteStatus.PeerPlatform,
                UuAccountSuffix = remoteStatus.UuAccountSuffix,
                PeerIp = remoteStatus.PeerIp,
                OperatorSource = remoteStatus.OperatorSource,
                PeerConfidence = remoteStatus.PeerConfidence,
                PeerSource = remoteStatus.PeerSource,
                LastSeenAt = remoteStatus.LastSeenAt,
                SampledAtTick = remoteStatus.SampledAtTick,
                LastSuccessfulSampleAt = remoteStatus.LastSuccessfulSampleAt,
                HasConfirmedDevice = remoteStatus.HasConfirmedDevice,
                ActiveSessionId = remoteStatus.ActiveSessionId,
                ErrorMessage = remoteStatus.ErrorMessage,
                MatchedSignals = remoteStatus.MatchedSignals,
                SunloginAgentStatus = remoteStatus.SunloginAgentStatus,
                Message = remoteStatus.Message,
                RunningTools = remoteStatus.RunningTools,
                ActiveToolCount = remoteStatus.ActiveToolCount,
                Conflict = remoteStatus.Conflict,
                IdentityPending = remoteStatus.IdentityPending
            },
            Compute = compute,
            TodayRecords = new()
        };
    }

    private (RemoteControlStatus Remote, ComputeInfo Compute) ReadSnapshots(bool includeProcesses)
    {
        var remote = _remoteMonitor.GetStatus(includeProvisional: true);
        var compute = includeProcesses ? _computeMonitor.GetStatus() : _computeMonitor.GetSummary();
        var now = Environment.TickCount64;
        bool remoteExpired = remote.Status is "idle" or "occupied"
            && ConnectionState.SampleExpired(remote.SampledAtTick, now, _settings.RemoteMonitorInterval);
        if (Interlocked.Exchange(ref _remoteExpired, remoteExpired ? 1 : 0) == 0 && remoteExpired)
            Serilog.Log.Warning("Remote monitoring sample expired");
        if (remoteExpired)
        {
            remote.Status = "stale";
            remote.IsRemote = false;
            remote.Conflict = false;
            remote.IdentityPending = false;
            remote.Message = "远控监测数据已过期";
        }

        bool computeExpired = compute.Status is "idle" or "busy"
            && ConnectionState.SampleExpired(compute.SampledAtTick, now, _settings.ComputeMonitorInterval);
        if (Interlocked.Exchange(ref _computeExpired, computeExpired ? 1 : 0) == 0 && computeExpired)
            Serilog.Log.Warning("Compute monitoring sample expired");
        if (computeExpired)
        {
            compute.Status = "stale";
            compute.IsBusy = false;
        }

        return (remote, compute);
    }

    public SidebarStatus GetSidebarStatus()
    {
        var (remoteStatus, compute) = ReadSnapshots(includeProcesses: false);
        return new SidebarStatus
        {
            IsTiming = false,
            CurrentUser = null,
            IsRemote = remoteStatus.IsRemote,
            RemoteType = remoteStatus.RemoteType,
            PeerDeviceName = remoteStatus.PeerDeviceName,
            OperatorName = remoteStatus.OperatorName,
            OperatorSource = remoteStatus.OperatorSource,
            Status = remoteStatus.Status,
            ErrorMessage = remoteStatus.ErrorMessage,
            ComputeBusy = compute.IsBusy,
            ComputeStatus = compute.Status,
            ComputeSummary = compute.IsBusy
                ? (compute.ProcessCount > 0 ? $"{compute.ProcessCount} 个计算进程" : "计算运行中")
                : null,
            Conflict = remoteStatus.Conflict
        };
    }
}
