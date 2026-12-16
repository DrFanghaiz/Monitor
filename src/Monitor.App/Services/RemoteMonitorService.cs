using System.Diagnostics;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.System;
using Monitor.App.Models;
using Monitor.App.Repositories;
using Serilog;

namespace Monitor.App.Services;

public class RemoteMonitorService : IDisposable
{
    private readonly ProcessDetector _detector;
    private readonly UuNetworkActivity _uuTraffic = new();
    private readonly UuControlPopup _uuPopup = new();
    private UuPopupSample _popup;
    private long _popupExpires;
    private bool _popupDeferred;
    private readonly UuFileOpenTracker _uuFileTracker = new();
    private readonly UuDeviceCatalog _uuCatalog = new();
    private (int SessionId, string DeviceId, Task<UuDeviceProfile?> Lookup)? _profileRequest;
    private string? _peerPlatform;
    private readonly SunloginPopupWatcher _sunloginPopups = new();
    private readonly PeerIdentityResolver _peerResolver;
    private readonly IRemoteSessionRepository _repo;
    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private bool _disposed;

    private string? _remoteType;
    private DateTime _remoteStartTime;
    private long? _lastSampleTick;
    private DateTimeOffset? _lastSuccessfulSampleAt;
    private int? _activeSessionId;
    private DateTime _lastTouchUtc = DateTime.MinValue;
    private readonly object _lock = new();

    private DetectionResult? _lastDetection;
    private bool _detectorHealthy = true;
    private bool _detectionDisabled = false;
    private bool _hasSuccessfulDetection = false;
    private string? _lastError;

    // Phase 3: 2 consecutive misses before ending session
    private int _consecutiveMisses = 0;
    private (long Ticks, DateTimeOffset At)? _firstMiss;
    private DateTimeOffset? _lastOnlineAt;
    private UuFlow? _uuFlow;
    private long? _lastPairEnd;
    private long? _pendingUdpSecond;
    private long _decisionTicks;
    private string? _uuEvidence;
    private DateTimeOffset? _lastStrongSignalAt;
    private DateTimeOffset? _lastSustainedActivityAt;
    private readonly List<(int Id, string Type, string Tool, long From, long To, long GuardTo, long Ready)> _closedIdentity = new();
    // 保留采集窗口，直到会话结束。数据库插入失败后，重试仍用同一批证据。
    private (string RemoteType, bool HasUu, bool HasSunlogin)? _identitySession;
    private long _identitySessionStartTicks;
    private DetectionResult? _lastPositiveDetection;
    private string? _lastOperatorName;

    // Phase 4: 身份自动识别
    private string? _peerDeviceId;
    private string? _peerDeviceName;
    private string? _peerIp;
    /// <summary>身份识别置信度 0–1（1=本地配置/界面直读，0.4–0.8=指纹推断待确认）。</summary>
    private double _peerConfidence;
    private string? _peerSource;
    private string? _operatorSource;
    private List<PeerCandidate> _peerCandidates = new();
    // 身份暂缺时保留分段锚点，但不能把它当成当前可绑定的候选。
    private (string Tool, string DeviceId, string? DeviceName)? _confirmedPeer;
    private bool _identityNeedsPersistence;
    private PeerCandidate? _provisionalPeer;
    private string? _provisionalOperatorName;
    private bool _identityPending;
    private bool _identityConflict;
    private bool _startupUuChecked;
    private UuRestartIdentity? _startupUuIdentity;
    private UuRestartIdentity? _exitUuIdentity;
    private UuConnectionObservation? _initialUuConnection;

    private sealed class PendingUuCandidate
    {
        public DateTimeOffset FirstDetectedAt { get; init; }
        public long FirstDetectedTicks { get; init; }
        public long FileOpenFromExclusiveTicks { get; init; }
        public UuFlow? Flow { get; init; }
        public long InitialStreakEndSecond { get; init; }
        public long LastStreakEndSecond { get; set; }
        public long LatestTrafficSecond { get; set; }
        public int PollCount { get; set; }
        public long? StreakStartSecond { get; set; }
    }
    private PendingUuCandidate? _pendingUu;

    public RemoteMonitorService(AppSettings settings, IRemoteSessionRepository repo)
    {
        _settings = settings;
        _repo = repo;
        _detector = new ProcessDetector(pids =>
        {
            _uuFileTracker.ObservePids(pids);
            UuFlow? currentFlow;
            lock (_lock) currentFlow = _uuFlow;
            return _uuTraffic.ObserveSnapshot(pids, currentFlow);
        }, TodeskInboundProbe.ProbeSessionWorker);
        _peerResolver = new PeerIdentityResolver(_uuFileTracker, _sunloginPopups);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (_disposed) return;
            await StartCoreAsync(ct);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private Task StartCoreAsync(CancellationToken ct)
    {
        // Phase 4C: always clean up stale sessions first, even if detection is disabled
        if (!CleanupStaleSessions())
        {
            Log.Error("RemoteMonitorService startup aborted: stale session cleanup failed");
            lock (_lock)
            {
                _detectorHealthy = false;
                _lastError = "远程会话启动清理失败";
            }
            return Task.CompletedTask;
        }

        if (!_settings.RemoteMonitorEnabled)
        {
            Log.Information("RemoteMonitorService not started (disabled in config)");
            lock (_lock) _detectionDisabled = true;
            return Task.CompletedTask;
        }

        if (_monitorTask is { IsCompleted: false })
            return Task.CompletedTask;

        Log.Information("RemoteMonitorService started");
        lock (_lock)
        {
            _detectionDisabled = false;
            _detectorHealthy = true;
            _lastError = null;
        }
        _monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _monitorCts.Token;
        _monitorTask = Task.Run(() => MonitorLoopAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            await StopCoreAsync(ct);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        var cts = _monitorCts;
        var task = _monitorTask;
        _monitorCts = null;
        _monitorTask = null;
        if (cts == null && task == null)
            return;

        try
        {
            if (cts != null)
            {
                try { await cts.CancelAsync(); } catch (ObjectDisposedException) { }
            }
            if (task != null)
                await task.WaitAsync(ct);
        }
        finally
        {
            try { cts?.Dispose(); } catch { }
        }
    }

    public void SetUuLocalDeviceName(string? name)
    {
        lock (_lock)
        {
            _settings.UuLocalDeviceName = (name ?? "").Trim();
            _settings.Save();
        }
    }

    public async Task SetEnabledAsync(bool enabled)
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_disposed) return;
            var prev = _settings.RemoteMonitorEnabled;
            _settings.RemoteMonitorEnabled = enabled;
            try
            {
                _settings.Save();
            }
            catch
            {
                _settings.RemoteMonitorEnabled = prev;
                throw;
            }

            if (enabled)
            {
                await StopCoreAsync(CancellationToken.None);
                lock (_lock)
                {
                    _hasSuccessfulDetection = false;
                    _detectionDisabled = false;
                    _detectorHealthy = true;
                    _lastError = null;
                }
                await StartCoreAsync(CancellationToken.None);
                return;
            }

            await StopCoreAsync(CancellationToken.None);
            int? sessionToEnd;
            lock (_lock)
            {
                sessionToEnd = _activeSessionId;
                long nowTicks = Stopwatch.GetTimestamp();
                CancelPendingUu("monitor_disabled", nowTicks);
                EndIdentitySession(nowTicks);
                ClearActiveSession();
                _detectionDisabled = true;
                _detectorHealthy = true;
                _lastError = null;
            }
            if (sessionToEnd.HasValue)
            {
                try
                {
                    _repo.EndRemoteSession(sessionToEnd.Value, endReason: "monitor_disabled");
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed to close active remote session {Id} while disabling monitor", sessionToEnd.Value);
                    lock (_lock)
                    {
                        _detectorHealthy = false;
                        _lastError = $"关闭远控会话记录失败: {ex.Message}";
                    }
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        using var wakeup = new SemaphoreSlim(0, 1);
        var wakeupGate = new object();
        bool listening = true;
        void WakeForCandidate()
        {
            lock (wakeupGate)
                if (listening && wakeup.CurrentCount == 0) wakeup.Release();
        }
        _uuFileTracker.CandidateArrived += WakeForCandidate;
        try
        {
            long interval = Math.Max(1, _settings.RemoteMonitorInterval) * Stopwatch.Frequency;
            long spacing = 150 * Stopwatch.Frequency / 1000;
            long nextPoll = Stopwatch.GetTimestamp();
            do
            {
                long started = Stopwatch.GetTimestamp();
                bool identityWake = started < nextPoll;
                if (!identityWake) nextPoll = started + interval;
                try { CheckAndUpdate(identityWake); }
                catch (Exception ex)
                {
                    Log.Error(ex, "RemoteMonitorService tick failed");
                    lock (_lock)
                    {
                        _detectorHealthy = false;
                        _lastError = ex.Message;
                    }
                }
                long now = Stopwatch.GetTimestamp();
                long next = nextPoll;
                lock (_lock)
                    if (_detectorHealthy && _lastDetection?.IsDetected == true
                        && _uuFileTracker.NextCheckTicks(started) is long due && due > started)
                        next = Math.Min(next, due);
                var waitMs = Math.Clamp(Math.Ceiling(Stopwatch.GetElapsedTime(now, next).TotalMilliseconds), 0, int.MaxValue);
                await wakeup.WaitAsync((int)waitMs, ct);
                now = Stopwatch.GetTimestamp();
                long earliest = started + spacing;
                if (now < earliest) await Task.Delay(Stopwatch.GetElapsedTime(now, earliest), ct);
            }
            while (!ct.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _uuFileTracker.CandidateArrived -= WakeForCandidate;
            lock (wakeupGate) listening = false;
            _uuTraffic.Stop();
            _uuFileTracker.Stop();
            _sunloginPopups.Stop();
        }
    }

    private bool CleanupStaleSessions()
    {
        try
        {
            var active = _repo.GetActiveRemoteSessions();
            if (active.Count > 0)
            {
                Log.Information("Cleaning up {Count} stale active remote session(s) from previous run",
                    active.Count);
                _repo.EndAllActiveRemoteSessions("app_restarted");
            }

            lock (_lock)
            {
                long nowTicks = Stopwatch.GetTimestamp();
                CancelPendingUu("startup_cleanup", nowTicks);
                EndIdentitySession(nowTicks);
                ClearActiveSession();
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to clean up stale active remote sessions");
            return false;
        }
    }

    private void EndIdentitySession(long cutoffTicks)
    {
        if (_identitySession is not { } session) return;
        if (session.HasUu) _uuFileTracker.EndSession(cutoffTicks);
        if (session.HasSunlogin) _sunloginPopups.EndSession(cutoffTicks);
        _identitySession = null;
    }

    private void ClearActiveSession()
    {
        ClearPopup();
        _startupUuIdentity = _exitUuIdentity = null;
        _initialUuConnection = null;
        _remoteType = null;
        _activeSessionId = null;
        _lastPositiveDetection = null;
        _lastOperatorName = null;
        _consecutiveMisses = 0;
        _firstMiss = null;
        _lastOnlineAt = null;
        _uuFlow = null;
        _lastPairEnd = _pendingUdpSecond = null;
        _uuEvidence = null;
        _lastStrongSignalAt = _lastSustainedActivityAt = null;
        _peerDeviceId = null;
        _peerDeviceName = null;
        _peerPlatform = null;
        _profileRequest = null;
        _peerIp = null;
        _peerConfidence = 0;
        _peerSource = null;
        _operatorSource = null;
        _peerCandidates = new();
        _confirmedPeer = null;
        _identityNeedsPersistence = false;
        _provisionalPeer = null;
        _provisionalOperatorName = null;
        _identityPending = _identityConflict = false;
    }

    private void CheckAndUpdate(bool identityWake = false)
    {
        DetectionResult result;
        try
        {
            result = _detector.Detect();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "RemoteMonitorService detection failed");
            lock (_lock)
            {
                _detectorHealthy = false;
                _lastError = $"Detection error: {ex.Message}";
                CancelPendingEnd("detection-error");
            }
            return;
        }

        ApplySample(result, Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow, identityWake);
    }

    internal void ApplyDetection(DetectionResult result, long nowTicks, DateTimeOffset? sampledAt = null)
        => ApplySample(result, nowTicks, sampledAt ?? DateTimeOffset.UtcNow, identityWake: false);

    private void ApplySample(DetectionResult result, long nowTicks, DateTimeOffset observedAt, bool identityWake)
    {
        lock (_lock)
        {
            _decisionTicks = nowTicks;
            DateTimeOffset? correctedMiss = null;
            // 文件唤醒也走同一条续期路径。按网络采样时刻复核，不能用随后 UIA 返回的时间推算秒桶。
            if (_activeSessionId.HasValue && _identitySession is { HasUu: true }
                && result.ErrorMessage == null && !result.ProbeUnavailable && !result.ActiveToolIds.Contains("uuremote")
                && result.UuUdpSnapshot is { Paired: true, Flow: { } flow } udp
                && (_lastPairEnd == null || udp.Last.Second > _lastPairEnd)
                && (flow == _uuFlow || (_uuFlow == null && udp.PairedChannels == 1)
                    || (_confirmedPeer is { Tool: "uuremote", DeviceId.Length: > 0 } peer
                        && _uuFileTracker.FindHandoff(nowTicks, peer.DeviceId).HasValue)))
            {
                if (_pendingUdpSecond is long prior && udp.Last.Second == prior - 1 && !udp.Sustained)
                {
                    // 仅补齐前一轮时也要推进身份解析。当前轮保留自己的截止时间，不能把确认期加进时长。
                    correctedMiss = _firstMiss!.Value.At;
                }
                if (correctedMiss != null || (udp.CurrentSecond - 1 - udp.Last.Second <= UuUdpSnapshot.DeliveryGraceSeconds
                    && (udp.Sustained || _pendingUdpSecond == null || udp.Last.Second >= _pendingUdpSecond)))
                {
                    result.IsDetected = true;
                    result.ActiveToolIds.Add("uuremote");
                    result.ActiveToolNames.Add("UU远程");
                    result.RunningToolNames.Remove("UU远程");
                    result.RemoteType = string.Join(" + ", result.ActiveToolNames);
                    result.MatchedSignals.Remove("background_process");
                    result.MatchedSignals.Add("uuremote:udp-sustain");
                    result.Source += ",udp";
                    result.Confidence = "medium";
                    result.Message = "已确认的 UU 远控连接仍有持续双向通信";
                }
            }
            // 额外采样只能撤回冲突身份，断线仍由常规采样确认。
            if (identityWake && !result.IsDetected && result.ErrorMessage == null)
            {
                if (_identitySession is { HasUu: true })
                {
                    _identityConflict |= _uuFileTracker.HasWindowConflict(nowTicks);
                    _identityPending &= _uuFileTracker.IsPending(nowTicks);
                }
                if (_identityConflict)
                {
                    ClearPopup();
                    _provisionalPeer = null;
                    _provisionalOperatorName = null;
                }
                return;
            }
            bool probeLost = result.ProbeUnavailable && _lastDetection?.ProbeUnavailable != true;
            _lastDetection = result;

            if (result.ErrorMessage != null)
            {
                _detectorHealthy = false;
                _lastError = result.ErrorMessage;
                CancelPendingUu("detection-error", nowTicks);
                CancelPendingEnd("detection-error");
                return;
            }

            FlushClosedIdentity(nowTicks);
            _sunloginPopups.SetActive(result.SunloginRunning);
            _detectorHealthy = true;
            _hasSuccessfulDetection = true;
            _lastError = null;
            if (result.IsDetected || !result.ProbeUnavailable)
            {
                _lastSampleTick = Environment.TickCount64;
                _lastSuccessfulSampleAt = observedAt;
            }
            else
            {
                if (probeLost && _activeSessionId.HasValue)
                {
                    if (_identitySession is { HasUu: true }) LogUuEvidence("probe unavailable", "probe-unavailable");
                    Log.Information("Remote end cannot be confirmed: rowId={RowId} lastOnline={LastOnline:O} reason=probe-unavailable",
                        _activeSessionId, _lastOnlineAt);
                }
                CancelPendingUu("probe-unavailable", nowTicks);
                CancelPendingEnd("probe-unavailable");
                return;
            }

            if (!_startupUuChecked)
            {
                _startupUuChecked = true;
                _startupUuIdentity = UuRestartIdentity.Take(nowTicks);
            }
            if (!result.IsDetected && _activeSessionId == null) _startupUuIdentity = null;

            // Phase 3: only start session for real remote occupancy (IsDetected=true)
            if (result.IsDetected)
            {
                PendingUuCandidate? confirmedPending = null;
                if (_remoteType == null && _activeSessionId == null)
                {
                    if (IsWeakUuUdpOnly(result))
                    {
                        confirmedPending = ObserveWeakUuUdp(result, nowTicks, observedAt);
                        if (confirmedPending == null) return;
                    }
                    else if (_pendingUu != null)
                    {
                        bool includesUu = result.ActiveToolIds.Any(id => string.Equals(id, "uuremote", StringComparison.OrdinalIgnoreCase));
                        if (includesUu)
                        {
                            confirmedPending = _pendingUu;
                            _pendingUu = null;
                            long waitMs = (long)Stopwatch.GetElapsedTime(confirmedPending.FirstDetectedTicks, nowTicks).TotalMilliseconds;
                            var freshFileId = _uuFileTracker.FindFreshCompletedOpen(confirmedPending.FileOpenFromExclusiveTicks, nowTicks);
                            Log.Information(
                                "UU remote candidate confirmed: reason={Reason} waitMs={WaitMs} signals=[{Signals}] streak={InitialStreakEnd}->{CurrentStreakEnd} latestSec={LatestSec} freshFileToken={FreshFileToken}",
                                "strong-signal", waitMs, string.Join(",", result.MatchedSignals),
                                confirmedPending.InitialStreakEndSecond, result.UuUdpSnapshot?.StreakEndSecond ?? confirmedPending.LastStreakEndSecond,
                                result.UuUdpSnapshot?.LatestTrafficSecond ?? confirmedPending.LatestTrafficSecond,
                                UuFileOpenTracker.MaskDeviceId(freshFileId));
                        }
                        else
                        {
                            CancelPendingUu("other-tool", nowTicks);
                        }
                    }
                }
                else
                {
                    _pendingUu = null;
                }

                CancelPendingEnd(correctedMiss != null ? "late-pair-at-first-miss" : "signal-recovered");
                _lastOnlineAt = correctedMiss ?? observedAt;
                _lastPositiveDetection = result;

                var starting = _activeSessionId == null;
                var toolChanged = !starting && !string.Equals(_remoteType, result.RemoteType, StringComparison.Ordinal);
                var tools = GetActiveToolIds();
                bool multiTool = tools.Count >= 2 || result.ActiveToolNames.Count >= 2;
                bool hasUu = tools.Contains("uuremote", StringComparer.OrdinalIgnoreCase);
                bool hasSunlogin = tools.Contains("sunlogin", StringComparer.OrdinalIgnoreCase);
                var identitySession = (result.RemoteType ?? "unknown", hasUu, hasSunlogin);
                bool beginCorrelation = _identitySession != identitySession;
                long correlationStartTicks = confirmedPending?.FirstDetectedTicks ?? nowTicks;
                if (beginCorrelation)
                {
                    EndIdentitySession(nowTicks);
                    _identitySession = identitySession;
                    _identitySessionStartTicks = correlationStartTicks;
                    if (hasUu) _uuFileTracker.BeginSession(correlationStartTicks);
                    if (hasSunlogin) _sunloginPopups.BeginSession(correlationStartTicks);
                }

                bool uuHandoff = false;
                if (!beginCorrelation && !multiTool && hasUu && _activeSessionId is int oldSessionId
                    && _confirmedPeer is { Tool: "uuremote", DeviceId.Length: > 0 } previousUu
                    && _uuFileTracker.FindHandoff(nowTicks, previousUu.DeviceId) is long boundary)
                {
                    _repo.EndRemoteSession(oldSessionId, "controller_changed");
                    _activeSessionId = null;
                    _identitySessionStartTicks = boundary;
                    _uuFileTracker.BeginSession(boundary, handoff: true);
                    uuHandoff = true;
                    Log.Information("UU identity handoff: previousRowId={RowId} previousToken={Token} startQpc={StartQpc}",
                        oldSessionId, UuFileOpenTracker.MaskDeviceId(previousUu.DeviceId), boundary);
                }

                List<PeerCandidate> candidates;
                if (multiTool)
                    candidates = [];
                else if (starting || toolChanged)
                    candidates = _peerResolver.ResolveAll(tools, nowTicks, bypassUuCache: beginCorrelation);
                else if (hasUu || hasSunlogin)
                {
                    candidates = hasUu ? _peerResolver.ResolveUuUiOnly(nowTicks, bypassCache: beginCorrelation || uuHandoff) : [];
                    if (hasSunlogin) candidates.AddRange(_peerResolver.ResolveSunloginOnly(nowTicks));
                }
                else
                    candidates = _peerCandidates;

                _identityConflict = multiTool
                    || (hasUu && _peerResolver.HasUuConflict) || (hasSunlogin && _peerResolver.HasSunloginConflict);
                UuConnectionObservation? connection = !multiTool && hasUu && !_identityConflict
                    ? _peerResolver.CurrentUuConnection : null;
                // 续接后的 UU 客户端如果明确显示另一次开始时间，切出新行，避免继续给旧人计时。
                bool resumedUuHandoff = false;
                if (_startupUuIdentity is { } prior && _confirmedPeer.HasValue
                    && connection is { } nextConnection && IsFreshUuObservation(nextConnection, nowTicks)
                    && nextConnection.ProcessId == prior.Connection.ProcessId
                    && nextConnection.ProcessStartedUtc == prior.Connection.ProcessStartedUtc
                    && nextConnection.ConnectionStartTicks > prior.Connection.ConnectionStartTicks + 2 * Stopwatch.Frequency
                    && nextConnection.ConnectionStartTicks >= prior.Connection.ObservedTicks - 2 * Stopwatch.Frequency
                    && !uuHandoff)
                {
                    resumedUuHandoff = true;
                    _identitySessionStartTicks = Math.Min(nextConnection.ConnectionStartTicks, nowTicks);
                    _uuFileTracker.BeginSession(_identitySessionStartTicks, handoff: true);
                    candidates = _peerResolver.ResolveUuUiOnly(nowTicks, bypassCache: true);
                    _identityConflict = _peerResolver.HasUuConflict;
                    _startupUuIdentity = null;
                }

                _provisionalPeer = _identityConflict ? null : candidates.Find(c => !c.IsConfirmed && c.Source == PeerIdentityResolver.ProvisionalUuSource);
                _provisionalOperatorName = _provisionalPeer is { } provisional ? MatchMember((provisional.Tool, provisional.DeviceId)) : null;
                if (_provisionalPeer != null) candidates = candidates.Where(c => c != _provisionalPeer).ToList();
                if (_identityConflict) candidates = [];

                if (_startupUuIdentity is { } restart)
                {
                    if (multiTool || !hasUu || _identityConflict || uuHandoff || toolChanged || !restart.IsFresh(nowTicks)
                        || candidates.Any(c => c.DeviceId.Length > 0)
                        || (_provisionalPeer is { } provisionalPeer && UuRestartIdentity.Token(provisionalPeer.DeviceId) != restart.DeviceToken)
                        || (connection is { } conflicting && !restart.Matches(conflicting)))
                    {
                        _startupUuIdentity = null;
                    }
                    else if (_peerResolver.IsUuFileEvidenceAbsent && connection is { } current && IsFreshUuObservation(current, nowTicks))
                    {
                        var binding = _settings.MemberDevices.FirstOrDefault(b =>
                            string.Equals(b.Tool, "uuremote", StringComparison.OrdinalIgnoreCase)
                            && UuRestartIdentity.Token(b.DeviceId) == restart.DeviceToken
                            && b.Note != MemberDeviceBinding.LegacySelfRegistrationNote);
                        if (binding == null || _settings.FindRosterMember(binding.MemberName) == null
                            || _uuFileTracker.FindHandoff(nowTicks, binding.DeviceId).HasValue)
                            _startupUuIdentity = null;
                        else
                        {
                            _startupUuIdentity = restart with
                            {
                                Connection = restart.Connection with { ObservedTicks = current.ObservedTicks }
                            };
                            candidates = [new("uuremote", binding.DeviceId, candidates.FirstOrDefault()?.DeviceName,
                                1, "startup-continuity") { IsConfirmed = true }];
                        }
                    }
                }

                if (!multiTool && beginCorrelation && hasSunlogin && !candidates.Any(c => c.Tool == "sunlogin"))
                    _sunloginPopups.TryCaptureNotificationAreaFallback();
                var controller = ConfirmedController(candidates);
                var previousDevice = ConfirmedDevice(ConfirmedController(_peerCandidates));
                var confirmedDevice = ConfirmedDevice(controller);
                var handoff = false;
                if (!starting && !toolChanged && controller != null && _confirmedPeer.HasValue
                    && string.Equals(_confirmedPeer.Value.Tool, controller.Tool, StringComparison.OrdinalIgnoreCase))
                {
                    // 两边都有设备号时以设备号为准；否则仅对已确认界面名称变化分段。
                    var previous = _confirmedPeer.Value;
                    handoff = !string.IsNullOrWhiteSpace(previous.DeviceId) && !string.IsNullOrWhiteSpace(controller.DeviceId)
                        ? !string.Equals(previous.DeviceId, controller.DeviceId.Trim(), StringComparison.OrdinalIgnoreCase)
                        : !string.IsNullOrWhiteSpace(previous.DeviceName) && !string.IsNullOrWhiteSpace(controller.DeviceName)
                            && !string.Equals(previous.DeviceName, controller.DeviceName.Trim(), StringComparison.OrdinalIgnoreCase);
                }

                bool newSegment = starting || toolChanged || handoff || uuHandoff || resumedUuHandoff;
                if (newSegment)
                {
                    ClearPopup();
                    _uuFlow = null;
                    _lastPairEnd = null;
                    _profileRequest = null;
                    _uuEvidence = null;
                    _lastStrongSignalAt = _lastSustainedActivityAt = null;
                    _exitUuIdentity = null;
                    _initialUuConnection = (beginCorrelation || uuHandoff || resumedUuHandoff) ? connection : null;
                }
                if (handoff) _startupUuIdentity = null;
                if (newSegment && _activeSessionId.HasValue)
                {
                    _repo.EndRemoteSession(_activeSessionId.Value, toolChanged ? "tool_changed" : "controller_changed");
                    _activeSessionId = null;
                }

                var previousIdentity = (_remoteType, _peerDeviceId, _peerDeviceName, _lastOperatorName, _operatorSource);
                _remoteType = result.RemoteType;
                _peerCandidates = candidates;
                (_peerConfidence, _peerSource) = BestConfidence(candidates);
                _peerDeviceId = CombineIds(candidates);
                _peerDeviceName = CombineNames(candidates);
                _peerPlatform = null;
                if (confirmedDevice is { Tool: "uuremote" } uuDevice)
                {
                    UuDeviceProfile? cli = null;
                    if (_profileRequest is { } request && request.SessionId == _activeSessionId
                        && request.DeviceId == uuDevice.Id && request.Lookup.IsCompletedSuccessfully)
                        cli = request.Lookup.Result;
                    var details = UuPeerNameCache.Observe(uuDevice.Id, controller!.DeviceName, observedAt, cli);
                    _peerDeviceName = details.Name;
                    _peerPlatform = details.Platform;
                    controller = controller with { DeviceName = details.Name };
                    _peerCandidates = [controller];
                }
                else _profileRequest = null;
                if (newSegment) _peerIp = null;
                if ((!hasUu && string.IsNullOrWhiteSpace(_peerDeviceName)) || string.IsNullOrWhiteSpace(_peerIp))
                {
                    var network = PeerNetworkResolver.Resolve(tools);
                    if (string.IsNullOrWhiteSpace(_peerIp)) _peerIp = network.Ip;
                    if (!hasUu && string.IsNullOrWhiteSpace(_peerDeviceName)) _peerDeviceName = network.DeviceName;
                }

                // 人工登记只适用于当时的会话分段。
                if (newSegment || _operatorSource != "manual")
                {
                    _lastOperatorName = MatchMember(candidates);
                    _operatorSource = _lastOperatorName != null ? "auto" : "";
                }

                if (newSegment) _confirmedPeer = null;
                if (handoff && hasSunlogin) _identitySessionStartTicks = nowTicks;
                _identityPending = !_identityConflict && controller is not { Tool: "uuremote" }
                    && ((hasUu && _uuFileTracker.IsPending(nowTicks))
                        || (hasSunlogin && nowTicks - _identitySessionStartTicks < 15 * Stopwatch.Frequency));
                // 同名观察暂缺设备号时保留已知 ID，避免之后换机仍同名而漏掉交接。
                if (controller != null && (!_confirmedPeer.HasValue || !string.IsNullOrWhiteSpace(controller.DeviceId)))
                    _confirmedPeer = (controller.Tool, controller.DeviceId.Trim(), controller.DeviceName?.Trim());

                if (previousIdentity != (_remoteType, _peerDeviceId, _peerDeviceName, _lastOperatorName, _operatorSource))
                    _identityNeedsPersistence = true;
                if (confirmedDevice.HasValue && confirmedDevice != previousDevice)
                    _identityNeedsPersistence = true;

                if (newSegment)
                {
                    var segmentStartedAt = confirmedPending?.FirstDetectedAt ?? observedAt;
                    _remoteStartTime = segmentStartedAt.LocalDateTime;
                    _lastTouchUtc = DateTime.UtcNow;
                    try
                    {
                        _activeSessionId = _repo.AddRemoteSession(
                            remoteType: result.RemoteType ?? "unknown",
                            source: result.Source,
                            operatorName: _lastOperatorName,
                            peerDeviceId: _peerDeviceId,
                            peerDeviceName: _peerDeviceName,
                            operatorSource: _operatorSource,
                            confirmedDevice: confirmedDevice,
                            startedAt: segmentStartedAt);
                        if (hasUu) LogUuWrite("insert", "ok", _activeSessionId, nowTicks, _peerDeviceId, confirmedDevice, _operatorSource, _peerSource);
                        if (controller is { Tool: "sunlogin", DeviceName: { } name, ObservationTicks: { } eventTicks })
                            _sunloginPopups.CommitHandoff(name, eventTicks);
                        _identityNeedsPersistence = false;
                    }
                    catch
                    {
                        if (hasUu && !_activeSessionId.HasValue)
                            LogUuWrite("insert", "failed", null, nowTicks, _peerDeviceId, confirmedDevice, _operatorSource, _peerSource);
                        // 旧分段可能已经结束；插入失败时不得继续把旧记录当成当前会话。
                        ClearActiveSession();
                        throw;
                    }
                    Log.Information(
                        "Remote session started: {Type} rowId={RowId} confidence={Confidence} operatorSource={OperatorSource} signals=[{Signals}]",
                        result.RemoteType, _activeSessionId, result.Confidence, _operatorSource,
                        string.Join(",", result.MatchedSignals));
                }
                else
                {
                    // 暂缺/推断结果只撤回当前身份，不覆盖已经确认的历史身份。
                    if (_activeSessionId.HasValue && (controller != null || !_confirmedPeer.HasValue)
                        && _identityNeedsPersistence)
                    {
                        WriteSessionIdentity(_activeSessionId.Value, _peerDeviceId, _peerDeviceName, _lastOperatorName,
                            _operatorSource ?? "", confirmedDevice, "update", nowTicks, _peerSource);
                        _identityNeedsPersistence = false;
                    }

                    // 心跳最多每 20 秒写一次，避免每个 3 秒轮询都写库。
                    if (_activeSessionId.HasValue && (DateTime.UtcNow - _lastTouchUtc).TotalSeconds >= 20)
                    {
                        _repo.TouchRemoteSession(_activeSessionId.Value);
                        _lastTouchUtc = DateTime.UtcNow;
                    }
                }
                if (hasUu)
                {
                    RefreshPopup(nowTicks);
                    UpdateUuExitIdentity(nowTicks, controller, connection);
                    // 只发起查询。下次正检在锁内复核行号和完整设备号后才应用已完成的结果。
                    if (_activeSessionId is int row && confirmedDevice is { Tool: "uuremote" } device
                        && (_profileRequest is not { } current || current.SessionId != row
                            || current.DeviceId != device.Id || current.Lookup.IsCompleted))
                        _profileRequest = (row, device.Id, _uuCatalog.LookupAsync(device.Id, _monitorCts?.Token ?? default));
                    if (result.UuUdpSnapshot is { Flow: { } currentFlow } network && (network.HasTraffic || network.Paired))
                    {
                        _uuFlow = currentFlow;
                        // 普通文件唤醒保留秒对给常规轮询；但仅用于修正前一次首漏检的迟到秒对(correctedMiss != null)必须立即消费，防止重复续期。
                        if ((!identityWake || correctedMiss != null) && network.Paired) _lastPairEnd = network.Last.Second;
                    }
                    string evidence = result.MatchedSignals.Contains("uuremote:udp-sustain") ? "bidirectional"
                        : result.MatchedSignals.Any(s => s is "uuremote:window" or "uuremote:ui" or "uuremote:process")
                            ? "window-ui-process" : "udp-burst";
                    if (evidence != "bidirectional") _lastStrongSignalAt = observedAt;
                    if (result.UuUdpSnapshot?.Paired == true) _lastSustainedActivityAt = observedAt;
                    if (evidence != _uuEvidence)
                        LogUuEvidence("sustain evidence changed", evidence);
                    _uuEvidence = evidence;
                }
            }
            if (!result.IsDetected || (correctedMiss != null && !identityWake))
            {
                // No strong signal detected
                CancelPendingUu("signal-ended", nowTicks);
                if (_remoteType != null)
                {
                    if (!result.IsDetected && _identitySession is { HasUu: true }) RefreshPopup(nowTicks);
                    if (_consecutiveMisses == 0)
                    {
                        if (_identitySession is { HasUu: true })
                            _identityConflict |= _uuFileTracker.HasWindowConflict(nowTicks);
                        if (_identityConflict)
                        {
                            ClearPopup();
                            _provisionalPeer = null;
                            _provisionalOperatorName = null;
                        }
                        _firstMiss = (nowTicks, observedAt);
                        _pendingUdpSecond = _identitySession is { HasUu: true } ? result.UuUdpSnapshot?.CurrentSecond : null;
                        if (_identitySession is { HasUu: true }) LogUuEvidence("end pending", "first-miss");
                        Log.Information("Remote end pending: rowId={RowId} lastOnline={LastOnline:O} firstMiss={FirstMiss:O} cutoffQpc={CutoffQpc}",
                            _activeSessionId, _lastOnlineAt, observedAt, nowTicks);
                    }
                    else if (_pendingUdpSecond is long pending && result.UuUdpSnapshot is { } current
                        && current.CurrentSecond - pending < UuUdpSnapshot.DeliveryGraceSeconds)
                    {
                        // 同一批未收齐的事件不能同时充当两次漏检。
                        return;
                    }
                    else if (!_popupDeferred && _popup.State == UuPopupState.Active
                        && result.UuUdpSnapshot != null && result.RunningToolNames.Contains("UU远程"))
                    {
                        // 正向弹窗只多给一次采样机会，仍按原首次漏检结算。
                        _popupDeferred = true;
                        LogUuEvidence("end recheck", "fresh-popup");
                        return;
                    }
                    _consecutiveMisses++;
                    Log.Debug("Remote signal missed ({Count}/2)", _consecutiveMisses);

                    if (_consecutiveMisses >= 2)
                    {
                        var (cutoffTicks, endedAt) = _firstMiss!.Value;
                        bool deferIdentity = false;
                        try
                        {
                            deferIdentity = _activeSessionId is int sessionId && !_confirmedPeer.HasValue
                                && !FinishUuIdentity(sessionId, nowTicks, cutoffTicks);
                        }
                        finally
                        {
                            if (_activeSessionId is int endedId)
                            {
                                _repo.EndRemoteSession(endedId, endReason: "normal", endedAt: endedAt);
                                if (deferIdentity) QueueClosedIdentity(endedId, _remoteType, cutoffTicks, nowTicks);
                            }
                            if (_identitySession is { HasUu: true }) LogUuEvidence("end confirmed", "two-misses");
                            Log.Information("Remote session ended: {Type} rowId={RowId} cutoffQpc={CutoffQpc} lastOnline={LastOnline:O} firstMiss={FirstMiss:O} confirmedAt={ConfirmedAt:O} writtenAt={WrittenAt:O}",
                                _remoteType, _activeSessionId, cutoffTicks, _lastOnlineAt, endedAt, observedAt, DateTimeOffset.UtcNow);
                            EndIdentitySession(cutoffTicks);
                            ClearActiveSession();
                        }
                    }
                }
                else
                {
                    EndIdentitySession(nowTicks);
                    _consecutiveMisses = 0;
                    _lastPositiveDetection = null;
                }
            }
        }
    }

    private void QueueClosedIdentity(int id, string remoteType, long cutoff, long now)
    {
        // shortcut: allow six seconds for queued observations; longer delays need a durable event-to-row mapping.
        long ready = now + 6 * Stopwatch.Frequency;
        var tools = GetActiveToolIds();
        if (tools is ["uuremote"] && !_uuFileTracker.HasUiRejection)
        {
            var (from, to, guardTo) = _uuFileTracker.CloseRange(cutoff);
            _closedIdentity.Add((id, remoteType, "uuremote", from, to, guardTo, ready));
        }
        else if (tools is ["sunlogin"] && !_identityConflict)
            _closedIdentity.Add((id, remoteType, "sunlogin", _sunloginPopups.CloseWatermark, cutoff, cutoff, ready));
    }

    private static bool IsWeakUuUdpOnly(DetectionResult result) =>
        result.IsDetected
        && result.ActiveToolIds.Count == 1
        && string.Equals(result.ActiveToolIds[0], "uuremote", StringComparison.OrdinalIgnoreCase)
        && result.MatchedSignals.Count == 1
        && string.Equals(result.MatchedSignals[0], "uuremote:udp", StringComparison.OrdinalIgnoreCase);

    private PendingUuCandidate? ObserveWeakUuUdp(DetectionResult result, long nowTicks, DateTimeOffset observedAt)
    {
        var snap = result.UuUdpSnapshot;
        if (_pendingUu is { StreakStartSecond: not null } pending && snap is { } next
            && (pending.Flow != next.Flow || next.StreakStartSecond > pending.LastStreakEndSecond + 1))
            CancelPendingUu("traffic-gap", nowTicks);

        var candidate = _pendingUu;
        if (candidate == null)
        {
            candidate = new PendingUuCandidate
            {
                FirstDetectedAt = observedAt,
                FirstDetectedTicks = nowTicks,
                FileOpenFromExclusiveTicks = Math.Max(_uuFileTracker.PreviousCutoffTicks, nowTicks - 6 * Stopwatch.Frequency),
                Flow = snap?.Flow,
                InitialStreakEndSecond = snap?.StreakEndSecond ?? -1,
                StreakStartSecond = snap?.StreakStartSecond
            };
            _pendingUu = candidate;
        }
        var candidateFileId = _uuFileTracker.FindFreshCompletedOpen(candidate.FileOpenFromExclusiveTicks, nowTicks);
        candidate.PollCount++;
        if (candidate.PollCount == 1)
        {
            Log.Information(
                "UU remote candidate started: signals=[{Signals}] streak={StreakStart}-{StreakEnd} latestSec={LatestSec} qualifyingSecs={QualifyingSecs} samples=[{Samples}] freshFileToken={FreshFileToken}",
                string.Join(",", result.MatchedSignals),
                snap?.StreakStartSecond ?? -1, snap?.StreakEndSecond ?? -1,
                snap?.LatestTrafficSecond ?? -1, snap?.QualifyingSeconds ?? 0,
                snap?.SampleSummary ?? "",
                UuFileOpenTracker.MaskDeviceId(candidateFileId));
        }

        candidate.LastStreakEndSecond = snap?.StreakEndSecond ?? -1;
        candidate.LatestTrafficSecond = snap?.LatestTrafficSecond ?? -1;
        string? confirmReason = null;

        if (snap is { } s && candidate.StreakStartSecond is long start)
        {
            // 首次采样可能已覆盖完整短连。相邻滑窗按连续秒区间合并，重叠秒只算一次。
            start = Math.Min(start, s.StreakStartSecond);
            candidate.StreakStartSecond = start;
            long continuousSeconds = s.StreakEndSecond - start + 1;
            if (s.HasTraffic && continuousSeconds >= 5)
                confirmReason = "sustained-udp";
            else if (s.HasTraffic && continuousSeconds >= 4 && candidateFileId != null)
                confirmReason = "udp-and-file";
        }
        else
        {
            long elapsedTicks = nowTicks - candidate.FirstDetectedTicks;
            if (elapsedTicks >= 5 * Stopwatch.Frequency)
                confirmReason = "sustained-udp";
            else if (candidateFileId != null && elapsedTicks >= 2500 * Stopwatch.Frequency / 1000)
                confirmReason = "udp-and-file";
        }

        if (confirmReason != null)
        {
            _pendingUu = null;
            long waitMs = (long)Stopwatch.GetElapsedTime(candidate.FirstDetectedTicks, nowTicks).TotalMilliseconds;
            Log.Information(
                "UU remote candidate confirmed: reason={Reason} waitMs={WaitMs} polls={Polls} signals=[{Signals}] streak={InitialStreakEnd}->{CurrentStreakEnd} latestSec={LatestSec} freshFileToken={FreshFileToken}",
                confirmReason, waitMs, candidate.PollCount, string.Join(",", result.MatchedSignals),
                candidate.InitialStreakEndSecond, candidate.LastStreakEndSecond, candidate.LatestTrafficSecond,
                UuFileOpenTracker.MaskDeviceId(candidateFileId));
            return candidate;
        }

        if (nowTicks - candidate.FirstDetectedTicks >= 9 * Stopwatch.Frequency)
            CancelPendingUu("timeout", nowTicks);

        return null;
    }

    private void CancelPendingUu(string reason, long nowTicks)
    {
        if (_pendingUu == null) return;
        var pending = _pendingUu;
        _pendingUu = null;
        long ageMs = (long)Stopwatch.GetElapsedTime(pending.FirstDetectedTicks, nowTicks).TotalMilliseconds;
        var freshFileId = _uuFileTracker.FindFreshCompletedOpen(pending.FileOpenFromExclusiveTicks, nowTicks);
        Log.Information(
            "UU remote candidate canceled: reason={Reason} ageMs={AgeMs} polls={Polls} streak={InitialStreakEnd}->{LastStreakEnd} latestSec={LatestSec} freshFileToken={FreshFileToken}",
            reason, ageMs, pending.PollCount, pending.InitialStreakEndSecond, pending.LastStreakEndSecond,
            pending.LatestTrafficSecond, UuFileOpenTracker.MaskDeviceId(freshFileId));
    }

    private static bool IsFreshUuObservation(UuConnectionObservation observation, long nowTicks)
        // 解析器的同步 UI 读取可能在本轮检测时间戳之后完成。
        => Math.Abs(nowTicks - observation.ObservedTicks) <= 6 * Stopwatch.Frequency;

    private void UpdateUuExitIdentity(long nowTicks, PeerCandidate? controller, UuConnectionObservation? connection)
    {
        if (connection is not { } current || !IsFreshUuObservation(current, nowTicks)
            || _operatorSource != "auto" || ConfirmedDevice(controller) is not { } device)
            return;
        if (controller!.Source == "startup-continuity")
        {
            _exitUuIdentity = _startupUuIdentity;
            return;
        }

        // 只给有文件证据的连接登记计时。被截取到中途的 UI 计时不能替文件证据认人。
        if (controller.Source != "file-trace") return;
        var token = UuRestartIdentity.Token(device.Id);
        if (_exitUuIdentity is { } old && old.DeviceToken == token)
        {
            if (old.Matches(current))
                _exitUuIdentity = old with { Connection = old.Connection with { ObservedTicks = current.ObservedTicks } };
        }
        else if (_initialUuConnection is { } first && first.IsSameSession(current)
            && current.ConnectionStartTicks >= _identitySessionStartTicks - 15 * Stopwatch.Frequency
            && current.ConnectionStartTicks <= _identitySessionStartTicks + 2 * Stopwatch.Frequency
            && current.ObservedTicks - current.ConnectionStartTicks >= 8 * Stopwatch.Frequency)
            _exitUuIdentity = new(token, current);
    }

    private void ClearPopup()
    {
        _uuPopup.Clear();
        _popup = default;
        _popupExpires = 0;
        _popupDeferred = false;
    }

    private void RefreshPopup(long nowTicks)
    {
        if (_identityConflict || _activeSessionId is not int session || _lastPositiveDetection?.ActiveToolIds is not ["uuremote"])
        {
            ClearPopup();
            return;
        }
        var previous = _popup.State;
        _popup = _uuPopup.Observe(session, nowTicks);
        var age = Stopwatch.GetElapsedTime(_popup.ObservedTicks, nowTicks);
        if (age < TimeSpan.Zero || age > UuControlPopup.Lifetime) _popup = default;
        if (_popup.State == UuPopupState.Ended) _popupDeferred = false;
        _popupExpires = _popup.State == UuPopupState.Active
            ? Environment.TickCount64 + (long)(UuControlPopup.Lifetime - age).TotalMilliseconds
            : 0;
        if (previous != _popup.State) LogUuEvidence("popup evidence changed", "popup-observation");
    }

    private void LogUuEvidence(string state, string reason)
    {
        var sample = _lastDetection!;
        var udp = sample.UuUdpSnapshot;
        string evidence = sample.ProbeUnavailable ? "unavailable" : udp == null ? "no-snapshot"
            : udp.Value.Paired && udp.Value.Flow != _uuFlow && _uuFlow != null ? "other-channel"
            : udp.Value.Paired && reason is "first-miss" or "two-misses" && udp.Value.Last.Second <= _lastPairEnd ? "already-consumed"
            : reason == "two-misses" ? "below-threshold-after-grace" : udp.Value.Evidence;
        double? delay = udp is { EventTicks: long sent, ReceiptTicks: long received }
            ? Stopwatch.GetElapsedTime(sent, received).TotalMilliseconds : null;
        double? popupAge = _popup.ObservedTicks > 0 ? Stopwatch.GetElapsedTime(_popup.ObservedTicks, _decisionTicks).TotalMilliseconds : null;
        Log.Information("UU remote {SessionState:l}: rowId={RowId} signals=[{Signals}] windowDetected={WindowDetected} udpSendBytes={UdpSendBytes} udpReceiveBytes={UdpReceiveBytes} udpSendPackets={UdpSendPackets} udpReceivePackets={UdpReceivePackets} qualifyingSeconds={QualifyingSeconds} lastStrongSignalAt={LastStrongSignalAt:O} lastSustainedActivityAt={LastSustainedActivityAt:O} firstMiss={FirstMiss:O} endDecisionReason={Reason} identitySource={IdentitySource} decisionQpc={DecisionQpc} pollSecond={PollSecond} firstMissSecond={FirstMissSecond} delivery={Delivery} channel={Channel} pairFirst={PairFirst} pairLast={PairLast} eventQpc={EventQpc} receiptQpc={ReceiptQpc} delayMs={DelayMs:F1} popup={Popup} popupAgeMs={PopupAgeMs:F0} popupSize={PopupSize}",
            state, _activeSessionId, string.Join(",", sample.MatchedSignals), sample.MatchedSignals.Contains("uuremote:window"),
            udp?.SendBytes, udp?.ReceiveBytes, udp?.SendPackets, udp?.ReceivePackets, udp?.QualifyingSeconds,
            _lastStrongSignalAt, _lastSustainedActivityAt, _firstMiss?.At, reason, _provisionalPeer?.Source ?? _peerSource,
            _decisionTicks, udp?.CurrentSecond, _pendingUdpSecond, evidence, udp?.Channel,
            udp?.Channel == null ? null : udp.Value.First.ToString(), udp?.Channel == null ? null : udp.Value.Last.ToString(),
            udp?.EventTicks, udp?.ReceiptTicks, delay, _popup.State, popupAge, _popup.SizeText);
    }

    private void CancelPendingEnd(string reason)
    {
        if (_firstMiss != null)
        {
            if (_identitySession is { HasUu: true }) LogUuEvidence("end canceled", reason);
            Log.Information("Remote end canceled: rowId={RowId} firstMiss={FirstMiss:O} reason={Reason}",
                _activeSessionId, _firstMiss.Value.At, reason);
        }
        _firstMiss = null;
        _pendingUdpSecond = null;
        _popupDeferred = false;
        _consecutiveMisses = 0;
    }

    private void FlushClosedIdentity(long nowTicks)
    {
        foreach (var closed in _closedIdentity.Where(item => item.Ready <= nowTicks).ToArray())
        {
            bool uu = closed.Tool == "uuremote";
            string? device = uu ? _uuFileTracker.ReadClosedDevice(closed.From, closed.To, closed.GuardTo)
                : _sunloginPopups.ReadClosedDevice(closed.From, closed.To);
            if (device != null)
            {
                var name = uu ? MatchMember((closed.Tool, device)) : null;
                var label = uu ? UuPeerNameCache.Get(device)?.Name : device;
                _repo.UpdateSessionIdentity(closed.Id, closed.Type, uu ? device : null, label,
                    name, name != null ? "auto" : "", uu ? (closed.Tool, device) : null, completedOnly: true);
                Log.Information("Remote past identity: rowId={RowId} tool={Tool} result=resolved writtenAt={WrittenAt:O}",
                    closed.Id, closed.Tool, DateTimeOffset.UtcNow);
            }
            else
                Log.Information("Remote past identity: rowId={RowId} tool={Tool} result=unresolved", closed.Id, closed.Tool);
            _closedIdentity.Remove(closed);
        }
    }

    private bool FinishUuIdentity(int sessionId, long nowTicks, long cutoffTicks)
    {
        if (_identitySession is not { HasUu: true }) return false;

        var candidates = _peerResolver.ResolveUuUiOnly(nowTicks, cutoffTicks);
        var controller = ConfirmedController(candidates);
        if (controller == null || ConfirmedDevice(controller) is not { } device) return false;

        bool manual = _operatorSource == "manual";
        var name = manual ? _lastOperatorName : MatchMember(candidates);
        var source = manual ? "manual" : name != null ? "auto" : "";
        var label = controller.DeviceName ?? UuPeerNameCache.Get(device.Id)?.Name;
        WriteSessionIdentity(sessionId, device.Id, label, name, source, device, "close-update", nowTicks, controller.Source);
        return true;
    }

    private void WriteSessionIdentity(int sessionId, string? peerId, string? peerName, string? name, string operatorSource,
        (string Tool, string Id)? device, string operation, long ticks, string? identitySource)
    {
        try
        {
            _repo.UpdateSessionIdentity(sessionId, _remoteType ?? "unknown", peerId, peerName, name, operatorSource, device);
        }
        catch
        {
            if (_identitySession is { HasUu: true })
                LogUuWrite(operation, "failed", sessionId, ticks, peerId, device, operatorSource, identitySource);
            throw;
        }
        if (_identitySession is { HasUu: true })
            LogUuWrite(operation, "ok", sessionId, ticks, peerId, device, operatorSource, identitySource);
    }

    private void LogUuWrite(string operation, string result, int? sessionId, long ticks, string? peerId,
        (string Tool, string Id)? confirmedDevice, string? operatorSource, string? identitySource)
    {
        Log.Information("UU identity write: action={Action} result={Result} rowId={RowId} startQpc={StartQpc} sampleQpc={SampleQpc} peerToken={PeerToken} confirmedToken={ConfirmedToken} identitySource={IdentitySource} operatorSource={OperatorSource}",
            operation, result, sessionId, _identitySessionStartTicks, ticks, UuFileOpenTracker.MaskDeviceId(peerId),
            UuFileOpenTracker.MaskDeviceId(confirmedDevice?.Id), identitySource, operatorSource);
    }

    public RemoteControlStatus GetStatus(bool includeProvisional = false)
    {
        lock (_lock)
        {
            if (!_detectorHealthy)
            {
                return new RemoteControlStatus
                {
                    IsRemote = false, Status = "error",
                    LastSuccessfulSampleAt = _lastSuccessfulSampleAt,
                    ErrorMessage = _lastError ?? "检测服务异常"
                };
            }

            if (_detectionDisabled)
            {
                return new RemoteControlStatus
                {
                    IsRemote = false, Status = "disabled",
                    LastSuccessfulSampleAt = _lastSuccessfulSampleAt,
                    ErrorMessage = "远程检测已关闭"
                };
            }

            if (!_hasSuccessfulDetection)
            {
                // 失败即安全：尚未完成首次扫描时由上层按"占用"保守处理
                return new RemoteControlStatus
                {
                    IsRemote = false, Status = "initializing",
                    ErrorMessage = "远程检测尚未完成首次扫描"
                };
            }

            if (_remoteType == null)
            {
                if (_pendingUu != null)
                {
                    var running = new List<string>();
                    if (_lastDetection?.RunningToolNames is { Count: > 0 } otherRunning)
                        running.AddRange(otherRunning);
                    if (!running.Contains("UU远程", StringComparer.OrdinalIgnoreCase))
                        running.Add("UU远程");
                    return new RemoteControlStatus
                    {
                        IsRemote = false,
                        Status = "idle",
                        LastSeenAt = _lastDetection?.CheckedAt,
                        SampledAtTick = _lastSampleTick,
                        LastSuccessfulSampleAt = _lastSuccessfulSampleAt,
                        Confidence = "low",
                        Message = $"{string.Join("、", running)} 正在后台运行，未检测到远程会话",
                        MatchedSignals = new List<string> { "background_process" },
                        SunloginAgentStatus = _lastDetection?.SunloginAgentStatus,
                        RunningTools = running
                    };
                }

                return new RemoteControlStatus
                {
                    IsRemote = false,
                    Status = _lastDetection?.ProbeUnavailable == true ? "unknown" : "idle",
                    LastSeenAt = _lastDetection?.CheckedAt,
                    SampledAtTick = _lastSampleTick,
                    LastSuccessfulSampleAt = _lastSuccessfulSampleAt,
                    Confidence = _lastDetection?.Confidence ?? "",
                    Message = _lastDetection?.Message,
                    MatchedSignals = _lastDetection?.MatchedSignals ?? new(),
                    SunloginAgentStatus = _lastDetection?.SunloginAgentStatus,
                    RunningTools = _lastDetection?.RunningToolNames ?? new()
                };
            }

            // Still tracking a session — use _lastPositiveDetection if in miss countdown
            var positive = _lastPositiveDetection;
            var elapsed = (int)(DateTime.Now - _remoteStartTime).TotalSeconds;
            bool inMissCountdown = _consecutiveMisses > 0 && _consecutiveMisses < 2;

            // 口径统一（审计 P1-2）：running_tools 与 active_tool_count 必须来自同一份数据，
            // 否则会出现 is_remote=true + running_tools=[] + active_tool_count=1 的自相矛盾。
            var activeNames = positive?.ActiveToolNames is { Count: > 0 } ? positive.ActiveToolNames
                : _lastDetection?.ActiveToolNames is { Count: > 0 } ? _lastDetection.ActiveToolNames
                : new List<string>();
            if (activeNames.Count == 0 && !string.IsNullOrEmpty(_remoteType))
            {
                activeNames = _remoteType
                    .Split(" + ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
            }
            int activeToolCount = activeNames.Count > 0
                ? activeNames.Count
                : Math.Max(1, positive?.ActiveToolIds?.Count ?? _lastDetection?.ActiveToolIds?.Count ?? 1);
            bool conflict = _identityConflict || activeToolCount >= 2;
            var confirmed = conflict ? null : ConfirmedController(_peerCandidates);
            var controller = !inMissCountdown && _lastDetection?.IsDetected == true ? confirmed : null;
            // 计算归属等写库调用沿用默认状态，只有实时状态投影请求暂定身份。
            var provisional = includeProvisional && !conflict ? _provisionalPeer : null;
            var operatorName = !conflict || _operatorSource == "manual"
                ? _lastOperatorName ?? (provisional != null ? _provisionalOperatorName : null) : null;

            return new RemoteControlStatus
            {
                IsRemote = true,
                ActiveSessionId = _activeSessionId,
                RemoteType = _remoteType,
                Status = "occupied",
                StartTime = _remoteStartTime.ToString("yyyy-MM-dd HH:mm:ss"),
                ElapsedSeconds = elapsed,
                ElapsedFormatted = TimeFormat.FormatDuration(elapsed),
                OperatorName = operatorName,
                PeerDeviceId = conflict ? null : provisional?.DeviceId ?? _peerDeviceId,
                PeerDeviceName = conflict ? null : provisional?.DeviceName ?? _peerDeviceName,
                PeerPlatform = conflict ? null : _peerPlatform,
                UuAccountSuffix = includeProvisional && !conflict && operatorName == null && confirmed is { Tool: "uuremote" }
                    && _popup.State == UuPopupState.Active && Environment.TickCount64 < _popupExpires ? _popup.Suffix : null,
                ConfirmedDeviceLabel = controller == null ? null
                    : string.IsNullOrWhiteSpace(controller.DeviceName) ? controller.DeviceId : controller.DeviceName,
                RememberableDevice = RememberableDevice(controller),
                HasConfirmedDevice = ConfirmedDevice(confirmed).HasValue,
                PeerIp = _peerIp,
                OperatorSource = _lastOperatorName == null && operatorName != null ? "auto" : _operatorSource,
                PeerConfidence = provisional?.Confidence ?? _peerConfidence,
                PeerSource = provisional?.Source ?? _peerSource,
                Source = positive?.Source ?? "process",
                Confidence = positive?.Confidence ?? "low",
                LastSeenAt = positive?.CheckedAt ?? _lastDetection?.CheckedAt,
                SampledAtTick = _lastSampleTick,
                LastSuccessfulSampleAt = _lastSuccessfulSampleAt,
                Message = inMissCountdown
                    ? "远程信号暂失，等待确认断开"
                    : (positive?.Message ?? _lastDetection?.Message),
                MatchedSignals = positive?.MatchedSignals
                    ?? _lastDetection?.MatchedSignals
                    ?? new(),
                SunloginAgentStatus = _lastDetection?.SunloginAgentStatus,
                RunningTools = activeNames,
                ActiveToolCount = activeToolCount,
                Conflict = conflict,
                IdentityPending = !conflict && string.IsNullOrWhiteSpace(operatorName) && _identityPending
            };
        }
    }

    public bool TrySetOperatorName(string operatorName, out string error)
        => TrySetOperatorName(operatorName, rememberDevice: false, out error);

    /// <summary>登记/修改操作人；rememberDevice=true 时把当前对端设备绑定到该成员，未来自动识别。</summary>
    public bool TrySetOperatorName(string operatorName, bool rememberDevice, out string error,
        int? expectedSessionId = null, (string Tool, string Id)? expectedDevice = null)
    {
        lock (_lock)
        {
            if (_remoteType == null || _activeSessionId == null)
            {
                error = "当前没有活跃的远程占用会话";
                return false;
            }

            if (expectedSessionId.HasValue && (expectedSessionId != _activeSessionId || _lastOperatorName != null))
            {
                error = "会话已变化，请重新确认当前连接。";
                return false;
            }

            var member = _settings.FindRosterMember(operatorName);
            if (member == null)
            {
                error = "请从管理员维护的成员名单中选择姓名。";
                return false;
            }

            var device = rememberDevice ? RememberableDevice(ConfirmedController(_peerCandidates)) : null;
            if (rememberDevice && expectedSessionId.HasValue && (device == null || device != expectedDevice))
            {
                error = "当前连接的远程设备已变化，请重新确认是否记住设备。";
                return false;
            }

            if (!SaveSessionOperator(_activeSessionId.Value, member, out error))
                return false;
            if (device is { } target)
                BindDevice(member, target);

            error = "";
            return true;
        }
    }

    public bool TryCorrectSessionOperator(int sessionId, string operatorName, out string error, bool completedOnly = false)
    {
        lock (_lock)
        {
            var member = _settings.FindRosterMember(operatorName);
            if (member == null)
            {
                error = "请从管理员维护的成员名单中选择姓名。";
                return false;
            }

            return SaveSessionOperator(sessionId, member, out error, completedOnly);
        }
    }

    private bool SaveSessionOperator(int sessionId, string member, out string error, bool completedOnly = false)
    {
        if (!_repo.UpdateOperator(sessionId, member, "manual", completedOnly))
        {
            error = completedOnly ? "只能补记已结束且仍存在的远控记录。" : "这条远控记录已不存在。";
            return false;
        }

        if (_activeSessionId == sessionId)
        {
            _lastOperatorName = member;
            _operatorSource = "manual";
        }
        error = "";
        return true;
    }

    public bool TryChangeMemberRoster(string name, bool add, out string error)
    {
        name = name.Trim();
        if (name.Length is < 2 or > 30 || name.Any(char.IsControl))
        {
            error = "姓名须为 2–30 个字符，不能包含控制字符。";
            return false;
        }

        lock (_lock)
        {
            var existing = _settings.FindRosterMember(name);
            if (add == (existing != null))
            {
                error = add ? "该成员已在名单中。" : "该成员已移出名单。";
                return false;
            }

            var previous = _settings.MemberRoster;
            _settings.MemberRoster = add ? [.. previous, name] : previous.Where(member => member != existing).ToArray();
            try { _settings.Save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _settings.MemberRoster = previous;
                Log.Error(ex, "Failed to save member roster");
                error = "无法保存成员名单，请检查设置目录的写入权限。";
                return false;
            }

            error = "";
            return true;
        }
    }

    private PeerCandidate? ConfirmedController(List<PeerCandidate> candidates)
    {
        var tools = GetActiveToolIds();
        if (tools.Count != 1) return null;
        var confirmed = candidates.Where(c => c.IsConfirmed).Take(2).ToArray();
        if (confirmed.Length != 1) return null;
        var candidate = confirmed[0];
        return string.Equals(tools[0], candidate.Tool, StringComparison.OrdinalIgnoreCase)
            && (!string.IsNullOrWhiteSpace(candidate.DeviceId) || !string.IsNullOrWhiteSpace(candidate.DeviceName))
            && !candidate.DeviceId.Contains('、')
            ? candidate : null;
    }

    private (string Tool, string Id)? RememberableDevice(PeerCandidate? controller)
    {
        if (_identityConflict || !_detectorHealthy || _detectionDisabled || !_settings.RemoteMonitorEnabled
            || _firstMiss != null || _lastDetection?.IsDetected != true || ConfirmedDevice(controller) is not { } device)
            return null;
        return FindBinding(device.Tool, device.Id) == null ? device : null;
    }

    private void BindDevice(string memberName, (string Tool, string Id) device)
    {
        _settings.MemberDevices.Add(new MemberDeviceBinding
        {
            MemberName = memberName,
            Tool = device.Tool,
            DeviceId = device.Id,
            Note = MemberDeviceBinding.LegacySelfRegistrationNote
        });

        _settings.Save();
        Log.Information("Bound device ({Tool}) {DeviceId} to member {Member}",
            device.Tool, UuFileOpenTracker.MaskDeviceId(device.Id), memberName);
    }

    public (string? Tool, string? DeviceId, string? DeviceName) GetActivePeer()
    {
        lock (_lock)
        {
            if (_activeSessionId == null) return (null, null, null);
            // 多工具同时活跃时没有唯一当前工具。
            var tools = GetActiveToolIds();
            return (tools.Count == 1 ? tools[0] : null, _peerDeviceId, _peerDeviceName);
        }
    }

    /// <summary>取置信度最高的候选作为本次会话的身份置信度与来源。</summary>
    private static (double Confidence, string? Source) BestConfidence(List<PeerCandidate> candidates)
    {
        var best = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.DeviceId) || !string.IsNullOrWhiteSpace(c.DeviceName))
            .OrderByDescending(c => c.Confidence)
            .FirstOrDefault();
        return best == null ? (0d, null) : (best.Confidence, best.Source);
    }

    private static (string Tool, string Id)? ConfirmedDevice(PeerCandidate? controller)
    {
        var id = controller?.DeviceId.Trim();
        return controller != null && !string.IsNullOrWhiteSpace(id) && !id.StartsWith("name:", StringComparison.OrdinalIgnoreCase)
            ? (controller.Tool, id) : null;
    }

    private string? MatchMember(List<PeerCandidate> candidates)
    {
        if (ConfirmedDevice(ConfirmedController(candidates)) is not { } device) return null;
        return MatchMember(device);
    }

    private string? MatchMember((string Tool, string Id) device)
    {
        var binding = FindBinding(device.Tool, device.Id);
        if (binding?.Note == MemberDeviceBinding.LegacySelfRegistrationNote) return null;
        return _settings.FindRosterMember(binding?.MemberName);
    }

    public (string[] Members, MemberDeviceBinding[] Bindings, List<RemoteSession> Observations) GetDeviceBindingState()
        => GetDeviceBindingState(out _);

    internal (string[] Members, MemberDeviceBinding[] Bindings, List<RemoteSession> Observations) GetDeviceBindingState(out List<RemoteSession> recent)
    {
        lock (_lock)
        {
            recent = _repo.GetRecentRemoteSessions(200);
            return (_settings.MemberRoster,
                _settings.MemberDevices.ToArray(),
                recent.Where(s => s.ConfirmedDeviceTool != null && s.ConfirmedDeviceId != null)
                    .DistinctBy(s => (s.ConfirmedDeviceTool!.ToUpperInvariant(), s.ConfirmedDeviceId!.ToUpperInvariant()))
                    .ToList());
        }
    }

    public bool TryChangeDeviceBinding(string tool, string id, string? name, bool remove, out string error)
    {
        lock (_lock)
        {
            var member = remove ? null : _settings.FindRosterMember(name);
            if (!remove && member == null)
            {
                error = "请从成员名单中选择姓名。";
                return false;
            }

            if (!remove && !GetDeviceBindingState().Observations.Any(s =>
                string.Equals(s.ConfirmedDeviceTool, tool, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.ConfirmedDeviceId, id, StringComparison.OrdinalIgnoreCase)))
            {
                error = "近期记录中没有该设备的确认信息，请刷新列表。";
                return false;
            }

            var previous = _settings.MemberDevices;
            var updated = previous.Where(b => !string.Equals(b.Tool, tool, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(b.DeviceId.Trim(), id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (remove && updated.Count == previous.Count)
            {
                error = "该设备的绑定已移除。";
                return false;
            }

            if (member != null)
                updated.Add(new MemberDeviceBinding { Tool = tool, DeviceId = id, MemberName = member });

            _settings.MemberDevices = updated;
            try { _settings.Save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _settings.MemberDevices = previous;
                Log.Error(ex, "Failed to save member device binding");
                error = "设备绑定保存失败，请检查设置目录的写入权限。";
                return false;
            }

            error = "";
            return true;
        }
    }

    private List<string> GetActiveToolIds()
        => (_lastPositiveDetection?.ActiveToolIds
            ?? _lastDetection?.ActiveToolIds
            ?? new List<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private MemberDeviceBinding? FindBinding(string tool, string deviceId)
        => _settings.MemberDevices?.FirstOrDefault(b =>
            !string.IsNullOrWhiteSpace(b.DeviceId)
            && !string.IsNullOrWhiteSpace(b.Tool)
            && string.Equals(b.DeviceId.Trim(), deviceId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(b.Tool, tool, StringComparison.OrdinalIgnoreCase));

    private static string? CombineIds(List<PeerCandidate> candidates)
    {
        var ids = candidates.Select(c => c.DeviceId)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
        if (ids.Count == 0) return null;
        return ids.Count <= 3
            ? string.Join("、", ids)
            : string.Join("、", ids.Take(3)) + $" 等{ids.Count}个";
    }

    private static string? CombineNames(List<PeerCandidate> candidates)
    {
        var names = candidates.Select(c => c.DeviceName)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
        return names.Count == 0 ? null : string.Join("、", names);
    }

    public int? GetActiveSessionId()
    {
        lock (_lock) return _activeSessionId;
    }

    /// <summary>
    /// 4.7.19：正常退出时主动结算当前会话。
    /// 旧代码退出前只是 Dispose 定时器，is_active=1 的行要等下次启动由 CleanupStaleSessions
    /// 用「启动时刻」草草收尾——这就是 end_reason 里有 358 条 app_restarted 的来源。
    /// </summary>
    public void Shutdown(string reason = "app_exit")
    {
        try
        {
            _monitorCts?.Cancel();

            var hadActive = false;
            lock (_lock)
            {
                long nowTicks = Stopwatch.GetTimestamp();
                CancelPendingUu("shutdown", nowTicks);
                hadActive = _activeSessionId != null;
                var checkpoint = _exitUuIdentity;
                UuRestartIdentity.Save(reason == "app_exit" && hadActive && _firstMiss == null && !_identityConflict
                    && _lastDetection?.IsDetected == true && _operatorSource == "auto"
                    && checkpoint != null && IsFreshUuObservation(checkpoint.Connection, nowTicks)
                    && _peerResolver.CurrentUuConnection is { } current && checkpoint.Matches(current)
                    && ConfirmedDevice(ConfirmedController(_peerCandidates)) is { Tool: "uuremote" } device
                    && UuRestartIdentity.Token(device.Id) == checkpoint.DeviceToken ? checkpoint : null);
            }

            // 不管本实例是否持有会话 id，都把遗留的 is_active=1 行结算掉：
            // 只有本服务写这张表，多结算一次没有副作用，但能避免「退出前一刻」的会话悬空到下次启动。
            _repo.EndAllActiveRemoteSessions(reason);
            if (hadActive)
                Log.Information("Remote monitor shutdown: active session closed as {Reason}", reason);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Remote monitor shutdown failed");
        }
    }

    public void Dispose()
    {
        _disposed = true;
        var cts = _monitorCts;
        _monitorCts = null;
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        _uuTraffic.Dispose();
        _uuPopup.Dispose();
        _uuFileTracker.Dispose();
        _sunloginPopups.Dispose();
    }
}

public class RemoteControlStatus
{
    public bool IsRemote { get; set; }
    public string? RemoteType { get; set; }
    public string? StartTime { get; set; }
    public int ElapsedSeconds { get; set; }
    public string ElapsedFormatted { get; set; } = "00:00:00";

    // Phase 2: new fields
    public string Status { get; set; } = "unknown"; // idle, occupied, unknown, error
    public string Source { get; set; } = "";
    public string Confidence { get; set; } = "";
    public string? OperatorName { get; set; }
    /// <summary>对端设备号（识别不到为空）。</summary>
    public string? PeerDeviceId { get; set; }
    /// <summary>对端设备备注名。</summary>
    public string? PeerDeviceName { get; set; }
    internal string? PeerPlatform { get; set; }
    internal string? UuAccountSuffix { get; set; }
    public string? ConfirmedDeviceLabel { get; set; }
    public (string Tool, string Id)? RememberableDevice { get; set; }
    internal bool HasConfirmedDevice { get; set; }
    /// <summary>控制端来源 IP（尽力采集，识别不到为空）。</summary>
    public string? PeerIp { get; set; }
    /// <summary>操作人来源：auto/manual/空。</summary>
    public string? OperatorSource { get; set; }
    /// <summary>身份识别置信度 0–1（≥0.8 自动确定，0.4–0.8 待确认，0 未识别）。</summary>
    public double PeerConfidence { get; set; }
    /// <summary>身份来源：ui/fingerprint/cli/local/空。</summary>
    public string? PeerSource { get; set; }
    public string? LastSeenAt { get; set; }
    internal long? SampledAtTick { get; set; }
    internal DateTimeOffset? LastSuccessfulSampleAt { get; set; }
    public string? ErrorMessage { get; set; }
    // Phase 3
    public List<string> MatchedSignals { get; set; } = new();
    public string? SunloginAgentStatus { get; set; }
    public string? Message { get; set; }

    /// <summary>远控工具显示名列表：会话中为被控的工具，空闲时为仅后台运行的工具。</summary>
    public List<string> RunningTools { get; set; } = new();

    /// <summary>当前同时处于"会话"状态的远控工具数量（占用态下 = RunningTools.Count）。</summary>
    public int ActiveToolCount { get; set; }
    /// <summary>是否检测到多个远控工具或同一工具的多个控制端。</summary>
    public bool Conflict { get; set; }
    public bool IdentityPending { get; set; }

    /// <summary>当前这次远程会话在 remote_sessions 里的 id（占用态才有值），用于把计算任务归属到这次会话。</summary>
    public int? ActiveSessionId { get; set; }
}
