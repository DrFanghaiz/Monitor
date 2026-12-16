using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace Monitor.App.Infrastructure.System;

/// <summary>UU 客户端界面上「谁在控制这台电脑」的信息。</summary>
/// <remarks>Count：-1 表示数量未知/解析失败；0 表示界面明确写着 0 台；正值表示读到的台数。</remarks>
public sealed record UuControllerUiInfo(string DisplayName, int Count, string? Duration)
{
    internal UuConnectionObservation? Connection { get; init; }
}

/// <summary>
/// 从 UU（网易UU远程，GameViewer.exe）客户端窗口里读「正在控制此电脑的设备」。
///
/// 为什么要走 UI：UU 4.44 的被控方向对标准用户进程几乎完全不可见——
///   uuyc-cli device status 恒返回 hasActiveConnections=false（它只看得见“我控制别人”），
///   assist status 恒空，本地 ini/日志不记录入向会话，日志 slog 是加密二进制，
///   中继连接全是 :443 中继地址、没有 P2P 对端 IP。
/// 只有客户端自己的界面明确写着「当前有 N 台设备正在控制此电脑」并列出设备名：
///   ControllerInfoView.textLabel                      -> 当前有 1 台设备正在控制此电脑
///   ControllerInfoView.ControllerItemWidget.controllerNameLabel -> 控制端设备名
///   ControllerInfoView.ControllerItemWidget.controllTimeLabel   -> 连接时间 00:29:09
/// 实测（2026-10-31）这些 AutomationId 稳定存在，Qt 的 UIA 提供者也支持 FromHandle。
///
/// 界面名称仅用于展示；设备号由会话文件证据独立确认。
/// 客户端没运行、界面没打开、UU 改版都会让读取失败，因此所有异常都被吞掉并短暂退避，
/// 绝不能因为读不到身份而影响占用检测本身。
/// </summary>
public static class UuControllerUi
{
    private const string ClientProcess = "GameViewer";
    private const string IdTextLabel = "ControllerInfoView.textLabel";
    private const string IdControllerName = "ControllerInfoView.ControllerItemWidget.controllerNameLabel";
    private const string IdControllerTime = "ControllerInfoView.ControllerItemWidget.controllTimeLabel";

    private static readonly Regex CountPattern = new(@"(\d+)\s*台", RegexOptions.Compiled);
    private static readonly TimeSpan SuccessCache = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FailBackoff = TimeSpan.FromSeconds(20);

    private static readonly object Gate = new();
    private static UuControllerUiInfo? _cached;
    private static DateTime _cachedAtUtc = DateTime.MinValue;
    private static DateTime _failedAtUtc = DateTime.MinValue;
    private static long? _lastReadFinished;

    /// <summary>
    /// 读取当前控制端信息；读不到返回 null（调用方按“未知”处理）。
    /// 结果缓存 5 秒，失败后退避 20 秒，避免监视循环每 2 秒做一次 UIA 全树扫描。
    /// </summary>
    public static UuControllerUiInfo? TryRead(bool bypassCache = false)
    {
        lock (Gate)
        {
            var now = DateTime.UtcNow;
            if (bypassCache)
            {
                if (_lastReadFinished is long finished && Stopwatch.GetElapsedTime(finished).TotalMilliseconds < 500)
                    return _cached;
            }
            else
            {
                if (_cached != null && now - _cachedAtUtc < SuccessCache) return _cached;
                if (now - _failedAtUtc < FailBackoff) return null;
            }

            _cached = null;
            try
            {
                var pid = FindClientProcessId(out bool singleClient);
                if (pid == 0)
                {
                    _failedAtUtc = now;
                    return null;
                }

                var info = ReadCore(pid, singleClient);
                if (info == null)
                {
                    _failedAtUtc = now;
                    _cached = null;
                    return null;
                }

                _cached = info;
                _cachedAtUtc = now;
                _failedAtUtc = DateTime.MinValue;
                return info;
            }
            catch
            {
                _failedAtUtc = now;
                return null;
            }
            finally { _lastReadFinished = Stopwatch.GetTimestamp(); }
        }
    }

    private static int FindClientProcessId(out bool singleClient)
    {
        var procs = Process.GetProcessesByName(ClientProcess);
        singleClient = procs.Length == 1;
        try
        {
            foreach (var p in procs)
            {
                if (p.Id > 0) return p.Id;
            }
            return 0;
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
    }

    private static UuControllerUiInfo? ReadCore(int pid, bool singleClient)
    {
        foreach (var hWnd in EnumVisibleWindows(pid))
        {
            AutomationElement root;
            try { root = AutomationElement.FromHandle(hWnd); }
            catch { continue; }
            if (root == null) continue;

            AutomationElementCollection all;
            try { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
            catch { continue; }

            string? countText = null, name = null, duration = null;
            int countLabels = 0, nameLabels = 0, timeLabels = 0;
            long durationObservedAt = 0;
            foreach (AutomationElement element in all)
            {
                string id;
                try { id = element.Current.AutomationId ?? ""; }
                catch { continue; }

                if (id == IdTextLabel)
                {
                    countLabels++;
                    countText = SafeName(element) ?? countText;
                }
                else if (id == IdControllerName)
                {
                    nameLabels++;
                    if (string.IsNullOrWhiteSpace(name)) name = SafeName(element);
                }
                else if (id == IdControllerTime)
                {
                    timeLabels++;
                    if (string.IsNullOrWhiteSpace(duration))
                    {
                        duration = SafeName(element);
                        durationObservedAt = Stopwatch.GetTimestamp();
                    }
                }
            }

            // 这个窗口不是主界面（没有 ControllerInfoView），换下一个
            if (countText == null && name == null) continue;

            // -1 表示数量未知/解析失败；0 表示界面明确写着 0 台；只有明确读到 1 才是单控制端。
            // 旧逻辑把未知和 0 都改成 1，会让“只有一个控制端”的确认条件凭空成立。
            var count = -1;
            var match = countText == null ? Match.Empty : CountPattern.Match(countText);
            if (match.Success) int.TryParse(match.Groups[1].Value, out count);

            // 没有名字也没有明确数量，这个窗口没有可用的控制端信息。
            if (count < 0 && string.IsNullOrWhiteSpace(name)) return new UuControllerUiInfo("", 0, null);

            var info = new UuControllerUiInfo(name ?? string.Empty, count, duration);
            if (!singleClient || count != 1 || countLabels != 1 || nameLabels != 1 || timeLabels != 1
                || name == null || duration == null)
                return info;

            // 读取额外信息失败时，原有的界面名称和人数仍然可用。
            try
            {
                using var client = Process.GetProcessById(pid);
                if (client.MainModule?.FileName is { } path && !path.StartsWith(@"\\", StringComparison.Ordinal)
                    && UuDeviceCatalog.IsTrustedBinary(path, "GameViewer.exe"))
                    info = info with { Connection = UuConnectionObservation.FromUi(
                        pid, client.StartTime.ToUniversalTime().Ticks, durationObservedAt, name, duration) };
            }
            catch (Exception ex) when (ex is global::System.ComponentModel.Win32Exception or InvalidOperationException
                or ArgumentException or global::System.Security.Cryptography.CryptographicException)
            {
                // 控制端续接证据不可用。
            }
            return info;
        }

        return null;
    }

    private static string? SafeName(AutomationElement element)
    {
        try
        {
            var name = element.Current.Name;
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        catch
        {
            return null;
        }
    }

    internal static List<IntPtr> EnumVisibleWindows(int pid)
    {
        var result = new List<IntPtr>();
        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var owner);
            if (owner != (uint)pid) return true;
            if (!IsWindowVisible(hWnd)) return true;
            result.Add(hWnd);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
}
