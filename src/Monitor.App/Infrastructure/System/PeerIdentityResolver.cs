using System.Diagnostics;

namespace Monitor.App.Infrastructure.System;

/// <summary>一个“可能的对端设备”。</summary>
public sealed record PeerCandidate(string Tool, string DeviceId, string? DeviceName,
    double Confidence = 0d, string? Source = null)
{
    /// <summary>
    /// 是否已确认是“当前控制端”，而不只是可能/历史/推断设备。
    /// 只有能唯一对应到本次会话控制端的证据才为 true；CLI 在线列表、指纹推断、
    /// 本地历史记录都只是候选，不能直接用于自动认人或永久绑定。
    /// </summary>
    public bool IsConfirmed { get; init; }
    internal long? ObservationTicks { get; init; }
}

/// <summary>用文件打开事件、控制端界面或连接通知识别本次会话的设备。</summary>
public class PeerIdentityResolver
{
    internal const string ProvisionalUuSource = "file-trace-provisional";
    private readonly UuFileOpenTracker? _uuFileTracker;
    private readonly SunloginPopupWatcher? _sunloginPopups;
    private bool _uuUiConflict;
    private UuFileCorrelationStatus _lastUuFileStatus;
    internal bool HasUuConflict { get; private set; }
    internal bool HasSunloginConflict { get; private set; }
    internal UuConnectionObservation? CurrentUuConnection { get; private set; }
    internal bool IsUuFileEvidenceAbsent { get; private set; }

    public PeerIdentityResolver(string? uuLocalDeviceName = null)
        : this(null, null) { }

    internal PeerIdentityResolver(UuFileOpenTracker? uuFileTracker, SunloginPopupWatcher? sunloginPopups)
    {
        _uuFileTracker = uuFileTracker;
        _sunloginPopups = sunloginPopups;
    }

    public List<PeerCandidate> ResolveAll(IEnumerable<string> activeToolIds, long? sampleTicks = null, bool bypassUuCache = false)
    {
        var result = new List<PeerCandidate>();
        foreach (var tool in activeToolIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                switch (tool)
                {
                    case "todesk": result.AddRange(ReadTodesk()); break;
                    case "uuremote": result.AddRange(ResolveUuUiOnly(sampleTicks, bypassCache: bypassUuCache)); break;
                    case "sunlogin": result.AddRange(ResolveSunloginOnly(sampleTicks)); break;
                }
            }
            catch (Exception ex)
            {
                // 单个工具读取失败不影响其它工具
                if (tool == "uuremote") _uuFileTracker?.LogUiRejection("resolver-error-" + ex.GetType().Name);
            }
        }
        return result;
    }

    public List<PeerCandidate> ResolveSunloginOnly(long? sampleTicks = null)
    {
        var popup = _sunloginPopups?.Evaluate(sampleTicks ?? Stopwatch.GetTimestamp());
        HasSunloginConflict = popup is { Status: SunloginPopupStatus.Conflict };
        return popup is { Status: SunloginPopupStatus.Confirmed }
            ? [new("sunlogin", string.Empty, popup.Value.DeviceName, 1.0d, "popup-ocr")
                { IsConfirmed = true, ObservationTicks = popup.Value.EventTicks }]
            : [];
    }

    // ---------------- ToDesk ----------------
    // 实测（2026-10）：ToDesk 不在本地明文存储“当前控制端设备号”。
    // 用户确认 234806772 = 本机自己的 ToDesk 号；控制端 139851994 在全盘任何文件中都搜不到
    //（只存在于加密数据/服务端）。devicealias.json 记录的是本机/通讯录设备，不能代表当前控制端。
    // 因此 ToDesk 不做设备自动识别，身份交“网页登记兜底”；入站由 TodeskInboundProbe 检测。
    private static List<PeerCandidate> ReadTodesk() => new();

    public List<PeerCandidate> ResolveUuUiOnly(long? sampleTicks = null, long? cutoffTicks = null, bool bypassCache = false)
    {
        long now = sampleTicks ?? Stopwatch.GetTimestamp();
        if (!cutoffTicks.HasValue)
        {
            CurrentUuConnection = null;
            IsUuFileEvidenceAbsent = false;
            if (bypassCache) _uuUiConflict = false;
        }
        var file = _uuFileTracker?.Evaluate(now, cutoffTicks) ?? default;
        if (!cutoffTicks.HasValue && file.Status == UuFileCorrelationStatus.Pending)
            file = _uuFileTracker!.InspectProvisional(now);

        // 结算旧会话时只使用截止时间前的文件事件，界面可能已经显示下一位控制端。
        if (cutoffTicks.HasValue && (file.Status != UuFileCorrelationStatus.Unique || _uuFileTracker!.HasUiRejection))
            return [];

        if (file.Status == UuFileCorrelationStatus.Conflict)
        {
            if (!cutoffTicks.HasValue) HasUuConflict = true;
            return [];
        }

        bool refreshUi = bypassCache || file.Status is UuFileCorrelationStatus.Pending or UuFileCorrelationStatus.Provisional
            || (file.Status == UuFileCorrelationStatus.Unique && _lastUuFileStatus != file.Status);
        var ui = cutoffTicks.HasValue ? null : UuControllerUi.TryRead(bypassCache: refreshUi);
        if (ui is { Count: >= 2 })
        {
            _uuUiConflict = true;
            _uuFileTracker?.LogUiRejection("multiple-controllers", file.DeviceId);
        }
        if (!cutoffTicks.HasValue)
        {
            HasUuConflict = _uuUiConflict;
            _lastUuFileStatus = file.Status;
            CurrentUuConnection = !_uuUiConflict && ui is { Count: 1 } ? ui.Connection : null;
            IsUuFileEvidenceAbsent = file.Status == UuFileCorrelationStatus.None;
        }
        if (_uuUiConflict || file.Status is UuFileCorrelationStatus.Pending or UuFileCorrelationStatus.Incomplete)
            return [];

        if (file.Status is UuFileCorrelationStatus.Unique or UuFileCorrelationStatus.Provisional)
        {
            bool provisional = file.Status == UuFileCorrelationStatus.Provisional;
            string id = file.DeviceId!;
            if (provisional)
                return now >= file.ReadyTicks
                    ? [new("uuremote", id, null, 0.75d, ProvisionalUuSource)]
                    : [];

            // 只在文件证据确认 ID 后使用当前单一控制端的名称，名称不参与归属。
            string? name = ui is { Count: 1 } ? ui.DisplayName.Trim() : null;
            return [new("uuremote", id, name, 1.0d, "file-trace") { IsConfirmed = true }];
        }

        if (ui is not { Count: 1 } || string.IsNullOrWhiteSpace(ui.DisplayName)) return [];
        return [new("uuremote", "", ui.DisplayName.Trim(), 0.5d, "ui")];
    }
}
