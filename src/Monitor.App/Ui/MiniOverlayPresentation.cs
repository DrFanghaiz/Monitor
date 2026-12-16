using Monitor.App.Infrastructure.Config;
using Monitor.App.Models;
using Monitor.App.Services;

namespace Monitor.App.Ui;

internal sealed record MiniOverlayPresentation(
    string Primary,
    string PrimaryColor,
    string SummaryPrimary,
    string SummaryDuration,
    string SummarySecondary,
    bool Computing,
    bool IsRemote,
    string RemoteTool,
    string RemoteOperator,
    string RemoteStatusTag,
    string RemotePreciseDuration,
    string RemoteDetailNote,
    string ComputeSummary,
    string ComputeDetailNote,
    string GuidanceStatus,
    string Guidance,
    MiniOverlayAlert Alerts,
    bool HasSample,
    string? CoordinationUrl)
{
    internal const string IdleColor = "#16A34A";
    internal const string RemoteColor = "#D92D20";
    internal const string ComputeColor = "#D97706";
    internal const string LocalColor = "#2563EB";
    internal const string UnknownColor = "#71717A";

    public static MiniOverlayPresentation From(AppStatus? status, string? coordinationUrl, bool identityPending = false)
    {
        var rc = status?.RemoteControl;
        var comp = status?.Compute;
        var remote = rc is { IsRemote: true, Status: "occupied" };
        var remoteReady = remote || rc?.Status == "idle";
        var computeReady = comp?.Status is "idle" or "busy";
        var computing = computeReady && comp!.IsBusy;
        var connection = ConnectionState.Evaluate(
            rc?.Status ?? "initializing", remote, comp?.Status, computing, status?.ComputerStatus == "in_use");

        var (primary, color) = connection switch
        {
            "remote_and_compute" or "remote" => (rc!.Conflict ? "控制冲突" : "远控占用", RemoteColor),
            "ready" => ("远控空闲", IdleColor),
            "compute" => ("远控空闲", ComputeColor),
            "local" => ("本机使用中", LocalColor),
            _ when remoteReady => ("远控空闲", UnknownColor),
            _ when rc?.Status == "error" => ("远控状态待确认", RemoteColor),
            _ => ("远控状态待确认", UnknownColor)
        };

        var alerts = (remote && rc!.Conflict ? MiniOverlayAlert.Conflict : MiniOverlayAlert.None)
            | (rc?.Status is "error" or "stale" or "unknown" ? MiniOverlayAlert.Remote : MiniOverlayAlert.None)
            | (comp?.Status is "error" or "stale" ? MiniOverlayAlert.Compute : MiniOverlayAlert.None);
        var hasSample = remoteReady || computeReady || alerts != MiniOverlayAlert.None;
        var link = AppSettings.NormalizeCoordinationUrl(coordinationUrl);
        var checkWithTeam = link != null ? "先协调" : "先在组内确认";

        var computeBadge = computing
            ? (comp!.ProcessCount > 0 ? $"{comp.ProcessCount} 项计算" : "计算运行中")
            : !computeReady && comp?.Status != "disabled" && hasSample ? "计算待确认" : "";

        // 远控识别状态与摘要文案（摘要把使用人/状态与时长拆分，避免长名称挤掉时长）
        string remoteTool = "";
        string remoteOperator = "";
        string remoteStatusTag = "";
        string remotePreciseDuration = "";
        string remoteDetailNote = "";
        string summaryPrimary;
        string summaryDuration = "";
        string summarySecondary = "";

        if (remote)
        {
            remoteTool = !string.IsNullOrWhiteSpace(rc!.RemoteType) ? rc.RemoteType! : "远程控制";
            remoteOperator = ResolveOperatorDisplay(rc, identityPending);
            remoteStatusTag = rc.Conflict ? "控制冲突" : "远控中";
            remotePreciseDuration = TimeFormat.FormatDuration(rc.ElapsedSeconds);

            if (rc.HasConfirmedDevice && !string.IsNullOrWhiteSpace(rc.PeerDeviceId) && !rc.Conflict)
            {
                var accountHint = string.IsNullOrWhiteSpace(rc.OperatorName) && rc.UuAccountSuffix != null
                    ? $"手机尾号 **{rc.UuAccountSuffix}" : null;
                remoteDetailNote = string.Join(" · ", new[] { accountHint, rc.PeerDeviceName, rc.PeerPlatform }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
            }
            else if (string.IsNullOrWhiteSpace(rc.OperatorName)
                && rc.PeerSource == "popup-ocr"
                && !string.IsNullOrWhiteSpace(rc.PeerDeviceName))
            {
                remoteDetailNote = "设备：" + rc.PeerDeviceName;
            }

            summaryDuration = ShortDuration(rc.ElapsedSeconds);
            var summarySubject = ResolveSummarySubject(rc, identityPending);
            summaryPrimary = rc.Conflict ? $"控制冲突 · {summarySubject}" : summarySubject;
            summarySecondary = computeBadge;
        }
        else if (remoteReady)
        {
            remoteStatusTag = connection == "local" ? "本机使用" : "空闲";
            remoteOperator = connection == "local" ? "本机使用中" : "当前无人远控";
            if (computing)
            {
                summaryPrimary = computeBadge;
                summarySecondary = "远控空闲";
            }
            else if (connection == "local")
            {
                summaryPrimary = "本机使用中";
                summarySecondary = "远控空闲";
            }
            else if (connection == "ready")
            {
                summaryPrimary = "远控空闲 · 可连接";
                summarySecondary = "";
            }
            else
            {
                // 远控空闲但计算采样过期/错误：不误导为“可连接”
                summaryPrimary = "远控空闲";
                summarySecondary = computeBadge;
            }
        }
        else if (rc?.Status == "disabled")
        {
            remoteStatusTag = "已关闭";
            remoteOperator = "远控监测已关闭";
            summaryPrimary = computing ? computeBadge : "远控已关闭";
            summarySecondary = computing ? "远控已关闭" : "";
        }
        else
        {
            remoteStatusTag = "待确认";
            remoteOperator = "远控状态待确认";
            remoteDetailNote = LastSample("远控", rc?.LastSuccessfulSampleAt);
            summaryPrimary = "远控状态待确认";
            summarySecondary = computeBadge;
        }

        // 计算详情分组
        string computeSummary;
        string computeDetailNote = "";
        if (computing)
        {
            var taskPart = comp!.ProcessCount > 0 ? $"{comp.ProcessCount} 项任务" : "计算运行中";
            computeSummary = $"{taskPart} · CPU {comp.CpuUsagePercent:0}% · 内存 {comp.MemoryUsagePercent:0}%";
        }
        else if (computeReady)
        {
            computeSummary = $"空闲 · CPU {comp!.CpuUsagePercent:0}% · 内存 {comp.MemoryUsagePercent:0}%";
        }
        else if (comp?.Status == "disabled")
        {
            computeSummary = "已关闭";
        }
        else
        {
            computeSummary = "状态待确认";
            computeDetailNote = LastSample("计算", comp?.LastSuccessfulSampleAt);
        }

        // 协调提示：仅在需要协调时展示
        var nameMissing = string.IsNullOrWhiteSpace(rc?.OperatorName);
        var guidanceStatus = remote && rc!.Conflict ? "控制冲突" : "";
        var guidance = connection == "ready" ? ""
            : remote && !rc!.Conflict && !nameMissing ? $"先联系 {rc.OperatorName}"
            : checkWithTeam;
        if (computing && guidance.Length > 0) guidance += " · 保留任务";

        return new(
            primary,
            color,
            summaryPrimary,
            summaryDuration,
            summarySecondary,
            computing,
            remote,
            remoteTool,
            remoteOperator,
            remoteStatusTag,
            remotePreciseDuration,
            remoteDetailNote,
            computeSummary,
            computeDetailNote,
            guidanceStatus,
            guidance,
            alerts,
            hasSample,
            connection == "ready" ? null : link);
    }

    internal static bool HasDisplayIdentity(RemoteControlInfo rc) =>
        !string.IsNullOrWhiteSpace(rc.OperatorName)
        || (rc.HasConfirmedDevice && !string.IsNullOrWhiteSpace(rc.PeerDeviceId));

    internal static string? Identity(RemoteControlInfo rc, string operatorSeparator = "：") =>
        !string.IsNullOrWhiteSpace(rc.OperatorName) ? "使用人" + operatorSeparator + rc.OperatorName
        : rc.HasConfirmedDevice && !string.IsNullOrWhiteSpace(rc.PeerDeviceId) ? "设备未绑定"
        : rc.PeerSource == "popup-ocr" && !string.IsNullOrWhiteSpace(rc.PeerDeviceName)
            ? "设备：" + rc.PeerDeviceName + " · 正在识别中"
            : null;

    private static string ResolveSummarySubject(RemoteControlInfo rc, bool identityPending)
    {
        if (!string.IsNullOrWhiteSpace(rc.OperatorName)) return rc.OperatorName!;
        if (rc.HasConfirmedDevice && !string.IsNullOrWhiteSpace(rc.PeerDeviceId))
            return string.IsNullOrWhiteSpace(rc.PeerDeviceName) ? "设备未绑定" : $"设备未绑定 · {rc.PeerDeviceName}";
        if (rc.PeerSource == "popup-ocr" && !string.IsNullOrWhiteSpace(rc.PeerDeviceName))
            return identityPending
                ? $"设备：{rc.PeerDeviceName} · 正在识别中"
                : $"设备：{rc.PeerDeviceName} · 使用人未识别";
        return identityPending ? "正在识别中" : "使用人未识别";
    }

    private static string ResolveOperatorDisplay(RemoteControlInfo rc, bool identityPending)
    {
        if (!string.IsNullOrWhiteSpace(rc.OperatorName)) return rc.OperatorName!;
        if (rc.HasConfirmedDevice && !string.IsNullOrWhiteSpace(rc.PeerDeviceId)) return "设备未绑定";
        return identityPending ? "正在识别中" : "使用人未识别";
    }

    private static string LastSample(string name, DateTimeOffset? value) => value is { } time
        ? $"{name}上次更新 {time.LocalDateTime:MM-dd HH:mm:ss}" : $"{name}暂无检测记录";

    private static string ShortDuration(int seconds) => seconds switch
    {
        >= 3600 => $"{seconds / 3600} 小时 {seconds % 3600 / 60} 分钟",
        >= 60 => $"{seconds / 60} 分钟",
        _ => $"{Math.Max(0, seconds)} 秒"
    };
}
