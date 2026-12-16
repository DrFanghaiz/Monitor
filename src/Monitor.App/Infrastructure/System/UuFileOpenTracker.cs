using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using Serilog;
using Serilog.Events;

namespace Monitor.App.Infrastructure.System;

internal enum UuFileCorrelationStatus { None, Pending, Unique, Conflict, Incomplete, Provisional }
internal readonly record struct UuFileCorrelationResult(UuFileCorrelationStatus Status, string? DeviceId, long ReadyTicks = 0);

internal sealed record UuFileOpen(long Ticks, string Id, int? Status, int ProcessId = 0)
{
    public int? Status { get; set; } = Status;
    public long CompletedTicks { get; set; } = Ticks;
}

internal sealed class UuFileOpenCorrelator(long frequency)
{
    private const int NameNotFound = unchecked((int)0xC0000034);
    private readonly List<UuFileOpen> _opens = new();
    private long _previousCutoff = long.MinValue;
    private long _discardedThrough = long.MinValue;
    private long _windowStart, _windowEnd;
    private bool _active, _decidedOnClose;
    private UuFileCorrelationResult _latched;
    public long SessionStartTicks { get; private set; }
    public bool HasDecision { get; private set; }
    public long PreviousCutoffTicks => _previousCutoff;

    public string? FindFreshCompletedOpen(long fromExclusiveTicks, long toInclusiveTicks)
    {
        long bound = Math.Max(fromExclusiveTicks, _previousCutoff);
        return _opens
            .Where(e => e.Ticks > bound && e.Ticks <= toInclusiveTicks && e.Status == 0 && e.CompletedTicks <= toInclusiveTicks)
            .OrderByDescending(e => e.Ticks)
            .Select(e => e.Id)
            .FirstOrDefault();
    }

    public string RecordOpen(string deviceId, long timestampTicks) => RecordOpen(new(timestampTicks, deviceId, 0));

    public string RecordOpen(UuFileOpen open)
    {
        long timestampTicks = open.Ticks;
        long retainFrom = timestampTicks - 120 * frequency;
        if (_active && !HasDecision) retainFrom = Math.Min(retainFrom, _windowStart);
        _opens.RemoveAll(e => e.Ticks < retainFrom);
        _opens.RemoveAll(e => e.Status < 0 && e.Status != NameNotFound);
        if (_opens.Count >= 512)
        {
            _discardedThrough = Math.Max(_discardedThrough, _opens[0].Ticks);
            _opens.RemoveAt(0);
        }
        _opens.Add(open);
        if (timestampTicks <= _previousCutoff) return "before-cutoff";
        if (!_active) return "buffered";
        if (timestampTicks <= _windowStart) return "before-window";
        if (timestampTicks > _windowEnd) return "after-window";
        return HasDecision ? "after-decision" : "in-window";
    }

    public long? FindHandoff(long nowTicks, string currentId)
    {
        if (!_active || !HasDecision) return null;
        return _opens.Where(open => open.Ticks > _windowEnd && open.Ticks <= nowTicks
                && !string.Equals(currentId, open.Id, StringComparison.OrdinalIgnoreCase)
                && (open.Status == 0 || (open.Status is null or > 0 && nowTicks - open.Ticks >= 2 * frequency)))
            .Select(open => (long?)open.Ticks).Min();
    }

    public void Complete(UuFileOpen open, int status, long? completionTicks = null)
    {
        open.Status = status;
        open.CompletedTicks = completionTicks ?? open.Ticks;
        if (_active && HasDecision && !_decidedOnClose && _latched.Status != UuFileCorrelationStatus.Unique
            && open.Ticks > _windowStart && open.Ticks <= _windowEnd + 2 * frequency && _opens.Contains(open))
            HasDecision = false;
    }

    public bool IsPending(long nowTicks) => _active && !HasDecision && nowTicks < _windowEnd + 2 * frequency;

    public bool HasWindowConflict(long nowTicks) => _active
        && Candidates(_windowStart, Math.Min(nowTicks, _windowEnd + 2 * frequency)).Length > 1;

    public UuFileCorrelationResult InspectProvisional(long nowTicks)
    {
        if (!IsPending(nowTicks)) return default;
        var candidates = Candidates(_windowStart, nowTicks);
        if (candidates.Length > 1) return new(UuFileCorrelationStatus.Conflict, null);
        if (candidates.Length == 1 && _discardedThrough <= _windowStart
            && candidates[0].Where(e => e.Status == 0 && e.CompletedTicks <= nowTicks)
                .Select(e => (long?)e.CompletedTicks).Min() is long completed)
            return new(UuFileCorrelationStatus.Provisional, candidates[0].Key, completed + 600 * frequency / 1000);
        return new(UuFileCorrelationStatus.Pending, null);
    }

    public long? NextCheckTicks(long nowTicks)
    {
        if (!_active || HasDecision) return null;
        var preview = InspectProvisional(nowTicks);
        var deadline = _windowEnd + 2 * frequency;
        return preview.ReadyTicks > nowTicks ? Math.Min(deadline, preview.ReadyTicks) : deadline;
    }

    public bool ShouldWake(UuFileOpen open) => _active && open.Ticks > _windowStart
        && (open.Status.HasValue || (!HasDecision && _opens.Any(other => other.Ticks > _windowStart
            && other.Status is null or >= 0 && !string.Equals(other.Id, open.Id, StringComparison.OrdinalIgnoreCase))));

    public void BeginSession(long sessionStartTicks, bool handoff = false)
    {
        SessionStartTicks = sessionStartTicks;
        _windowStart = Math.Max(handoff ? sessionStartTicks - 1 : sessionStartTicks - 15 * frequency, _previousCutoff);
        _windowEnd = sessionStartTicks + 10 * frequency;
        _active = true;
        HasDecision = _decidedOnClose = false;
        _latched = default;
        Log.Information("UU file window: startQpc={StartQpc} fromExclusiveQpc={FromQpc} toInclusiveQpc={ToQpc} previousCutoffQpc={CutoffQpc}",
            SessionStartTicks, _windowStart, _windowEnd, _previousCutoff == long.MinValue ? null : (long?)_previousCutoff);
    }

    public UuFileCorrelationResult Evaluate(long nowTicks, long? cutoffTicks = null)
    {
        if (!_active) return default;
        if (HasDecision && _latched.Status != UuFileCorrelationStatus.None)
            return cutoffTicks.HasValue && !_decidedOnClose ? default : _latched;

        // Allow two seconds for live ETW delivery.
        if (!cutoffTicks.HasValue && nowTicks < _windowEnd + 2 * frequency)
            return new(UuFileCorrelationStatus.Pending, null);

        long cutoff = Math.Min(nowTicks, cutoffTicks ?? nowTicks);
        var (_, to, guardTo) = CloseRange(cutoff);
        if (TryLateCreation(_windowStart, to, guardTo) is { } lateId)
        {
            HasDecision = true;
            _decidedOnClose = cutoffTicks.HasValue;
            _latched = new(UuFileCorrelationStatus.Unique, lateId);
            Log.Information("UU late device creation: startQpc={StartQpc} decisionQpc={DecisionQpc} cutoffQpc={CutoffQpc} deviceToken={DeviceToken}",
                SessionStartTicks, nowTicks, cutoffTicks, UuFileOpenTracker.MaskDeviceId(lateId));
            return _latched;
        }
        if (HasDecision) return _latched;
        _windowEnd = to;
        var candidates = Candidates(_windowStart, _windowEnd);
        // 缓冲期的新设备只能否决单人归属；唯一设备仍取自原来的 10 秒事件窗口。
        var competing = guardTo > to ? Candidates(_windowStart, guardTo) : candidates;
        HasDecision = true;
        _decidedOnClose = cutoffTicks.HasValue;
        _latched = candidates.Length switch
        {
            _ when competing.Length > 1 => new(UuFileCorrelationStatus.Conflict, null),
            _ when _discardedThrough > _windowStart => new(UuFileCorrelationStatus.Incomplete, null),
            1 when candidates[0].Any(e => e.Status == 0) => new(UuFileCorrelationStatus.Unique, candidates[0].Key),
            1 => new(UuFileCorrelationStatus.Incomplete, null),
            _ => default
        };
        Log.Information("UU file decision: startQpc={StartQpc} decisionQpc={DecisionQpc} fromExclusiveQpc={FromQpc} toInclusiveQpc={ToQpc} closeCutoffQpc={CutoffQpc} result={Result} distinctIds={DistinctIds} candidates={Candidates} beforeWindow={BeforeWindow} afterWindow={AfterWindow} discardedThroughQpc={DiscardedThroughQpc}",
            SessionStartTicks, nowTicks, _windowStart, _windowEnd, cutoffTicks, _latched.Status, competing.Length,
            string.Join(",", competing.Take(8).Select(group =>
                $"{UuFileOpenTracker.MaskDeviceId(group.Key)}:{group.Count(e => e.Status == 0)}ok/{group.Count(e => e.Status != 0)}unverified")),
            _opens.Count(e => e.Ticks <= _windowStart), _opens.Count(e => e.Ticks > _windowEnd),
            _discardedThrough == long.MinValue ? null : (long?)_discardedThrough);
        return _latched;
    }

    public (long From, long To, long GuardTo) CloseRange(long cutoff)
    {
        long to = Math.Min(_windowEnd, cutoff);
        // 1395 在第 57 秒首次创建。仅对初始缺失且未识别的设备保留有限的同 ID 补证期。
        bool missing = _opens.Any(e => e.Ticks > _windowStart && e.Ticks <= to && e.Status == NameNotFound)
            && !_opens.Any(e => e.Ticks > _windowStart && e.Ticks <= to && e.Status is null or >= 0);
        long guard = missing ? SessionStartTicks + 90 * frequency : _windowEnd + 2 * frequency;
        return (_windowStart, to, Math.Min(guard, cutoff));
    }

    private string? TryLateCreation(long from, long to, long guardTo)
    {
        if (guardTo <= to || _discardedThrough > from) return null;
        var missing = _opens.FirstOrDefault(e => e.Ticks > from && e.Ticks <= to && e.Status == NameNotFound);
        if (missing == null) return null;
        bool created = false;
        foreach (var open in _opens)
        {
            if (open.Ticks <= from || open.Ticks > guardTo) continue;
            if (open.ProcessId != missing.ProcessId || !string.Equals(open.Id, missing.Id, StringComparison.OrdinalIgnoreCase))
                return null;
            if (open.Ticks <= to && open.Status is null or >= 0) return null;
            if (open.Ticks > missing.CompletedTicks && open.Status == 0) created = true;
        }
        return created ? missing.Id : null;
    }

    public string? ReadClosedDevice(long from, long to, long guardTo)
    {
        var candidates = Candidates(from, to);
        if (candidates.Length == 0) return TryLateCreation(from, to, guardTo);
        return _discardedThrough <= from && candidates.Length == 1 && candidates[0].Any(e => e.Status == 0)
            && (guardTo == to || Candidates(from, guardTo).Length == 1)
            ? candidates[0].Key : null;
    }

    private IGrouping<string, UuFileOpen>[] Candidates(long from, long to) =>
        _opens.Where(e => e.Ticks > from && e.Ticks <= to && e.Status is null or >= 0)
            .GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToArray();

    public void EndSession(long cutoffTicks)
    {
        _previousCutoff = Math.Max(_previousCutoff, cutoffTicks);
        _active = false;
        _latched = default;
    }

    public void ClearOpens()
    {
        if (_opens.Count > 0) _discardedThrough = Math.Max(_discardedThrough, _opens.Max(e => e.Ticks));
        _opens.Clear();
    }
}

internal sealed class UuFileOpenTracker : IDisposable
{
    private static readonly Guid FileProvider = new("edd08927-9cc4-4e65-b970-c2560fb5c289");
    private const string ServerSuffix = @"\config\server\";
    private readonly object _gate = new();
    private readonly Dictionary<int, string?> _expectedSuffixes = new();
    private readonly Dictionary<ulong, UuFileOpen> _pendingOpens = new();
    private readonly UuFileOpenCorrelator _correlator = new(Stopwatch.Frequency);
    private TraceEventSession? _session;
    private Task? _reader;
    private long _retryAt;
    private bool _unavailable, _disposed;
    private long _providerEvents, _creates, _pidMatches, _unreadable, _otherDirectory, _pathRejected, _candidateEvents;
    private string? _lastUiRejection;
    public event Action? CandidateArrived;

    public bool IsUnavailable { get { lock (_gate) return _unavailable; } }
    public bool HasUiRejection { get { lock (_gate) return _lastUiRejection != null; } }

    public static string? MaskDeviceId(string? id) => string.IsNullOrEmpty(id) ? null
        : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToUpperInvariant())).AsSpan(0, 8));

    public static string? TryExtractDeviceId(string path, string? expectedSuffix = null) =>
        MatchPath(path, expectedSuffix).Id;

    private static (string? Id, string? FileName, string Reason) MatchPath(string path, string? expectedSuffix)
    {
        path = path.Replace('/', '\\');
        int fileStart = path.LastIndexOf('\\') + 1;
        var directory = path.AsSpan(0, fileStart);
        if (!directory.EndsWith(ServerSuffix, StringComparison.OrdinalIgnoreCase))
            return (null, null, "other-directory");
        var fileName = path[fileStart..];
        if (expectedSuffix != null && !directory.EndsWith(expectedSuffix.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase))
            return (null, fileName, "outside-installation");
        if (!fileName.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            return (null, fileName, "non-ini");
        var id = fileName[..^4];
        if (id.StartsWith("plugins_setting_", StringComparison.OrdinalIgnoreCase))
            return (null, fileName, "plugin-settings");
        return id is "" or "." or ".." || id.StartsWith('~') ||
            id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '、' or ':')
            ? (null, fileName, "invalid-id") : (id, fileName, "matched");
    }

    public long? FindHandoff(long ticks, string currentId)
    {
        lock (_gate) return _correlator.FindHandoff(ticks, currentId);
    }

    public (long From, long To, long GuardTo) CloseRange(long cutoff)
    {
        lock (_gate) return _correlator.CloseRange(cutoff);
    }

    public string? ReadClosedDevice(long from, long to, long guardTo)
    {
        lock (_gate) return _correlator.ReadClosedDevice(from, to, guardTo);
    }

    public void BeginSession(long ticks, bool handoff = false)
    {
        lock (_gate)
        {
            _lastUiRejection = null;
            _correlator.BeginSession(ticks, handoff);
            LogCapture("begin", ticks);
        }
    }

    public void EndSession(long ticks)
    {
        lock (_gate)
        {
            LogCapture("end", ticks);
            _correlator.EndSession(ticks);
        }
    }

    public UuFileCorrelationResult Evaluate(long ticks, long? cutoffTicks = null)
    {
        lock (_gate)
        {
            bool decided = _correlator.HasDecision;
            var result = _correlator.Evaluate(ticks, cutoffTicks);
            if (!decided && _correlator.HasDecision) LogCapture("decision", ticks);
            return result;
        }
    }

    public UuFileCorrelationResult InspectProvisional(long ticks)
    {
        lock (_gate) return _correlator.InspectProvisional(ticks);
    }

    public long? NextCheckTicks(long ticks)
    {
        lock (_gate) return _correlator.NextCheckTicks(ticks);
    }

    public bool IsPending(long ticks)
    {
        lock (_gate) return _correlator.IsPending(ticks);
    }

    public bool HasWindowConflict(long ticks)
    {
        lock (_gate) return _correlator.HasWindowConflict(ticks);
    }

    public long PreviousCutoffTicks
    {
        get { lock (_gate) return _correlator.PreviousCutoffTicks; }
    }

    public string? FindFreshCompletedOpen(long fromExclusiveTicks, long toInclusiveTicks)
    {
        lock (_gate) return _correlator.FindFreshCompletedOpen(fromExclusiveTicks, toInclusiveTicks);
    }

    public void LogUiRejection(string reason, string? fileId = null, string? uiId = null)
    {
        lock (_gate)
        {
            if (_lastUiRejection == reason) return;
            _lastUiRejection = reason;
            Log.Information("UU identity UI rejected: startQpc={StartQpc} reason={Reason} fileToken={FileToken} uiToken={UiToken}",
                _correlator.SessionStartTicks, reason, MaskDeviceId(fileId), MaskDeviceId(uiId));
        }
    }

    private void LogCapture(string phase, long ticks)
    {
        Log.Information("UU file capture: phase={Phase} startQpc={StartQpc} sampleQpc={SampleQpc} reader={Reader} targetPids={TargetPids} providerEvents={ProviderEvents} creates={Creates} pidMatches={PidMatches} unreadable={Unreadable} otherDirectory={OtherDirectory} pathRejected={PathRejected} candidateEvents={CandidateEvents}",
            phase, _correlator.SessionStartTicks, ticks, _session != null ? "ready" : _unavailable ? "unavailable" : _reader != null ? "starting" : "stopped",
            string.Join(",", _expectedSuffixes.Keys), _providerEvents, _creates, _pidMatches, _unreadable, _otherDirectory, _pathRejected, _candidateEvents);
    }

    public void ObservePids(int[] pids)
    {
        if (pids.Length == 0)
        {
            Stop();
            return;
        }

        lock (_gate)
        {
            if (_disposed) return;
            bool changed = false;
            foreach (int pid in _expectedSuffixes.Keys.Except(pids).ToArray())
                changed |= _expectedSuffixes.Remove(pid);
            foreach (int pid in pids)
                if (!_expectedSuffixes.ContainsKey(pid))
                {
                    _expectedSuffixes.Add(pid, ReadExpectedSuffix(pid));
                    changed = true;
                }
            if (changed)
                Log.Information("UU file targets: pids={TargetPids} installScopedPids={ScopedPids}",
                    string.Join(",", _expectedSuffixes.Keys),
                    string.Join(",", _expectedSuffixes.Where(p => p.Value != null).Select(p => p.Key)));
            EnsureReader(Stopwatch.GetTimestamp());
        }
    }

    private static string? ReadExpectedSuffix(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var directory = Path.GetDirectoryName(process.MainModule?.FileName);
            if (directory == null || directory.Length < 3 || directory[1] != ':') return null;
            if (Path.GetFileName(directory).Equals("bin", StringComparison.OrdinalIgnoreCase))
                directory = Path.GetDirectoryName(directory)!;
            return Directory.Exists(Path.Combine(directory, "config", "server"))
                ? directory[2..].TrimEnd('\\') + ServerSuffix
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    // 持有 _gate，等待上一个读线程释放 ETW 后再启动。
    private void EnsureReader(long now)
    {
        if (_disposed || _reader is { IsCompleted: false } || _expectedSuffixes.Count == 0 || now < _retryAt) return;
        _reader = Task.Factory.StartNew(ReadEvents, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void ReadEvents()
    {
        TraceEventSession? session = null;
        bool retry = false;
        try
        {
            using var current = Process.GetCurrentProcess();
            lock (_gate)
            {
                if (_disposed || _expectedSuffixes.Count == 0) return;
                var trace = new TraceEventSession($"Sentinel-UU-File-{current.SessionId}") { BufferSizeMB = 8 };
                session = _session = trace;
                trace.EnableProvider(FileProvider, TraceEventLevel.Informational, 0xC0UL);
                trace.Source.AllEvents += data => Record(trace, data);
                _unavailable = false;
                Log.Information("UU file trace ready: name={TraceName} provider={Provider} eventIds=12,24 keyword=0xC0 utc={Utc:O} qpc={Qpc} frequency={Frequency}",
                    trace.SessionName, FileProvider, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), Stopwatch.Frequency);
            }
            session.Source.Process();
            lock (_gate)
            {
                if (_session == session)
                {
                    retry = true;
                    Log.Warning("UU file tracing stopped unexpectedly");
                }
            }
        }
        catch (Exception ex)
        {
            retry = true;
            Log.Warning(ex, "UU file tracing unavailable");
        }
        finally
        {
            try { session?.Dispose(); }
            catch (Exception ex)
            {
                retry = true;
                Log.Warning(ex, "Could not dispose the UU file trace session");
            }
            lock (_gate)
            {
                long now = Stopwatch.GetTimestamp();
                if (_session == session) _session = null;
                if (retry && _expectedSuffixes.Count > 0)
                {
                    _unavailable = true;
                    _retryAt = now + 30 * Stopwatch.Frequency;
                    _pendingOpens.Clear();
                    _correlator.ClearOpens();
                }
                _reader = null;
                EnsureReader(now);
            }
        }
    }

    private void Record(TraceEventSession session, TraceEvent data)
    {
        if (data.ProviderGuid != FileProvider) return;
        bool wake;
        lock (_gate)
        {
            if (_session != session) return;
            _providerEvents++;
            int eventId = (int)data.ID;
            if (eventId is not (12 or 24)) return;
            ulong request = ReadRequest(data.DataStart, data.EventDataLength, data.PointerSize);
#pragma warning disable CS0618
            long eventTicks = data.TimeStampQPC;
#pragma warning restore CS0618
            if (eventId == 24)
            {
                wake = _pendingOpens.ContainsKey(request)
                    && ReadCompletionStatus(data.DataStart, data.EventDataLength, data.Version, data.PointerSize) is int status
                    && RecordCompletion(request, eventTicks, status);
            }
            else
            {
                bool inspectPath = _expectedSuffixes.ContainsKey(data.ProcessID) || Log.IsEnabled(LogEventLevel.Debug);
                var path = inspectPath ? ReadOpenPath(data.DataStart, data.EventDataLength, data.Version, data.PointerSize) : null;
                wake = RecordCreate(data.ProcessID, data.ThreadID, data.Version, data.PointerSize, path, eventTicks, Stopwatch.GetTimestamp(), request);
            }
        }
        if (wake) CandidateArrived?.Invoke();
    }

    private bool RecordCreate(int pid, int tid, int version, int pointerSize, string? path, long eventTicks, long receiptTicks, ulong request)
    {
        // An IRP may be reused. A later Create cannot complete an earlier request.
        if (_pendingOpens.TryGetValue(request, out var pending) && eventTicks < pending.Ticks) return false;
        _pendingOpens.Remove(request);
        _creates++;
        bool target = _expectedSuffixes.TryGetValue(pid, out var expectedSuffix);
        if (target) _pidMatches++;
        if (string.IsNullOrEmpty(path))
        {
            if (target)
            {
                _unreadable++;
                Log.Debug("UU file create: pid={Pid} tid={Tid} version={Version} pointerSize={PointerSize} eventQpc={EventQpc} receiptQpc={ReceiptQpc} outcome=unreadable-payload",
                    pid, tid, version, pointerSize, eventTicks, receiptTicks);
            }
            return false;
        }

        var (id, fileName, pathMatch) = MatchPath(path, expectedSuffix);
        if (fileName == null)
        {
            if (target) _otherDirectory++;
            return false;
        }

        bool wake = false;
        string outcome = "pid-mismatch";
        if (target)
        {
            if (id == null) { _pathRejected++; outcome = pathMatch; }
            else if (eventTicks <= 0) { outcome = "missing-event-qpc"; }
            else
            {
                _candidateEvents++;
                var open = new UuFileOpen(eventTicks, id, null, pid);
                outcome = _correlator.RecordOpen(open);
                wake = _correlator.ShouldWake(open);
                if (request != 0)
                {
                    if (_pendingOpens.Count >= 512) _pendingOpens.Remove(_pendingOpens.Keys.First());
                    _pendingOpens.Add(request, open);
                }
            }
        }

        const string message = "UU file create: pid={Pid} tid={Tid} version={Version} pointerSize={PointerSize} eventQpc={EventQpc} receiptQpc={ReceiptQpc} targetPid={TargetPid} path={PathMatch} fileNameLength={FileNameLength} token={Token} outcome={Outcome}";
        var token = MaskDeviceId(fileName.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) ? fileName[..^4] : fileName);
        if (target)
            Log.Information(message, pid, tid, version, pointerSize, eventTicks, receiptTicks, target, pathMatch, fileName.Length, token, outcome);
        else
            Log.Debug(message, pid, tid, version, pointerSize, eventTicks, receiptTicks, target, pathMatch, fileName.Length, token, outcome);
        return wake;
    }

    private bool RecordCompletion(ulong request, long ticks, int status)
    {
        if (!_pendingOpens.TryGetValue(request, out var open) || ticks < open.Ticks) return false;
        _pendingOpens.Remove(request);
        _correlator.Complete(open, status, ticks);
        Log.Information("UU file completion: token={Token} createQpc={CreateQpc} completionQpc={CompletionQpc} status=0x{Status:X8}",
            MaskDeviceId(open.Id), open.Ticks, ticks, status);
        return _correlator.ShouldWake(open);
    }

    internal static ulong ReadRequest(IntPtr payload, int length, int pointerSize) => (pointerSize, length) switch
    {
        (8, >= 8) => unchecked((ulong)Marshal.ReadInt64(payload)),
        (4, >= 4) => unchecked((uint)Marshal.ReadInt32(payload)),
        _ => 0
    };

    internal static int? ReadCompletionStatus(IntPtr payload, int length, int version, int pointerSize)
    {
        // OperationEnd v0: Irp, ExtraInformation, Status.
        int offset = 2 * pointerSize;
        return version == 0 && pointerSize is 4 or 8 && length >= offset + 4
            ? Marshal.ReadInt32(payload, offset) : null;
    }

    internal static string? ReadOpenPath(IntPtr payload, int length, int version, int pointerSize)
    {
        // Kernel-File Create: fixed fields precede OpenPath. v0 has a pointer-sized
        // issuing thread field, v1 has a UInt32. PointerSize describes the event header.
        int offset = version switch
        {
            0 => 24 + 3 * (pointerSize - 4),
            1 => 24 + 2 * (pointerSize - 4),
            _ => length
        };
        for (int end = offset; end + 2 <= length; end += 2)
            if (Marshal.ReadInt16(payload, end) == 0)
                return Marshal.PtrToStringUni(payload + offset, (end - offset) / 2);
        return null;
    }

    public void Stop()
    {
        TraceEventSession? session;
        lock (_gate)
        {
            _expectedSuffixes.Clear();
            _pendingOpens.Clear();
            _correlator.ClearOpens();
            _unavailable = false;
            _retryAt = 0;
            session = _session;
            _session = null;
        }
        if (session == null) return;
        try
        {
            if (!session.Stop(noThrow: true)) Log.Warning("Could not stop the UU file trace session");
        }
        catch (Exception ex) { Log.Warning(ex, "Could not stop the UU file trace session"); }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Stop();
    }
}
