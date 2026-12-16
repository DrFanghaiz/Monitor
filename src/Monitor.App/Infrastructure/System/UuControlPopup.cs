using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace Monitor.App.Infrastructure.System;

internal enum UuPopupState { Unknown, Active, Ended }

internal readonly record struct UuPopupSample(UuPopupState State, string? Suffix, long ObservedTicks)
{
    internal string? SizeText { get; init; }
    public override string ToString() => State.ToString();
}

// 只读 UU 辅助功能树。供已建立的会话复核，不能用于建连、认人或绑定。
internal sealed class UuControlPopup : IDisposable
{
    internal readonly record struct Reading(int Pid, nint Window, UuPopupState State, string? Suffix, int Width = 0, int Height = 0)
    {
        public override string ToString() => State.ToString();
    }

    // 一轮发起、下一轮取结果。覆盖两个默认的三秒周期及调度余量，避免提示每轮闪退。
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(7);
    private const string Middle = "ControlledMessageBoxClass.middleWidget";
    private const string Bottom = "ControlledMessageBoxClass.bottomWidget";
    private readonly Func<CancellationToken, IReadOnlyList<Reading>> _scanAll;
    private readonly Func<int, nint, bool> _visible;
    private readonly Func<int, nint, bool> _owned;
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();
    private readonly Dictionary<(int Pid, nint Window), UuPopupState> _retired = [];
    private readonly Dictionary<(int Pid, nint Window), UuPopupState> _sessionWindows = [];
    private Task<IReadOnlyList<Reading>>? _pending;
    private CancellationTokenSource? _deadline;
    private long _started;
    private int? _session;
    private bool _discardPending;
    private bool _disposed;
    private (int Pid, nint Window) _last;
    private UuPopupSample _sample;

    internal UuControlPopup() : this(ScanAll, Visible, TimeSpan.FromMilliseconds(1500), Owned) { }

    internal UuControlPopup(Func<CancellationToken, Reading> scan, Func<int, nint, bool> visible, TimeSpan timeout,
        Func<int, nint, bool>? owned = null)
        : this(ct =>
        {
            var r = scan(ct);
            return r.Window == 0 ? Array.Empty<Reading>() : new[] { r };
        }, visible, timeout, owned)
    { }

    internal UuControlPopup(Func<CancellationToken, IReadOnlyList<Reading>> scanAll, Func<int, nint, bool> visible, TimeSpan timeout,
        Func<int, nint, bool>? owned = null)
    {
        _scanAll = scanAll;
        _visible = visible;
        _owned = owned ?? visible;
        _timeout = timeout;
    }

    internal UuPopupSample Observe(int sessionId, long nowTicks)
    {
        lock (_gate)
        {
            if (_disposed) return default;
            if (_session != sessionId)
            {
                Clear();
                _session = sessionId;
            }

            // 隐藏或最小化不会销毁窗口，原窗口重现时仍不能移交给新会话。
            foreach (var stale in _retired.Keys.Where(w => !_owned(w.Pid, w.Window)).ToArray())
                _retired.Remove(stale);
            if (_pending is { IsCompleted: true })
            {
                // UIA 提供程序失败只影响本次读数。异常消息可能含有控件文字。
                if (_pending.Exception is { } error)
                    Trace.TraceWarning("UU popup unavailable: {0}", error.GetBaseException().GetType().Name);
                var readings = _pending.IsCompletedSuccessfully ? _pending.Result : Array.Empty<Reading>();
                _pending = null;
                _deadline!.Dispose();
                _deadline = null;
                if (_discardPending)
                {
                    foreach (var reading in readings)
                    {
                        if (reading.Window != 0)
                            RetireWindow((reading.Pid, reading.Window), reading.State, fromDiscard: true);
                    }
                    _discardPending = false;
                }
                else
                {
                    var activeCandidates = new List<Reading>();
                    var endedCandidates = new List<Reading>();

                    foreach (var reading in readings)
                    {
                        if (reading.Window == 0) continue;
                        var key = (reading.Pid, reading.Window);
                        bool quarantined = false;
                        if (_retired.TryGetValue(key, out var retiredState))
                        {
                            // 已结束残留弹窗若被 UU 复用为新会话的 Active 弹窗，允许解除隔离；
                            // 若仍为 Ended/Unknown，或原会话在 Active 状态下退休，则继续隔离。
                            if (retiredState == UuPopupState.Ended && reading.State == UuPopupState.Active)
                                _retired.Remove(key);
                            else
                            {
                                if (retiredState == UuPopupState.Active && reading.State == UuPopupState.Ended)
                                    _retired[key] = UuPopupState.Ended;
                                quarantined = true;
                            }
                        }

                        if (quarantined) continue;
                        if (reading.State == UuPopupState.Active) activeCandidates.Add(reading);
                        else if (reading.State == UuPopupState.Ended) endedCandidates.Add(reading);
                    }

                    if (activeCandidates.Count == 1)
                    {
                        var chosen = activeCandidates[0];
                        var key = (chosen.Pid, chosen.Window);
                        _last = key;
                        _sessionWindows[key] = UuPopupState.Active;
                        foreach (var ended in endedCandidates)
                            _sessionWindows[(ended.Pid, ended.Window)] = UuPopupState.Ended;
                        _sample = new UuPopupSample(UuPopupState.Active, chosen.Suffix, _started)
                        {
                            SizeText = chosen.Width > 0 && chosen.Height > 0 ? $"{chosen.Width}x{chosen.Height}" : null
                        };
                    }
                    else if (activeCandidates.Count > 1)
                    {
                        // 多个并发 Active 弹窗存在冲突：不归属、不出尾号，同时记录涉及窗口以便清理时全部隔离。
                        foreach (var a in activeCandidates)
                            _sessionWindows[(a.Pid, a.Window)] = UuPopupState.Active;
                        _sample = default;
                    }
                    else if (endedCandidates.Count >= 1)
                    {
                        var chosen = endedCandidates[0];
                        var key = (chosen.Pid, chosen.Window);
                        _last = key;
                        foreach (var ended in endedCandidates)
                            _sessionWindows[(ended.Pid, ended.Window)] = UuPopupState.Ended;
                        _sample = new UuPopupSample(UuPopupState.Ended, null, _started)
                        {
                            SizeText = chosen.Width > 0 && chosen.Height > 0 ? $"{chosen.Width}x{chosen.Height}" : null
                        };
                    }
                    else
                    {
                        _sample = default;
                    }
                }
            }

            if (_sample.State != UuPopupState.Unknown
                && (Stopwatch.GetElapsedTime(_sample.ObservedTicks, nowTicks) > Lifetime || !_visible(_last.Pid, _last.Window)))
                _sample = default;

            // UIA 调用本身可能阻塞。超时后丢弃结果，调用真正退出前不再排第二个任务。
            if (_pending == null && (_started == 0 || nowTicks - _started >= Stopwatch.Frequency))
            {
                _started = nowTicks;
                _deadline = new CancellationTokenSource(_timeout);
                var token = _deadline.Token;
                _pending = Task.Run<IReadOnlyList<Reading>>(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var results = _scanAll(token);
                    if (!token.IsCancellationRequested) return results;
                    return results.Select(r => r with { State = UuPopupState.Unknown, Suffix = null }).ToArray();
                }, token);
            }
            if (_pending is { IsCompleted: false } && _deadline!.IsCancellationRequested) _sample = default;
            return _sample;
        }
    }

    private void RetireWindow((int Pid, nint Window) key, UuPopupState state, bool fromDiscard = false)
    {
        if (_retired.TryGetValue(key, out var existing))
        {
            if (existing == UuPopupState.Active) return;
            // 取消中的旧扫描被置为 Unknown 时，不得把已确认的 Ended 退化覆盖为 Active。
            if (existing == UuPopupState.Ended && fromDiscard && state == UuPopupState.Unknown) return;
        }
        var mark = state == UuPopupState.Ended ? UuPopupState.Ended : UuPopupState.Active;
        _retired[key] = mark;
    }

    internal void Clear()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var (key, state) in _sessionWindows)
                RetireWindow(key, state);
            if (_last.Window != 0 && !_sessionWindows.ContainsKey(_last))
                RetireWindow(_last, UuPopupState.Active);
            _sessionWindows.Clear();
            _last = default;
            _sample = default;
            _session = null;
            _started = 0;
            if (_pending != null)
            {
                _discardPending = true;
                _deadline!.Cancel();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Clear();
            _disposed = true;
            _deadline?.Dispose();
        }
    }

    private static IReadOnlyList<Reading> ScanAll(CancellationToken ct)
    {
        var results = new List<Reading>();
        var clients = Process.GetProcessesByName("GameViewer");
        try
        {
            foreach (var client in clients)
            {
                ct.ThrowIfCancellationRequested();
                string? path = client.MainModule?.FileName;
                if (path == null || path.StartsWith(@"\\", StringComparison.Ordinal)
                    || !UuDeviceCatalog.IsTrustedBinary(path, "GameViewer.exe")) continue;
                foreach (var hwnd in UuControllerUi.EnumVisibleWindows(client.Id))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Visible(client.Id, hwnd)) continue;
                    var root = AutomationElement.FromHandle(hwnd);
                    if (root == null || root.Current.ProcessId != client.Id) continue;
                    var groups = root.FindAll(TreeScope.Descendants, new AndCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group),
                        new OrCondition(new PropertyCondition(AutomationElement.AutomationIdProperty, Middle),
                            new PropertyCondition(AutomationElement.AutomationIdProperty, Bottom))));
                    if (groups.Count == 0) continue;
                    var labels = new List<string>();
                    bool button = false;
                    foreach (AutomationElement group in groups)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (group.Current.IsOffscreen || group.Current.ProcessId != client.Id) continue;
                        bool middle = group.Current.AutomationId == Middle;
                        var children = group.FindAll(TreeScope.Descendants, new PropertyCondition(
                            AutomationElement.ControlTypeProperty, middle ? ControlType.Text : ControlType.Button));
                        foreach (AutomationElement child in children)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (child.Current.ProcessId != client.Id || child.Current.IsOffscreen || child.Current.IsPassword) continue;
                            if (middle) labels.Add(child.Current.Name);
                            else if (child.Current.IsEnabled && child.Current.Name.Trim() == "断开远控") button = true;
                        }
                    }
                    var (state, suffix) = Parse(labels, button);
                    int width = 0, height = 0;
                    if (GetWindowRect(hwnd, out var rect))
                    {
                        width = Math.Max(0, rect.Right - rect.Left);
                        height = Math.Max(0, rect.Bottom - rect.Top);
                    }
                    results.Add(new(client.Id, hwnd, state, suffix, width, height));
                }
            }
        }
        finally { foreach (var client in clients) client.Dispose(); }
        return results;
    }

    private const string VetoPattern = @"正在断开|正在结束|断开中|结束中|已取消|已关闭|是否|确定|确认|[?？]|吗$";
    private const string EndedWithContextPattern =
        @"(?:远程控制|远程连接|远控|连接)(?:已结束|已断开|失败|已停止|已终止|已退出)"
        + @"|(?:已?断开与|已?结束与|已断开|已结束|已停止|已终止|已退出|不再控制).*?(?:远程控制|远程连接|远控|连接)";
    private const string TerminalReinforcementPattern = @"^(?:已结束|已断开|已停止|已终止|已退出)$";
    private const string LooseTerminalPattern = @"已结束|已断开|断开与|结束与|失败|已停止|已终止|已退出|不再控制";

    internal static (UuPopupState State, string? Suffix) Parse(IEnumerable<string> labels, bool disconnectButton)
    {
        var normalized = new List<string>();
        foreach (var label in labels)
        {
            string text = Regex.Replace(label, @"\s+", "");
            if (text.Length > 0) normalized.Add(text);
        }
        if (normalized.Count == 0) return default;

        string joined = string.Concat(normalized);
        // 先检查单段与拼接全文的过渡/询问/确认语义，避免拆字或问句误判为 Ended。
        if (Regex.IsMatch(joined, VetoPattern) || normalized.Any(t => Regex.IsMatch(t, VetoPattern)))
            return default;

        bool active = false, ended = false, terminalWithoutContext = false, activeProgressSeen = false;
        string? suffix = null;

        bool TryParseActiveText(string text, out string? parsedSuffix)
        {
            parsedSuffix = null;
            if (!text.StartsWith("正被", StringComparison.Ordinal) || !text.EndsWith("的用户远程控制中", StringComparison.Ordinal))
                return false;
            if (text.IndexOf("正被", 2, StringComparison.Ordinal) >= 0) return false;
            var account = text[2..^"的用户远程控制中".Length];
            if (account.Length >= 2 && (account[0], account[^1]) is ('【', '】') or ('（', '）') or ('(', ')') or ('[', ']'))
                account = account[1..^1];
            if (account.Length == 0 || account.Contains('、') || account.Contains("和其他")
                || Regex.Matches(account, "手机尾号").Count > 1) return false;
            var match = Regex.Match(account, @"^手机尾号[*＊]+([0-9]{2})$");
            if (match.Success) parsedSuffix = match.Groups[1].Value;
            return true;
        }

        foreach (var text in normalized)
        {
            if (Regex.IsMatch(text, EndedWithContextPattern))
            {
                ended = true;
                continue;
            }
            if (Regex.IsMatch(text, TerminalReinforcementPattern))
            {
                // 若同组已有带上下文的结束句，允许“已结束/已断开”作为同义补充；单独出现仍需上下文。
                terminalWithoutContext = true;
                continue;
            }
            if (Regex.IsMatch(text, LooseTerminalPattern))
            {
                terminalWithoutContext = true;
                continue;
            }
            if (text.StartsWith("正被", StringComparison.Ordinal) && text.EndsWith("的用户远程控制中", StringComparison.Ordinal))
            {
                if (active || !TryParseActiveText(text, out var parsedSuffix)) return default;
                active = true;
                suffix = parsedSuffix;
                continue;
            }
            if (Regex.IsMatch(text, @"远程控制中|远程连接中|远控中"))
                activeProgressSeen = true;
        }

        bool endedFromJoined = false;
        // 支持拆分成多段 Text 子节点的完整 Active 或 Ended 文案。
        if (!active && !ended && normalized.Count is >= 2 and <= 6)
        {
            if (!terminalWithoutContext && !Regex.IsMatch(joined, LooseTerminalPattern)
                && joined.StartsWith("正被", StringComparison.Ordinal) && joined.EndsWith("的用户远程控制中", StringComparison.Ordinal))
            {
                if (!TryParseActiveText(joined, out var parsedSuffix)) return default;
                active = true;
                suffix = parsedSuffix;
            }
            else if (!activeProgressSeen && !joined.Contains("正被", StringComparison.Ordinal)
                && Regex.IsMatch(joined, EndedWithContextPattern))
            {
                ended = true;
                endedFromJoined = true;
                terminalWithoutContext = false;
            }
        }

        if (ended)
        {
            // 若同时混杂非纯同义结束词的未知失败词（或进行中/活跃文案、活断开按钮），保守返回 Unknown。
            bool onlyReinforcementTerminals = endedFromJoined || normalized
                .Where(t => !Regex.IsMatch(t, EndedWithContextPattern) && Regex.IsMatch(t, LooseTerminalPattern))
                .All(t => Regex.IsMatch(t, TerminalReinforcementPattern));
            if (active || activeProgressSeen || disconnectButton || !onlyReinforcementTerminals)
                return default;
            return (UuPopupState.Ended, null);
        }

        if (terminalWithoutContext) return default;
        return active && disconnectButton ? (UuPopupState.Active, suffix) : default;
    }

    private static bool Owned(int pid, nint hwnd) => GetWindowThreadProcessId(hwnd, out uint owner) != 0 && owner == pid;

    private static bool Visible(int pid, nint hwnd) =>
        Owned(pid, hwnd) && IsWindowVisible(hwnd) && !IsIconic(hwnd) && MonitorFromWindow(hwnd, 0) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out RECT rect);
}
