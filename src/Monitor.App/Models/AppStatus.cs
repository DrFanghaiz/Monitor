namespace Monitor.App.Models;

public static class ConnectionState
{
    public static string Evaluate(string remote, bool isRemote, string? compute, bool isBusy, bool localUse = false)
    {
        if (remote == "occupied" && isRemote)
            return compute == "busy" && isBusy ? "remote_and_compute" : "remote";
        if (remote != "idle" || isRemote || compute is not ("idle" or "busy"))
            return "unknown";
        if (compute == "busy" || isBusy) return "compute";
        return localUse ? "local" : "ready";
    }

    public static bool SampleExpired(long? sampledAt, long now, int intervalSeconds) =>
        sampledAt is not long tick || now - tick > Math.Max(15_000L, 3_000L * Math.Max(1, intervalSeconds));
}

public class AppStatus
{
    public string Timestamp { get; set; } = "";
    /// <summary>
    /// idle, in_use, remote_controlled, computing, unknown, error
    /// 失败即安全：检测状态未知/未就绪时按 remote_controlled 保守处理。
    /// </summary>
    public string ComputerStatus { get; set; } = "idle";

    public LocalUseInfo LocalUse { get; set; } = new();
    public RemoteControlInfo RemoteControl { get; set; } = new();
    public ComputeInfo Compute { get; set; } = new();
    public List<UseHistoryItem> TodayRecords { get; set; } = new();
}

public class LocalUseInfo
{
    public string? CurrentUser { get; set; }
    public string? StartTime { get; set; }
    public int ElapsedSeconds { get; set; }
    public string ElapsedFormatted { get; set; } = "00:00:00";
}

public class RemoteControlInfo
{
    public bool IsRemote { get; set; }
    public string? RemoteType { get; set; }
    public string? StartTime { get; set; }
    public int ElapsedSeconds { get; set; }
    public string ElapsedFormatted { get; set; } = "00:00:00";

    // Phase 2
    public string Status { get; set; } = "unknown"; // idle, occupied, unknown, initializing, disabled, error
    public string Source { get; set; } = "";
    public string Confidence { get; set; } = "";
    public string? OperatorName { get; set; }
    // Phase 4: 身份自动识别
    public string? PeerDeviceId { get; set; }
    public string? PeerDeviceName { get; set; }
    internal string? PeerPlatform { get; set; }
    internal string? UuAccountSuffix { get; set; }
    /// <summary>控制端来源 IP（尽力采集）。</summary>
    public string? PeerIp { get; set; }
    /// <summary>auto=设备绑定自动识别 / manual=手动或网页登记 / 空=未登记。</summary>
    public string? OperatorSource { get; set; }
    /// <summary>身份识别置信度 0–1（≥0.8 自动确定，0.4–0.8 待确认，0 未识别）。</summary>
    public double PeerConfidence { get; set; }
    /// <summary>身份来源：ui/fingerprint/cli/local/空。</summary>
    public string? PeerSource { get; set; }
    public string? LastSeenAt { get; set; }
    internal long? SampledAtTick { get; set; }
    internal DateTimeOffset? LastSuccessfulSampleAt { get; set; }
    internal bool HasConfirmedDevice { get; set; }
    internal int? ActiveSessionId { get; set; }
    public string? ErrorMessage { get; set; }
    // Phase 3
    public List<string> MatchedSignals { get; set; } = new();
    public string? SunloginAgentStatus { get; set; }
    public string? Message { get; set; }
    /// <summary>
    /// 远控工具显示名：会话中为正在被远程控制的工具，空闲时为仅后台运行的工具。
    /// 与 <see cref="ActiveToolCount"/> 口径一致：占用态下 Count == ActiveToolCount。
    /// </summary>
    public List<string> RunningTools { get; set; } = new();

    // Phase 5: 并发冲突
    /// <summary>当前同时处于"会话"状态的远控工具数量（= 占用态下 RunningTools.Count，空闲为 0）。</summary>
    public int ActiveToolCount { get; set; }
    /// <summary>是否检测到多个远控工具或同一工具的多个控制端。</summary>
    public bool Conflict { get; set; }
    public bool IdentityPending { get; set; }
}

/// <summary>计算任务监控状态（重任务进程 + 整机 CPU/内存）。</summary>
public class ComputeInfo
{
    /// <summary>idle, busy, unknown, disabled, error</summary>
    public string Status { get; set; } = "unknown";
    public bool IsBusy { get; set; }
    public double CpuUsagePercent { get; set; }
    /// <summary>处理器当前有效频率（MHz，来自传感器，含睿频/降频）；0 表示读不到。
    /// 非管理员运行（驱动加载不了）时也会是 0。</summary>
    public double CpuFrequencyMhz { get; set; }
    /// <summary>处理器基准频率（MHz，注册表 ~MHz），用于界面上的对照提示。</summary>
    public int CpuBaseMhz { get; set; }
    /// <summary>CPU 温度（摄氏度）；null 表示传感器不可用。</summary>
    public double? CpuTemperatureC { get; set; }
    /// <summary>CPU 封装功耗（瓦）；null 表示传感器不可用。</summary>
    public double? CpuPowerW { get; set; }

    /// <summary>主显卡名称（优先独立显卡）。</summary>
    public string? CpuName { get; set; }
    public int CpuCoreCount { get; set; }
    /// <summary>可用物理内存（MB）。</summary>
    public double? MemAvailableMb { get; set; }

    public string? GpuName { get; set; }
    /// <summary>显卡核心占用率（%）。</summary>
    public double? GpuLoadPercent { get; set; }
    public double? GpuTemperatureC { get; set; }
    public double? GpuPowerW { get; set; }
    public double? GpuMemoryUsedMb { get; set; }
    public double? GpuMemoryTotalMb { get; set; }
    public double MemoryUsagePercent { get; set; }
    public double TotalMemoryUsedMb { get; set; }
    public double TotalMemoryMb { get; set; }
    public int ProcessCount { get; set; }
    public IReadOnlyList<GpuReading> Gpus { get; set; } = [];
    public IReadOnlyList<DriveReading> Drives { get; set; } = [];
    public List<JobProcessInfo> Processes { get; set; } = new();
    /// <summary>计算任务归属：none（无任务）/ remote / local / unknown。</summary>
    public string Attribution { get; set; } = "none";
    /// <summary>归属到的人或来源，例如远程操作人或设备名。</summary>
    public string? AttributedOperator { get; set; }
    /// <summary>归属判定说明。</summary>
    public string? AttributionNote { get; set; }
    /// <summary>本机登录用户名（用于把“本机跑的”显示成具体的人）。</summary>
    public string? LocalUserName { get; set; }
    public string? Message { get; set; }
    public string? CheckedAt { get; set; }
    internal long? SampledAtTick { get; set; }
    internal DateTimeOffset? LastSuccessfulSampleAt { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>单个重任务进程。</summary>
public class JobProcessInfo
{
    public int Pid { get; set; }
    public string Name { get; set; } = "";
    /// <summary>已确认的 Python 入口文件名。</summary>
    public string? ScriptName { get; set; }
    public string? ModuleName { get; set; }
    public bool EntryUnconfirmed { get; set; }
    /// <summary>Python 解释器所在的 Conda 环境目录短名。</summary>
    public string? CondaEnvironment { get; set; }
    /// <summary>用于区分 PID 复用；读取失败时不猜测身份。</summary>
    public long? StartTimeUtcTicks { get; set; }
    /// <summary>unknown / candidate / confirmed；候选仅表示时间关联。</summary>
    public string OwnerStatus { get; set; } = "unknown";
    public string? OwnerName { get; set; }
    public double CpuPercent { get; set; }
    public double WorkingSetMb { get; set; }
    public string? StartTime { get; set; }
    public int ElapsedSeconds { get; set; }
    public string ElapsedFormatted { get; set; } = "00:00:00";
    /// <summary>调用该任务的编辑器/IDE 显示名（PyCharm、VS Code 等）。</summary>
    public string? Editor { get; set; }
    /// <summary>编辑器当前打开的项目名。</summary>
    public string? Project { get; set; }
}

public class TimerState
{
    public bool IsRunning { get; set; }
    public string? CurrentUser { get; set; }
    public string? StartTime { get; set; }
    public int ElapsedSeconds { get; set; }
    public string ElapsedFormatted { get; set; } = "00:00:00";
}

public class SidebarStatus
{
    public bool IsTiming { get; set; }
    public string? CurrentUser { get; set; }
    public bool IsRemote { get; set; }
    public string? RemoteType { get; set; }
    public string? PeerDeviceName { get; set; }
    public string? OperatorName { get; set; }
    public string? OperatorSource { get; set; }
    public string Status { get; set; } = "unknown";
    public string? ErrorMessage { get; set; }

    // 计算任务
    public bool ComputeBusy { get; set; }
    public string ComputeStatus { get; set; } = "unknown";
    public string? ComputeSummary { get; set; }

    // 并发冲突
    public bool Conflict { get; set; }
}
