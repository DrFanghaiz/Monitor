using System.Text.Json.Serialization;
using System.Globalization;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Models;

namespace Monitor.App.Api;

/// <summary>
/// 匿名状态视图。默认提供占用结论、任务数和采样时间；其余可选字段由管理员开启。
/// </summary>
public class PublicStatusView
{
    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = "";
    [JsonPropertyName("computer_status")] public string ComputerStatus { get; set; } = "idle";
    [JsonPropertyName("connection_state")] public string Connection =>
        ConnectionState.Evaluate(Remote.Status, Remote.IsRemote, Compute.Status, Compute.IsBusy, ComputerStatus == "in_use");
    [JsonPropertyName("remote_control")] public PublicRemoteView Remote { get; set; } = new();
    [JsonPropertyName("compute")] public PublicComputeView Compute { get; set; } = new();
    /// <summary>是否已配置「登记码」（配置后网页登记操作人必须填写登记码）。</summary>
    [JsonPropertyName("registration_key_required")] public bool RegistrationKeyRequired { get; set; }
    [JsonPropertyName("coordination_url")] public string? CoordinationUrl { get; set; }
    [JsonPropertyName("show_remote_history")] public bool ShowRemoteHistory { get; set; }
    [JsonPropertyName("show_operator_names")] public bool ShowOperatorNames { get; set; }

    public static PublicStatusView From(AppStatus s, AppSettings? settings = null)
    {
        var computeMonitoringEnabled = settings?.ComputeMonitorEnabled != false;
        var computeAvailable = computeMonitoringEnabled && s.Compute.Status is ("idle" or "busy");
        var names = settings?.PublishOperatorNames == true;
        var history = settings?.PublishRemoteHistory == true;
        var computeDetails = settings?.PublishComputeDetails == true;
        var systemUsage = settings?.PublishSystemUsage == true && computeAvailable;
        var remoteName = s.RemoteControl.IsRemote ? ConfirmedName(s.RemoteControl.OperatorName) : null;
        return new()
            {
            Timestamp = s.Timestamp,
            ComputerStatus = s.ComputerStatus,
            RegistrationKeyRequired = false,
            CoordinationUrl = AppSettings.NormalizeCoordinationUrl(settings?.PublicCoordinationUrl),
            ShowRemoteHistory = history,
            ShowOperatorNames = names,
            Remote = new PublicRemoteView
            {
                IsRemote = s.RemoteControl.IsRemote,
                Status = s.RemoteControl.Status,
                StartTime = history ? s.RemoteControl.StartTime : null,
                ElapsedSeconds = history ? s.RemoteControl.ElapsedSeconds : 0,
                ElapsedFormatted = history ? s.RemoteControl.ElapsedFormatted : "00:00:00",
                Conflict = s.RemoteControl.Conflict,
                IdentityPending = s.RemoteControl.IsRemote && !s.RemoteControl.Conflict
                    && remoteName == null && s.RemoteControl.IdentityPending,
                ActiveToolCount = s.RemoteControl.ActiveToolCount,
                OperatorName = names ? remoteName : null,
                OperatorRegistered = remoteName != null
            },
            Compute = new PublicComputeView
            {
                Status = computeMonitoringEnabled ? s.Compute.Status : "disabled",
                IsBusy = computeAvailable && s.Compute.IsBusy,
                Gpus = settings?.PublishGpuMemory == true && computeAvailable
                    ? s.Compute.Gpus.Select(gpu => new PublicGpuView(gpu.Name, gpu.MemoryFreeMb, gpu.MemoryTotalMb)).ToArray() : null,
                ShowSystemUsage = systemUsage,
                ShowDetails = computeDetails,
                CpuUsagePercent = systemUsage ? s.Compute.CpuUsagePercent : 0,
                MemoryUsagePercent = systemUsage ? s.Compute.MemoryUsagePercent : 0,
                ProcessCount = computeAvailable ? s.Compute.ProcessCount : 0,
                Attribution = names && computeAvailable ? s.Compute.Attribution : "none",
                OperatorName = names && computeAvailable && s.Compute.IsBusy && s.Compute.Processes.Count > 0 && s.Compute.Attribution == "remote"
                    ? ConfirmedName(s.Compute.AttributedOperator) : null,
                Processes = computeDetails && computeAvailable && s.Compute.IsBusy
                    ? s.Compute.Processes.Select(process => PublicComputeProcessView.From(process, names)).ToList()
                    : new()
            }
        };
    }

    internal static string? ConfirmedName(string? value) => string.IsNullOrWhiteSpace(value)
        || System.Net.IPAddress.TryParse(value.Trim(), out _) ? null : value.Trim();
}

public class PublicRemoteView
{
    [JsonPropertyName("is_remote")] public bool IsRemote { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "unknown";
    [JsonPropertyName("start_time")] public string? StartTime { get; set; }
    [JsonPropertyName("elapsed_seconds")] public int ElapsedSeconds { get; set; }
    [JsonPropertyName("elapsed_formatted")] public string ElapsedFormatted { get; set; } = "00:00:00";
    [JsonPropertyName("conflict")] public bool Conflict { get; set; }
    [JsonPropertyName("identity_pending")] public bool IdentityPending { get; set; }
    [JsonPropertyName("active_tool_count")] public int ActiveToolCount { get; set; }
    /// <summary>当前远程会话已登记的操作人姓名；公开状态页可见。</summary>
    [JsonPropertyName("operator_name")] public string? OperatorName { get; set; }
    /// <summary>是否登记过操作人。</summary>
    [JsonPropertyName("operator_registered")] public bool OperatorRegistered { get; set; }
}

public class PublicComputeView
{
    [JsonPropertyName("status")] public string Status { get; set; } = "unknown";
    [JsonPropertyName("is_busy")] public bool IsBusy { get; set; }
    [JsonPropertyName("show_system_usage")] public bool ShowSystemUsage { get; set; }
    [JsonPropertyName("show_details")] public bool ShowDetails { get; set; }
    [JsonPropertyName("cpu_usage_percent")] public double CpuUsagePercent { get; set; }
    [JsonPropertyName("memory_usage_percent")] public double MemoryUsagePercent { get; set; }
    [JsonPropertyName("process_count")] public int ProcessCount { get; set; }
    /// <summary>remote / local / unknown / none；归属适用于计算会话，而非单个进程。</summary>
    [JsonPropertyName("attribution")] public string Attribution { get; set; } = "none";
    [JsonPropertyName("operator_name")] public string? OperatorName { get; set; }
    [JsonPropertyName("gpus"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PublicGpuView>? Gpus { get; set; }
    [JsonPropertyName("processes")] public List<PublicComputeProcessView> Processes { get; set; } = new();
}

public sealed record PublicGpuView(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("free_mb")] double? FreeMb,
    [property: JsonPropertyName("total_mb")] float? TotalMb);

public class PublicComputeProcessView
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("script_name")] public string? ScriptName { get; set; }
    [JsonPropertyName("module_name")] public string? ModuleName { get; set; }
    [JsonPropertyName("entry_unconfirmed")] public bool EntryUnconfirmed { get; set; }
    [JsonPropertyName("editor")] public string? Editor { get; set; }
    [JsonPropertyName("editor_icon")] public string? EditorIcon { get; set; }
    [JsonPropertyName("conda_environment")] public string? CondaEnvironment { get; set; }
    [JsonPropertyName("owner_name")] public string? OwnerName { get; set; }
    [JsonPropertyName("owner_status")] public string OwnerStatus { get; set; } = "unknown";
    [JsonPropertyName("start_time")] public string? StartTime { get; set; }
    [JsonPropertyName("elapsed_seconds")] public int? ElapsedSeconds { get; set; }
    public static PublicComputeProcessView From(JobProcessInfo p, bool publishNames = false)
    {
        var knownStart = DateTime.TryParseExact(p.StartTime, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var start) && start <= DateTime.Now;
        var owner = publishNames && p.OwnerStatus == "confirmed" ? PublicStatusView.ConfirmedName(p.OwnerName) : null;
        return new PublicComputeProcessView
        {
            Name = string.IsNullOrWhiteSpace(p.Name) ? "未识别进程" : p.Name.Trim(),
            ScriptName = p.ScriptName,
            ModuleName = p.ModuleName,
            EntryUnconfirmed = p.EntryUnconfirmed,
            Editor = string.IsNullOrWhiteSpace(p.Editor) ? null : p.Editor.Trim(),
            EditorIcon = Ui.EditorIcons.GetPath(p.Editor),
            CondaEnvironment = p.CondaEnvironment,
            OwnerName = owner,
            OwnerStatus = owner != null ? "confirmed" : "unknown",
            StartTime = knownStart ? p.StartTime : null,
            ElapsedSeconds = knownStart ? Math.Max(0, p.ElapsedSeconds) : null
        };
    }
}

/// <summary>
/// 公网可见的「最近远程记录」行：包含操作人姓名、起止时间与时长，不含对端设备与工具名。
/// </summary>
public class PublicSessionView
{
    [JsonPropertyName("start_time")] public string StartTime { get; set; } = "";
    [JsonPropertyName("end_time")] public string? EndTime { get; set; }
    [JsonPropertyName("duration_seconds")] public int DurationSeconds { get; set; }
    [JsonPropertyName("is_active")] public bool IsActive { get; set; }
    [JsonPropertyName("operator_name")] public string? OperatorName { get; set; }

    public static PublicSessionView From(RemoteSession s, bool publishNames)
    {
        bool active = s.IsActive || string.IsNullOrEmpty(s.EndTime);
        return new PublicSessionView
        {
            StartTime = s.StartTime,
            OperatorName = publishNames ? PublicStatusView.ConfirmedName(s.OperatorName) : null,
            EndTime = s.EndTime,
            IsActive = active,
            DurationSeconds = active
                ? (DateTime.TryParse(s.StartTime, out var start)
                    ? Math.Max(0, (int)(DateTime.Now - start).TotalSeconds)
                    : 0)
                : s.DurationSeconds
        };
    }
}
