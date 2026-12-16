using System.Diagnostics;
using System.Net;
using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Monitor.App.Infrastructure.System;

/// <summary>
/// 远程占用检测器：覆盖本机部署的三种远控工具 —— 向日葵(Sunlogin/AweSun)、ToDesk、UU远程(UURemote)。
///
/// 判定原则：
///  - 只有检测到"会话级"信号才认为占用（IsDetected=true）；
///  - 仅"后台进程在运行"（软件常驻、无人连接）不算占用，只作为低置信度提示，
///    避免 ToDesk/UU 常驻导致状态永远显示"占用"；
///  - 多个工具同时被控时，ActiveToolNames 会列出全部工具，RemoteType 用 " + " 连接。
/// 会话信号来自会话进程、窗口、工具界面或已标定的串流活动。
/// </summary>
public class ProcessDetector
{
    private sealed class ToolSpec
    {
        public string Id { get; init; } = "";
        public string DisplayName { get; init; } = "";
        /// <summary>后台常驻进程名（不含 .exe，忽略大小写）。仅作低置信度提示。</summary>
        public string[] BackgroundProcesses { get; init; } = Array.Empty<string>();
        /// <summary>出现即代表"会话"的进程名。</summary>
        public string[] SessionProcesses { get; init; } = Array.Empty<string>();
        /// <summary>命中即可视窗口标题即代表"会话"的关键词。</summary>
        public string[] WindowKeywords { get; init; } = Array.Empty<string>();
        /// <summary>是否为向日葵（需要按路径判断 agent 进程）。</summary>
        public bool IsSunlogin { get; init; }
        /// <summary>是否排除与关键词完全相同的窗口标题（避免把主界面当成会话）。</summary>
        public bool ExcludeExactWindowTitle { get; init; }
    }

    private static readonly ToolSpec[] Tools =
    {
        new()
        {
            Id = "sunlogin", DisplayName = "向日葵", IsSunlogin = true,
            BackgroundProcesses = new[] { "AweSun", "awesun_guard", "AweSunService" },
            SessionProcesses = Array.Empty<string>(),
            WindowKeywords = new[] { "向日葵-远程会话", "向日葵远程会话", "向日葵-控制" }
        },
        new()
        {
            Id = "todesk", DisplayName = "ToDesk",
            BackgroundProcesses = new[] { "ToDesk", "ToDesk_Service", "ToDeskClient" },
            SessionProcesses = new[] { "ToDesk_Session" },
            WindowKeywords = new[] { "ToDesk远程控制", "ToDesk - 远程控制", "正在被远程控制" },
            ExcludeExactWindowTitle = true
        },
        new()
        {
            // 网易UU远程基于 GameViewer 内核：GameViewer / GameViewerServer 等常驻后台，
            // 主界面窗口标题为“网易UU远程”，绝不能当作会话（否则空闲也误报占用）。
            // 会话级信号：uuyc-mux 串流进程，或明确的“正在被远程控制”提示窗口。
            Id = "uuremote", DisplayName = "UU远程",
            BackgroundProcesses = new[] { "GameViewer", "GameViewerServer", "GameViewerService", "GameViewerHealthd", "GameViewerLauncher", "uuyc-cli", "uuyc-mux" },
            SessionProcesses = new[] { "uuyc-mux" },
            // “被控提示”类文案（部分版本会在被控时弹出提示窗口）。
            // 被控会话的主判据见下方 HasUuSessionWindow()：GameViewerPrivateWindowClass 窗口。
            WindowKeywords = new[] { "正在被远程控制", "远程控制中", "UU远程控制" },
            ExcludeExactWindowTitle = false
        }
    };

    // 向日葵 agent 子路径（会话进程按路径区分）
    private const string SunloginAgentPath = @"\SunloginClient\agent\";
    private const string AweSunAgentPath = @"\AweSun\agent\";

    private readonly Func<int[], UuUdpProbeResult>? _probeUuTraffic;
    private readonly Func<IReadOnlySet<int>, bool?>? _hasTodeskSession;

    public ProcessDetector() { }

    internal ProcessDetector(Func<int[], bool> hasUuTraffic, Func<IReadOnlySet<int>, bool> hasTodeskSession)
    {
        _probeUuTraffic = pids => new UuUdpProbeResult(hasUuTraffic(pids), null);
        _hasTodeskSession = pids => hasTodeskSession(pids);
    }

    internal ProcessDetector(Func<int[], bool?> hasUuTraffic, Func<IReadOnlySet<int>, bool?> hasTodeskSession)
    {
        _probeUuTraffic = pids => new UuUdpProbeResult(hasUuTraffic(pids), null);
        _hasTodeskSession = hasTodeskSession;
    }

    internal ProcessDetector(Func<int[], UuUdpProbeResult> probeUuTraffic, Func<IReadOnlySet<int>, bool?> hasTodeskSession)
    {
        _probeUuTraffic = probeUuTraffic;
        _hasTodeskSession = hasTodeskSession;
    }

    public DetectionResult Detect() => Detect(Process.GetProcesses, HasUuSessionWindow);

    internal DetectionResult Detect(Func<Process[]> getProcesses, Func<bool> detectUuSessionWindow)
    {
        try
        {
            // ---- 一次性快照所有进程名 ----
            var procNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pidNames = new Dictionary<int, string>();
            var all = getProcesses();
            try
            {
                foreach (var p in all)
                {
                    try
                    {
                        procNames.Add(p.ProcessName);
                        pidNames[p.Id] = p.ProcessName;
                    }
                    catch { }
                }
            }
            finally
            {
                foreach (var p in all) { try { p.Dispose(); } catch { } }
            }

            // 窗口标题必须连同所属进程一起取：标题本身不能证明是哪个远控工具的窗口。
            var todeskWindowPids = new HashSet<int>();
            var windowTitles = GetVisibleWindowTitles(pidNames, todeskWindowPids);

            var activeTools = new List<string>();
            var activeIds = new List<string>();
            var runningOnly = new List<string>();
            var signals = new List<string>();
            bool sunloginRunning = pidNames.Values.Any(name => IsToolProcess("sunlogin", name));
            var sunloginAgentStatus = ReadSunloginAgentStatus(pidNames, ReadExecutablePath);
            var uuServerPids = pidNames.Where(p =>
                string.Equals(p.Value, "GameViewerServer", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Key).ToArray();
            UuUdpProbeResult? uuProbe = _probeUuTraffic?.Invoke(uuServerPids);
            bool? uuTrafficProbe = uuProbe?.HasTraffic;
            bool uuHasTraffic = uuTrafficProbe == true;
            bool? todeskSessionProbe = todeskWindowPids.Count > 0 ? _hasTodeskSession?.Invoke(todeskWindowPids) : false;
            bool todeskHasSession = todeskSessionProbe == true;
            var uuUiChecked = false;
            UuControllerUiInfo? uuUi = null;

            foreach (var tool in Tools)
            {
                bool hasSessionProcess = tool.SessionProcesses.Any(n => procNames.Contains(n));
                if (tool.IsSunlogin && !hasSessionProcess)
                    hasSessionProcess = sunloginAgentStatus == "matched";

                bool hasBackground = tool.BackgroundProcesses.Any(n => procNames.Contains(n));
                bool hasSessionWindow = windowTitles.Any(w =>
                    MatchWindow(w.Title, tool, w.Pid, pidNames));

                bool hasUuSessionWindow = tool.Id == "uuremote" && detectUuSessionWindow();
                if (tool.Id == "uuremote" && hasBackground && !uuUiChecked)
                {
                    uuUi = UuControllerUi.TryRead();
                    uuUiChecked = true;
                }
                bool hasUuUiSession = tool.Id == "uuremote" && hasBackground && uuUi?.Count > 0;

                bool hasUuMedia = tool.Id == "uuremote" && uuHasTraffic;
                bool hasTodeskWorker = tool.Id == "todesk" && todeskHasSession;
                bool active = hasSessionProcess || hasSessionWindow || hasUuSessionWindow || hasUuUiSession
                    || hasUuMedia || hasTodeskWorker;

                if (active)
                {
                    activeIds.Add(tool.Id);
                    activeTools.Add(tool.DisplayName);
                    if (hasSessionProcess) signals.Add($"{tool.Id}:process");
                    if (hasSessionWindow || hasUuSessionWindow) signals.Add($"{tool.Id}:window");
                    if (hasUuUiSession) signals.Add($"{tool.Id}:ui");
                    if (hasUuMedia) signals.Add("uuremote:udp");
                    if (hasTodeskWorker) signals.Add("todesk:session-worker");
                }
                else if (hasBackground)
                {
                    runningOnly.Add(tool.DisplayName);
                }
            }

            // 向日葵回环端口（仅在已判为向日葵占用时补充信号）
            if (activeIds.Contains("sunlogin") && CountSunloginLoopbackConnections() > 0)
                signals.Add("sunlogin:loopback");

            if (activeTools.Count > 0)
            {
                bool anyWindow = signals.Any(s => s.EndsWith(":window", StringComparison.Ordinal));
                bool anyUi = signals.Any(s => s.EndsWith(":ui", StringComparison.Ordinal));
                return new DetectionResult
                {
                    IsDetected = true,
                    RemoteType = string.Join(" + ", activeTools),
                    ActiveToolIds = activeIds,
                    ActiveToolNames = activeTools,
                    RunningToolNames = runningOnly,
                    Source = "process" + (anyWindow ? ",window" : "") + (anyUi ? ",ui" : "")
                        + (uuHasTraffic ? ",udp" : "") + (todeskHasSession ? ",session-worker" : ""),
                    Confidence = signals.Count == 1 && uuHasTraffic ? "medium" : "high",
                    CheckedAt = NowStr(),
                    Message = activeTools.Count == 1
                        ? $"检测到 {activeTools[0]} 远程会话"
                        : $"检测到多个远程会话：{string.Join("、", activeTools)}",
                    MatchedSignals = signals,
                    SunloginRunning = sunloginRunning,
                    SunloginAgentStatus = sunloginAgentStatus,
                    UuUdpSnapshot = uuProbe?.Snapshot
                };
            }

            if (runningOnly.Count > 0)
            {
                bool probeUnavailable =
                    (runningOnly.Contains("向日葵") && sunloginAgentStatus == "path_unavailable")
                    || (runningOnly.Contains("ToDesk") && todeskWindowPids.Count > 0 && todeskSessionProbe == null)
                    || (runningOnly.Contains("UU远程") && uuServerPids.Length > 0 && uuUi?.Count != 0 && uuTrafficProbe == null);
                return new DetectionResult
                {
                    IsDetected = false,
                    RemoteType = null,
                    ActiveToolIds = new List<string>(),
                    ActiveToolNames = new List<string>(),
                    RunningToolNames = runningOnly,
                    Source = "process",
                    Confidence = "low",
                    CheckedAt = NowStr(),
                    Message = probeUnavailable
                        ? "部分远控探针不可用，当前无法确认是否空闲"
                        : $"{string.Join("、", runningOnly)} 正在后台运行，未检测到远程会话",
                    MatchedSignals = new List<string> { "background_process" },
                    SunloginRunning = sunloginRunning,
                    SunloginAgentStatus = sunloginAgentStatus,
                    ProbeUnavailable = probeUnavailable,
                    UuUdpSnapshot = uuProbe?.Snapshot
                };
            }

            return new DetectionResult
            {
                IsDetected = false,
                RemoteType = null,
                ActiveToolIds = new List<string>(),
                ActiveToolNames = new List<string>(),
                RunningToolNames = new List<string>(),
                Source = "process",
                Confidence = "",
                CheckedAt = NowStr(),
                SunloginRunning = sunloginRunning,
                SunloginAgentStatus = sunloginAgentStatus
            };
        }
        catch (Exception ex)
        {
            return new DetectionResult
            {
                IsDetected = false, RemoteType = null, Source = "",
                Confidence = "", CheckedAt = NowStr(),
                ErrorMessage = $"Detection failed: {ex.Message}"
            };
        }
    }

    private static bool MatchWindow(
        string title, ToolSpec tool, uint pid, IReadOnlyDictionary<int, string> pidNames)
    {
        // 标题本身不携带归属信息：必须先确认窗口属于该工具的进程。
        // 否则任意编辑器里出现“正在被远程控制”都会同时命中 ToDesk 和 UU。
        if (!pidNames.TryGetValue(unchecked((int)pid), out var procName)
            || !IsToolProcess(tool.Id, procName))
            return false;

        foreach (var kw in tool.WindowKeywords)
        {
            if (!title.Contains(kw, StringComparison.OrdinalIgnoreCase)) continue;
            if (tool.ExcludeExactWindowTitle
                && string.Equals(title.Trim(), kw, StringComparison.OrdinalIgnoreCase))
                continue;
            return true;
        }
        return false;
    }

    internal static string ReadSunloginAgentStatus(
        IReadOnlyDictionary<int, string> pidNames, Func<int, string?> readPath)
    {
        bool pathUnavailable = false;
        foreach (var (pid, name) in pidNames)
        {
            bool isAweSun = string.Equals(name, "AweSun", StringComparison.OrdinalIgnoreCase);
            if (!isAweSun
                && !string.Equals(name, "awesun_guard", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "AweSunService", StringComparison.OrdinalIgnoreCase))
                continue;

            string? path;
            try
            {
                path = readPath(pid);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
            {
                pathUnavailable = true;
                continue;
            }

            if (string.IsNullOrEmpty(path))
            {
                pathUnavailable = true;
                continue;
            }

            if (path.Contains(SunloginAgentPath, StringComparison.OrdinalIgnoreCase)
                || (isAweSun && path.Contains(AweSunAgentPath, StringComparison.OrdinalIgnoreCase)))
                return "matched";
        }
        return pathUnavailable ? "path_unavailable" : "not_found";
    }

    private static string? ReadExecutablePath(int pid)
    {
        const uint queryLimitedInformation = 0x1000;
        using var handle = OpenProcess(queryLimitedInformation, false, pid);
        if (!handle.IsInvalid)
        {
            var path = new StringBuilder(1024);
            int size = path.Capacity;
            if (QueryFullProcessImageName(handle, 0, path, ref size)) return path.ToString();
        }

        using var process = Process.GetProcessById(pid);
        return process.MainModule?.FileName;
    }

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder name, ref int size);

    // ---- Win32 窗口枚举（Unicode）----
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private static List<(string Title, uint Pid)> GetVisibleWindowTitles(
        IReadOnlyDictionary<int, string> pidNames, HashSet<int> todeskWindowPids)
    {
        var titles = new List<(string Title, uint Pid)>();
        var windowClass = new StringBuilder(256);
        try
        {
            EnumWindows((hWnd, _) =>
            {
                if (GetWindowThreadProcessId(hWnd, out uint pid) == 0
                    || !pidNames.TryGetValue(unchecked((int)pid), out var processName)) return true;
                if (!IsWindowVisible(hWnd))
                {
                    if (string.Equals(processName, "ToDesk", StringComparison.OrdinalIgnoreCase)
                        && GetClassName(hWnd, windowClass, windowClass.Capacity) != 0
                        && string.Equals(windowClass.ToString(), "TODESK_CLIENT", StringComparison.OrdinalIgnoreCase))
                        todeskWindowPids.Add(unchecked((int)pid));
                    return true;
                }
                // 只有远控进程的标题才参与判定，跳过其余窗口的跨进程文本读取。
                if (!IsToolProcess("todesk", processName) && !IsToolProcess("uuremote", processName)
                    && !IsToolProcess("sunlogin", processName)) return true;
                int len = GetWindowTextLength(hWnd);
                if (len == 0) return true;
                var sb = new StringBuilder(len + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                var title = sb.ToString();
                if (string.IsNullOrWhiteSpace(title)) return true;

                titles.Add((title, pid));
                return true;
            }, IntPtr.Zero);
        }
        catch { /* 枚举失败时返回已收集的标题 */ }
        return titles;
    }

    // ---- UU远程 被控会话窗口（GameViewerPrivateWindowClass）----
    // 实测（2026-10-31，UU 4.44.0.3919）：被控会话期间该窗口存在且可见（2048x1152，
    // 位于 0,0）；断开连接后窗口被销毁，重连后重新创建。空闲（UU 客户端仍登录运行）时
    // 既没有该窗口也没有 uuyc-mux 进程，因此用它判定会话不会误报。
    // 用窗口类名而不是标题：标题 GameViewerPrivateWindowName 属于内部名，后续版本可能改。
    private const string UuSessionWindowClass = "GameViewerPrivateWindowClass";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private static bool HasUuSessionWindow() => FindUuSessionWindow() != null;

    /// <summary>
    /// 返回 UU 被控会话采集窗口（GameViewerPrivateWindowClass）的尺寸；没有则返回 null。
    /// 该窗口通常按对端屏幕比例铺开，可用于和“最近控制端”配置里的屏幕比例互相校验，
    /// 避免把上一位控制端的设备号套到当前会话上（见 UuPeerCatalog）。
    /// </summary>
    public static (int Width, int Height)? FindUuSessionWindow()
    {
        (int Width, int Height)? found = null;
        var cls = new StringBuilder(256);
        try
        {
            EnumWindows((hWnd, _) =>
            {
                if (GetClassName(hWnd, cls, cls.Capacity) < UuSessionWindowClass.Length) return true;
                if (!cls.ToString().StartsWith(UuSessionWindowClass, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (GetWindowThreadProcessId(hWnd, out uint pid) == 0) return true;
                try
                {
                    using var process = Process.GetProcessById((int)pid);
                    if (!IsUuSessionWindowOwner(IsWindowVisible(hWnd), process.ProcessName)) return true;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
                {
                    // 窗口所属进程可能已退出，继续检查其它窗口。
                    return true;
                }

                // 会话窗口是覆盖整个桌面区域的采集窗口；过小的残留窗口不算
                if (!GetWindowRect(hWnd, out var rect)) return true;
                int width = rect.Right - rect.Left;
                int height = rect.Bottom - rect.Top;
                if (width >= 640 && height >= 480)
                {
                    found = (width, height);
                    return false;
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { /* 枚举失败按未检测到处理 */ }
        return found;
    }

    internal static bool IsUuSessionWindowOwner(bool visible, string name) =>
        visible && (name.Equals("GameViewer", StringComparison.OrdinalIgnoreCase)
            || name.Equals("GameViewerServer", StringComparison.OrdinalIgnoreCase));

    // ---- 回环端口检测（向日葵）----
    private static int CountSunloginLoopbackConnections()
    {
        try
        {
            var connections = IPGlobalProperties
                .GetIPGlobalProperties()
                .GetActiveTcpConnections();

            return connections.Count(c =>
                IPAddress.IsLoopback(c.LocalEndPoint.Address) &&
                IPAddress.IsLoopback(c.RemoteEndPoint.Address) &&
                (c.LocalEndPoint.Port is >= 11200 and <= 11299 ||
                 c.LocalEndPoint.Port == 7635 ||
                 c.RemoteEndPoint.Port is >= 11200 and <= 11299 ||
                 c.RemoteEndPoint.Port == 7635));
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsToolProcess(string toolId, string name) => toolId switch
    {
        "sunlogin" => name.Contains("AweSun", StringComparison.OrdinalIgnoreCase)
                      || name.Contains("Sunlogin", StringComparison.OrdinalIgnoreCase),
        "todesk" => name.Contains("ToDesk", StringComparison.OrdinalIgnoreCase),
        "uuremote" => name.Contains("GameViewer", StringComparison.OrdinalIgnoreCase)
                      || name.Contains("uuyc", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static string NowStr() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
}

public class DetectionResult
{
    public bool IsDetected { get; set; }
    public string? RemoteType { get; set; }
    public string Source { get; set; } = "process";
    public string Confidence { get; set; } = "low";
    public string? ErrorMessage { get; set; }
    public string CheckedAt { get; set; } = "";
    public List<string> MatchedSignals { get; set; } = new();
    internal bool SunloginRunning { get; set; }
    public string? SunloginAgentStatus { get; set; }
    public string? Message { get; set; }

    /// <summary>当前处于"会话"状态的工具 id 列表（如 sunlogin/todesk/uuremote）。</summary>
    public List<string> ActiveToolIds { get; set; } = new();
    /// <summary>当前处于"会话"状态的工具显示名列表。</summary>
    public List<string> ActiveToolNames { get; set; } = new();
    /// <summary>仅后台运行、未确认会话的工具显示名列表。</summary>
    public List<string> RunningToolNames { get; set; } = new();
    /// <summary>是否有运行中远控工具的关键探针当前不可用（如 WMI/ETW/路径权限受限）。</summary>
    public bool ProbeUnavailable { get; set; }
    /// <summary>UU 远程 UDP 滑窗快照（用于识别弱 UDP 信号的连续性，避免滑窗样本重复计数）。</summary>
    internal UuUdpSnapshot? UuUdpSnapshot { get; set; }
}
