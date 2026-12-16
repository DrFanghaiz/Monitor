using Monitor.App.Infrastructure.System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Models;
using Monitor.App.Repositories;
using Serilog;

namespace Monitor.App.Services;

/// <summary>
/// 根据白名单进程判断计算状态，同时采集整机资源指标。
/// 首次采样完成前为 unknown。
/// </summary>
public class ComputeMonitorService : IDisposable
{
    private readonly AppSettings _settings;
    private readonly RemoteMonitorService _remoteMonitor;
    private readonly CodeAttributionService _attribution;
    private readonly ComputeProcessTracker? _processTracker;
    private readonly object _lock = new();
    private readonly object _sampleLock = new();
    private DateTimeOffset? _lastSuccessfulSampleAt;
    private readonly int _processorCount = Environment.ProcessorCount;

    /// <summary>处理器基准频率（MHz）。注册表读取一次即可，运行中不会变化。</summary>
    private static readonly int CpuBaseMhz = ReadCpuBaseMhz();

    /// <summary>实时频率/温度/功耗。需要管理员权限，非提权时全部为 null（界面降级）。</summary>
    private readonly HardwareSensors _sensors = new();

    private CancellationTokenSource? _cts;
    private Task? _task;
    private bool _disposed;
    private bool _shuttingDown;
    private bool _samplingStopped;

    private ComputeInfo _status = new()
    {
        Status = "unknown",
        Message = "计算监控尚未完成首次采样"
    };

    // ---- 计算会话落库 ----
    private readonly IComputeSessionRepository _computeRepo;
    private int? _activeComputeSessionId;
    private DateTime _lastComputeTouchUtc;

    // ---- 4.7.19：计算会话的“去抖”参数 ----
    // 旧逻辑只要查到 1 个白名单进程就立刻开一条会话，python -c 这种 1~2 秒的瞬时进程会留下碎片：
    // 实测 370 条历史里 152 条时长 ≤2 秒、197 条进程数为 0（纯 CPU 高也算“在计算”）。
    // 现在要求「连续 3 次采样（2 秒/次）都命中」且「至少持续 6 秒」才落库，开始时间仍按首次命中的时刻算。
    private const int SessionConfirmSamples = 3;
    private const int SessionMinSeconds = 6;
    private DateTime? _pendingSince;
    private int _pendingSamples;
    private int _lastTrackedProcessCount = -1;
    private string? _lastTrackedTopProcess;
    private string? _lastTrackedEditor;
    private string? _lastTrackedProject;
    private readonly object _attrLock = new();
    private string? _lastAttr, _lastAttrOp, _lastAttrPeer, _lastAttrIp;
    // 归属“粘住”规则（4.7.9）：计算任务在开始时刻所属的那次远程会话会一直跟着它，
    // 典型场景是远程进来起算例后立刻断开远控——任务仍然算那次远程的，不能回退成本机。
    private int? _sessionRemoteId;
    private bool _sessionManualAttribution;
    private int? _attributionSessionId;

    // CPU 采样差值
    private ulong _prevIdle, _prevKernel, _prevUser;
    private bool _hasPrevCpu;

    // 进程启动时间参与缓存键，PID 复用时不会借用旧进程的读数。
    private Dictionary<(int Pid, long StartTicks), long> _prevProcessTicks = new();
    private Dictionary<(int Pid, long StartTicks), (PythonScriptReader.Entry? Entry, string? Conda)> _pythonMetadata = new();
    private IReadOnlyList<DriveReading> _drives = [];
    private long? _drivesCheckedAt;
    /// <summary>用于识别计算任务来源的 IDE 和编辑器进程。</summary>
    private static readonly HashSet<string> EditorProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "pycharm64", "pycharm", "idea64", "idea", "goland64", "webstorm64", "clion64",
        "rider64", "studio64", "rubymine64", "phpstorm64", "datagrip64",
        "code", "code-insiders", "cursor", "devenv", "sublime_text", "notepad++", "vim", "gvim",
        // 4.7.9：公用机上常见的“新式”宿主也算 IDE——Antigravity(Google)、Codex(OpenAI CLI)、
        // Windsurf、Zed。它们既可能是任务进程的父进程（卡片上要显示“用哪个 IDE 跑的”），
        // 也会自己吃掉 CPU（索引/推理），不能因此把机器判成“正在计算”。
        "antigravity", "antigravity64", "codex", "windsurf", "windsurf64", "zed"
    };
    private DateTime _prevSampleTime;

    public ComputeMonitorService(AppSettings settings, IComputeSessionRepository computeRepo,
        RemoteMonitorService remoteMonitor, CodeAttributionService attribution, ComputeProcessTracker? processTracker = null)
    {
        _settings = settings;
        _computeRepo = computeRepo;
        _remoteMonitor = remoteMonitor;
        _attribution = attribution;
        _processTracker = processTracker;
    }

    public void StartAsync(CancellationToken token = default)
    {
        if (_task != null) return;
        try { _computeRepo.EndAllActiveComputeSessions(); }
        catch (Exception ex) { Log.Warning(ex, "清理未结束的计算会话失败"); }
        _cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _task = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public async Task StopAsync(CancellationToken token = default)
    {
        if (_cts != null)
            await _cts.CancelAsync();
        if (_task != null)
            await _task.WaitAsync(token);
        lock (_sampleLock) _samplingStopped = true;
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _settings.ComputeMonitorInterval));
        using var timer = new PeriodicTimer(interval);
        try
        {
            do
            {
                try { Sample(); }
                catch (Exception ex)
                {
                    if (SetError(ex.Message)) Log.Warning(ex, "Compute monitoring sampling failed");
                }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>执行一次采样，更新状态。</summary>
    public ComputeInfo Sample()
    {
        lock (_sampleLock)
        {
            if (_samplingStopped)
            {
                lock (_lock) return _status;
            }

            // 4.7.7 审计 P2-3：采样耗时超过 500ms 说明又有人在同步枚举全系统进程，
            // 记一条日志，方便以后复盘 UI 卡顿（只在异常时写，不刷屏）。
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                return SampleCore();
            }
            finally
            {
                sw.Stop();
                if (sw.ElapsedMilliseconds > 500)
                    Log.Debug("计算采样耗时过长: {Elapsed}ms", sw.ElapsedMilliseconds);
            }
        }
    }

    private ComputeInfo SampleCore()
    {
        if (!_settings.ComputeMonitorEnabled)
        {
            _pythonMetadata.Clear();
            _prevProcessTicks.Clear();
            _prevSampleTime = default;
            var off = new ComputeInfo
            {
                Status = "disabled",
                IsBusy = false,
                Message = "计算监控已在设置中关闭",
                CheckedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
            _processTracker?.Observe(off.Processes, DateTime.UtcNow, new RemoteControlStatus());
            TrackSession(off);
            lock (_lock) { _status = off; }
            return off;
        }

        var remoteSnapshot = _remoteMonitor.GetStatus();
        var observedUtc = DateTime.UtcNow;
        var now = observedUtc.ToLocalTime();

        // ---- 整机 CPU ----
        double cpuPercent = 0;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            var idleTicks = ToUInt64(idle);
            var kernelTicks = ToUInt64(kernel);
            var userTicks = ToUInt64(user);

            if (_hasPrevCpu)
            {
                var dIdle = idleTicks - _prevIdle;
                var dKernel = kernelTicks - _prevKernel;
                var dUser = userTicks - _prevUser;
                var dTotal = dKernel + dUser; // kernel 已包含 idle
                if (dTotal > 0)
                    cpuPercent = Math.Max(0, Math.Min(100, (dTotal - (double)dIdle) / dTotal * 100));
            }
            _prevIdle = idleTicks; _prevKernel = kernelTicks; _prevUser = userTicks;
            _hasPrevCpu = true;
        }

        // ---- 内存 ----
        double memPercent = 0, totalMb = 0, usedMb = 0;
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            memPercent = mem.dwMemoryLoad;
            totalMb = mem.ullTotalPhys / 1024.0 / 1024.0;
            usedMb = (mem.ullTotalPhys - mem.ullAvailPhys) / 1024.0 / 1024.0;
        }

        // 4.7.27：内存三项统一取 LHM（已用 + 可用 = 总量）。GlobalMemoryStatusEx 的「总量」
        // 和 LHM 的 Memory Used/Available 差几百 MB，两套数并排显示会自相矛盾。
        if (_sensors.MemoryUsedMb is { } lhmUsed && _sensors.MemoryAvailableMb is { } lhmAvail && lhmUsed + lhmAvail > 0)
        {
            usedMb = lhmUsed;
            totalMb = lhmUsed + lhmAvail;
            memPercent = Math.Round(lhmUsed * 100.0 / totalMb, 1);
        }

        // ---- 重任务进程 ----
        var whitelist = new HashSet<string>(_settings.ComputeJobProcesses ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var jobs = new List<JobProcessInfo>();
        var currentTicks = new Dictionary<(int Pid, long StartTicks), long>();
        var pythonMetadata = new Dictionary<(int Pid, long StartTicks), (PythonScriptReader.Entry? Entry, string? Conda)>();
        var wallSeconds = _prevSampleTime == default ? 0 : (now - _prevSampleTime).TotalSeconds;
        var processes = Process.GetProcesses();
        try
        {
            foreach (var p in processes)
            {
                try
                {
                    var name = p.ProcessName;
                    if (!whitelist.Contains(name)) continue;

                    double workingSetMb = 0;
                    try { workingSetMb = p.WorkingSet64 / 1024.0 / 1024.0; } catch { }

                    string? startStr = null;
                    int elapsed = 0;
                    string elapsedFmt = "00:00:00";
                    DateTime? startTime = null;
                    try { startTime = p.StartTime; } catch { }
                    if (startTime.HasValue)
                    {
                        startStr = startTime.Value.ToString("yyyy-MM-dd HH:mm:ss");
                        var span = now - startTime.Value;
                        if (span.TotalSeconds >= 0)
                        {
                            elapsed = (int)span.TotalSeconds;
                            elapsedFmt = TimeFormat.FormatDuration(elapsed);
                        }
                    }

                    var startTicks = startTime?.ToUniversalTime().Ticks;
                    var isPython = PythonScriptReader.IsPython(name);
                    PythonScriptReader.Entry? entry = null;
                    string? conda = null;
                    double procCpu = 0;
                    if (startTicks is { } ticksUtc)
                    {
                        var identity = (p.Id, ticksUtc);
                        if (isPython)
                        {
                            if (!_pythonMetadata.TryGetValue(identity, out var previousMetadata))
                                previousMetadata = (PythonScriptReader.Read(p.Id, ticksUtc), ReadCondaEnvironment(p, name));
                            pythonMetadata[identity] = previousMetadata;
                            (entry, conda) = previousMetadata;
                            // 仅排除已明确识别的语言服务，未知入口和内核仍按白名单保护。
                            if (entry?.IsLanguageService == true) continue;
                        }

                        long? ticks = null;
                        try { ticks = p.TotalProcessorTime.Ticks; } catch { }
                        if (ticks is long measured)
                        {
                            currentTicks[identity] = measured;
                            if (wallSeconds > 0 && _prevProcessTicks.TryGetValue(identity, out var priorCpuTicks) && measured >= priorCpuTicks)
                            {
                                var deltaSeconds = (measured - priorCpuTicks) / (double)TimeSpan.TicksPerSecond;
                                procCpu = Math.Min(100, deltaSeconds / (wallSeconds * _processorCount) * 100);
                            }
                        }
                    }
                    else if (isPython)
                    {
                        conda = ReadCondaEnvironment(p, name);
                    }

                    jobs.Add(new JobProcessInfo
                    {
                        Pid = p.Id,
                        Name = name,
                        ScriptName = entry?.Script,
                        ModuleName = entry?.Module,
                        EntryUnconfirmed = isPython && (entry?.NeedsConfirmation ?? true),
                        CondaEnvironment = conda,
                        StartTimeUtcTicks = startTicks,
                        CpuPercent = Math.Round(procCpu, 1),
                        WorkingSetMb = Math.Round(workingSetMb, 1),
                        StartTime = startStr,
                        ElapsedSeconds = elapsed,
                        ElapsedFormatted = elapsedFmt
                    });
                }
                catch { /* 进程已退出或无权限，忽略 */ }
            }
            if (jobs.Count > 0) ResolveEditors(jobs, processes);
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }

        _prevProcessTicks = currentTicks;
        _prevSampleTime = now;
        _pythonMetadata = pythonMetadata;

        jobs = jobs.OrderByDescending(j => j.CpuPercent).ThenByDescending(j => j.WorkingSetMb).ToList();

        var busy = jobs.Count > 0;
        var message = busy ? $"检测到 {jobs.Count} 个计算任务进程" : "未检测到计算任务";

        // 频率/温度/功耗：LHM 每次 Update 会读驱动，放在后台采样线程里做（本方法就在后台线程）。
        _sensors.Update();
        var diskTick = Environment.TickCount64;
        if (_drivesCheckedAt is not long previous || diskTick - previous >= 30_000)
        {
            var readings = new List<DriveReading>();
            System.IO.DriveInfo[] drives;
            try { drives = System.IO.DriveInfo.GetDrives(); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                Log.Debug("暂无法枚举本地磁盘");
                drives = [];
            }
            foreach (var drive in drives)
            {
                try
                {
                    if (drive.DriveType == System.IO.DriveType.Fixed && drive.IsReady)
                        readings.Add(new(drive.Name.TrimEnd('\\'), drive.AvailableFreeSpace, drive.TotalSize));
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    Log.Debug("暂无法读取磁盘 {Drive} 的余量", drive.Name);
                }
            }
            _drives = readings;
            _drivesCheckedAt = diskTick;
        }

        var info = new ComputeInfo
        {
            Status = busy ? "busy" : "idle",
            CpuFrequencyMhz = _sensors.FrequencyMhz ?? 0,
            CpuTemperatureC = _sensors.TemperatureC,
            CpuPowerW = _sensors.PowerW,
            CpuName = _sensors.CpuName,
            CpuCoreCount = _sensors.CoreCount,
            MemAvailableMb = _sensors.MemoryAvailableMb,
            GpuName = _sensors.GpuName,
            GpuLoadPercent = _sensors.GpuLoadPercent,
            GpuTemperatureC = _sensors.GpuTemperatureC,
            GpuPowerW = _sensors.GpuPowerW,
            GpuMemoryUsedMb = _sensors.GpuMemoryUsedMb,
            GpuMemoryTotalMb = _sensors.GpuMemoryTotalMb,
            Gpus = _sensors.Gpus,
            Drives = _drives,
            IsBusy = busy,
            CpuUsagePercent = Math.Round(cpuPercent, 1),
            MemoryUsagePercent = Math.Round(memPercent, 1),
            TotalMemoryUsedMb = Math.Round(usedMb, 0),
            TotalMemoryMb = Math.Round(totalMb, 0),
            ProcessCount = jobs.Count,
            Processes = jobs,
            Message = message,
            CheckedAt = now.ToString("yyyy-MM-dd HH:mm:ss"),
            ErrorMessage = null,
            LocalUserName = Environment.UserName
        };

        _processTracker?.Observe(info.Processes, observedUtc, remoteSnapshot);
        TrackSession(info);

        lock (_lock)
        {
            info.SampledAtTick = Environment.TickCount64;
            _lastSuccessfulSampleAt = DateTimeOffset.UtcNow;
            _status = info;
        }
        return info;
    }

    /// <summary>根据采样结果维护“计算会话”的开始/结束与进程信息。</summary>
    private void TrackSession(ComputeInfo info)
    {
        lock (_attrLock)
        {
            if (_shuttingDown) return;
            var topJob = info.Processes?.FirstOrDefault();
            var top = topJob?.Name;
            var editor = topJob?.Editor;
            var project = topJob?.Project;

            var hasJobs = (info.Processes?.Count ?? 0) > 0;

            if (hasJobs)
            {
                if (_activeComputeSessionId == null)
                {
                    if (_pendingSince == null)
                        ResetAttribution();
                    _pendingSince ??= DateTime.Now;
                    RefreshAttribution();
                    _pendingSamples++;
                    var waited = (DateTime.Now - _pendingSince.Value).TotalSeconds;
                    if (_pendingSamples < SessionConfirmSamples || waited < SessionMinSeconds)
                    {
                        // 观察期内：先不落库，避免瞬时进程留下碎片。
                        return;
                    }

                    var startAt = _pendingSince.Value;
                    _activeComputeSessionId = _computeRepo.AddComputeSession(info.ProcessCount, top, editor, project, startAt);
                    _pendingSince = null;
                    _pendingSamples = 0;
                    _lastTrackedProcessCount = info.ProcessCount;
                    _lastTrackedTopProcess = top;
                    _lastTrackedEditor = editor;
                    _lastTrackedProject = project;
                    _lastComputeTouchUtc = DateTime.UtcNow;
                    Log.Information("Compute session started: id={Id}, processes={Count}, top={Top}, editor={Editor}, project={Project}",
                        _activeComputeSessionId, info.ProcessCount, top, editor, project);
                }
                else if (info.ProcessCount != _lastTrackedProcessCount
                         || !string.Equals(top, _lastTrackedTopProcess, StringComparison.OrdinalIgnoreCase)
                         // IDE / 项目名常常比进程晚一步才认得出来（窗口标题后设），必须跟着刷新，
                         // 否则整段会话会一直挂着“未知 IDE · 未识别项目”
                         || !string.Equals(editor, _lastTrackedEditor, StringComparison.OrdinalIgnoreCase)
                         || !string.Equals(project, _lastTrackedProject, StringComparison.OrdinalIgnoreCase))
                {
                    _computeRepo.UpdateComputeSession(_activeComputeSessionId.Value, info.ProcessCount, top, editor, project);
                    _lastTrackedProcessCount = info.ProcessCount;
                    _lastTrackedTopProcess = top;
                    _lastTrackedEditor = editor;
                    _lastTrackedProject = project;
                }
                RefreshAttribution();
                PersistInitialAttribution();
                if ((DateTime.UtcNow - _lastComputeTouchUtc).TotalSeconds >= 20)
                {
                    _computeRepo.TouchComputeSession(_activeComputeSessionId.Value);
                    _lastComputeTouchUtc = DateTime.UtcNow;
                }
            }
            else
            {
                _pendingSince = null;
                _pendingSamples = 0;
                if (_activeComputeSessionId == null)
                {
                    if (!info.IsBusy) ResetAttribution();
                    return;
                }
                _computeRepo.EndComputeSession(_activeComputeSessionId.Value);
                Log.Information("Compute session ended: id={Id}", _activeComputeSessionId);
                _activeComputeSessionId = null;
                _lastTrackedProcessCount = -1;
                _lastTrackedTopProcess = null;
                _lastTrackedEditor = null;
                _lastTrackedProject = null;
                ResetAttribution();
            }
        }
    }

    private void ResetAttribution()
    {
        _lastAttr = _lastAttrOp = _lastAttrPeer = _lastAttrIp = null;
        _sessionRemoteId = null;
        _sessionManualAttribution = false;
        _attributionSessionId = null;
        _attribution.Clear();
    }

    private void RefreshAttribution()
    {
        var remote = _remoteMonitor.GetStatus();
        var (manualAttr, manualOperator) = _attribution.Get();
        if (manualAttr != null)
        {
            if (_sessionManualAttribution && manualAttr == _lastAttr && manualOperator == _lastAttrOp)
                return;
            SyncAttribution(manualAttr, manualOperator,
                manualAttr == "remote" ? remote.PeerDeviceName : null,
                manualAttr == "remote" ? remote.PeerIp : null,
                manualAttr == "remote" ? remote.ActiveSessionId : null, manual: true);
        }
        else if (remote.IsRemote)
            SyncAttribution("remote", remote.OperatorName, remote.PeerDeviceName, remote.PeerIp, remote.ActiveSessionId);
        else if (remote.Status is "unknown" or "initializing" or "error" or "disabled")
            SyncAttribution("unknown", null, null, null);
        else
            SyncAttribution("local", null, null, null);
    }

    private void PersistInitialAttribution()
    {
        if (!_activeComputeSessionId.HasValue || _activeComputeSessionId == _attributionSessionId) return;
        _computeRepo.UpdateComputeAttribution(_activeComputeSessionId.Value, _lastAttr ?? "unknown",
            _lastAttrOp, _lastAttrPeer, _lastAttrIp, _sessionRemoteId);
        _attributionSessionId = _activeComputeSessionId;
    }

    /// <summary>自动归属固定在任务起点的会话；仅同一远程会话可补充身份，人工改签可覆盖。</summary>
    public void SyncAttribution(string attribution, string? operatorName, string? peerDeviceName,
        string? peerIp, int? remoteSessionId = null, bool manual = false)
    {
        lock (_attrLock)
        {
            var tracked = _activeComputeSessionId.HasValue || _pendingSince.HasValue;
            if (!manual && tracked && _lastAttr != null)
            {
                bool resolvingPending = _pendingSince.HasValue && _lastAttr == "unknown"
                    && attribution is "remote" or "local";
                bool sameRemoteSession = _lastAttr == "remote" && attribution == "remote"
                    && _sessionRemoteId == remoteSessionId;
                if (_sessionManualAttribution || (!resolvingPending && !sameRemoteSession))
                    return;
                // 自动补全只填缺失的操作人；更改已知归属必须由人工改签。
                if (!string.IsNullOrWhiteSpace(_lastAttrOp)) operatorName = _lastAttrOp;
                if (string.IsNullOrWhiteSpace(peerDeviceName)) peerDeviceName = _lastAttrPeer;
                if (string.IsNullOrWhiteSpace(peerIp)) peerIp = _lastAttrIp;
            }

            if (attribution == _lastAttr && operatorName == _lastAttrOp
                && peerDeviceName == _lastAttrPeer && peerIp == _lastAttrIp
                && remoteSessionId == _sessionRemoteId && manual == _sessionManualAttribution
                && _activeComputeSessionId == _attributionSessionId)
                return;

            if (_activeComputeSessionId.HasValue)
            {
                _computeRepo.UpdateComputeAttribution(_activeComputeSessionId.Value, attribution, operatorName,
                    peerDeviceName, peerIp, remoteSessionId);
                _attributionSessionId = _activeComputeSessionId;
            }
            _lastAttr = attribution;
            _lastAttrOp = operatorName;
            _lastAttrPeer = peerDeviceName;
            _lastAttrIp = peerIp;
            _sessionRemoteId = remoteSessionId;
            _sessionManualAttribution = manual;
        }
    }

    internal bool HasBusySnapshot
    {
        get { lock (_lock) return _status.IsBusy; }
    }

    // 标题栏、胶囊等只需当前采样，不复制进程列表，也不触发归属回写。
    internal ComputeInfo GetSummary()
    {
        lock (_lock)
        {
            return new ComputeInfo
            {
                Status = _status.Status,
                IsBusy = _status.IsBusy,
                ProcessCount = _status.ProcessCount,
                CpuUsagePercent = _status.CpuUsagePercent,
                MemoryUsagePercent = _status.MemoryUsagePercent,
                Gpus = _status.Gpus,
                SampledAtTick = _status.SampledAtTick,
                LastSuccessfulSampleAt = _lastSuccessfulSampleAt,
                ErrorMessage = _status.ErrorMessage
            };
        }
    }

    public ComputeInfo GetStatus()
    {
        ComputeInfo snapshot;
        lock (_lock)
        {
            snapshot = new ComputeInfo
            {
                Status = _status.Status,
                IsBusy = _status.IsBusy,
                CpuUsagePercent = _status.CpuUsagePercent,
                CpuFrequencyMhz = _status.CpuFrequencyMhz,
                CpuBaseMhz = CpuBaseMhz,
                CpuTemperatureC = _status.CpuTemperatureC,
                CpuPowerW = _status.CpuPowerW,
                CpuName = _status.CpuName,
                CpuCoreCount = _status.CpuCoreCount,
                // 用快照算差值，而不是再读一次传感器：否则「已用 + 可用 = 总量」在两次采样之间会差几十 MB。
                MemAvailableMb = _status.TotalMemoryMb - _status.TotalMemoryUsedMb,
                GpuName = _status.GpuName,
                GpuLoadPercent = _status.GpuLoadPercent,
                GpuTemperatureC = _status.GpuTemperatureC,
                GpuPowerW = _status.GpuPowerW,
                GpuMemoryUsedMb = _status.GpuMemoryUsedMb,
                GpuMemoryTotalMb = _status.GpuMemoryTotalMb,
                Gpus = _status.Gpus,
                Drives = _status.Drives,
                MemoryUsagePercent = _status.MemoryUsagePercent,
                TotalMemoryUsedMb = _status.TotalMemoryUsedMb,
                TotalMemoryMb = _status.TotalMemoryMb,
                ProcessCount = _status.ProcessCount,
                Processes = _status.Processes.Select(p => new JobProcessInfo
                {
                    Pid = p.Pid, Name = p.Name, ScriptName = p.ScriptName, ModuleName = p.ModuleName, EntryUnconfirmed = p.EntryUnconfirmed,
                    CondaEnvironment = p.CondaEnvironment, StartTimeUtcTicks = p.StartTimeUtcTicks,
                    OwnerStatus = p.OwnerStatus, OwnerName = p.OwnerName, CpuPercent = p.CpuPercent,
                    WorkingSetMb = p.WorkingSetMb, StartTime = p.StartTime, ElapsedSeconds = p.ElapsedSeconds,
                    ElapsedFormatted = p.ElapsedFormatted, Editor = p.Editor, Project = p.Project
                }).ToList(),
                Message = _status.Message,
                CheckedAt = _status.CheckedAt,
                SampledAtTick = _status.SampledAtTick,
                LastSuccessfulSampleAt = _lastSuccessfulSampleAt,
                ErrorMessage = _status.ErrorMessage,
                LocalUserName = _status.LocalUserName
            };
        }
        _processTracker?.ApplyOwners(snapshot.Processes);
        lock (_attrLock)
        {
            if (snapshot.IsBusy)
            {
                if (!_shuttingDown)
                {
                    RefreshAttribution();
                    PersistInitialAttribution();
                }
                snapshot.Attribution = _lastAttr ?? "unknown";
                snapshot.AttributedOperator = _lastAttrOp;
                snapshot.AttributionNote = _sessionManualAttribution ? "手动改签"
                    : _lastAttr == "remote" ? "任务开始时的远程会话"
                    : _lastAttr == "local" ? "任务开始时无远程会话" : "任务开始时来源未确认";
            }
        }
        return snapshot;
    }

    public bool TrySetProcessOwner(int pid, long startTicks, string? name, out string error)
    {
        if (_processTracker == null) { error = "进程归属记录不可用"; return false; }
        var member = name == null ? null : _settings.FindRosterMember(name);
        if (name != null && member == null)
        {
            error = "请从管理员维护的成员名单中选择使用人。";
            return false;
        }
        return _processTracker.TrySetOwner(pid, startTicks, member, out error);
    }

    /// <summary>
    /// 读处理器基准频率。注册表 `HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0` 的 `~MHz`
    /// 是 DWORD，属于零依赖读取；WMI 需要额外引入 System.Management，收益不值得。
    /// </summary>
    private static int ReadCpuBaseMhz()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int mhz && mhz > 0) return mhz;
        }
        catch
        {
            // 读不到就让界面只显示核数，不影响其它字段。
        }
        return 0;
    }

    private bool SetError(string message)
    {
        lock (_lock)
        {
            var changed = _status.Status != "error" || _status.ErrorMessage != message;
            _status = new ComputeInfo
            {
                Status = "error",
                IsBusy = false,
                ErrorMessage = message,
                Message = $"计算监控采样失败: {message}",
                CheckedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
            return changed;
        }
    }

    // ---- P/Invoke ----
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private static string? ReadCondaEnvironment(Process process, string name)
    {
        if (!PythonScriptReader.IsPython(name)) return null;

        string? executable;
        try { executable = process.MainModule?.FileName; }
        catch (System.ComponentModel.Win32Exception) { return null; } // 系统可能限制读取其他账户的进程
        catch (InvalidOperationException) { return null; } // 采样期间进程已退出

        var prefix = Path.GetDirectoryName(executable);
        if (prefix == null || !File.Exists(Path.Combine(prefix, "conda-meta", "history"))) return null;
        var label = Path.GetFileName(prefix);
        return string.IsNullOrEmpty(label) ? null : label;
    }

    // ---------------- 编辑器 / 项目识别 ----------------

    private sealed record ProcNode(string Name, string? Title, int ParentPid);

    // 仅在本轮内共享父进程和窗口标题。不同轮次不能沿用 PID 对应关系。
    private static void ResolveEditors(List<JobProcessInfo> jobs, Process[] processes)
    {
        var byPid = processes.ToDictionary(p => p.Id);
        var table = new Dictionary<int, ProcNode>();
        foreach (var job in jobs)
        {
            var current = job.Pid;
            for (var depth = 0; depth < 8 && current > 0; depth++)
            {
                if (!table.TryGetValue(current, out var node))
                {
                    if (!byPid.TryGetValue(current, out var process)) break;
                    string name;
                    try { name = process.ProcessName; }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        Log.Debug("Parent process {Pid} unavailable: {Reason}", current, ex.GetType().Name);
                        break;
                    }
                    string? title = null;
                    if (EditorProcesses.Contains(name))
                    {
                        try { title = process.MainWindowTitle; }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                        {
                            Log.Debug("Editor title unavailable for process {Pid}: {Reason}", current, ex.GetType().Name);
                        }
                    }
                    node = new ProcNode(name, title, GetParentPid(current));
                    table.Add(current, node);
                }
                if (depth > 0 && EditorProcesses.Contains(node.Name))
                {
                    job.Editor = EditorDisplay(node.Name);
                    job.Project = ParseProject(node.Title, job.Editor);
                    break;
                }
                current = node.ParentPid;
            }
        }
    }

    private static string EditorDisplay(string name) => name.ToLowerInvariant() switch
    {
        "pycharm64" or "pycharm" => "PyCharm",
        "idea64" or "idea" => "IntelliJ IDEA",
        "goland64" => "GoLand",
        "webstorm64" => "WebStorm",
        "clion64" => "CLion",
        "rider64" => "Rider",
        "studio64" => "Android Studio",
        "rubymine64" => "RubyMine",
        "phpstorm64" => "PhpStorm",
        "datagrip64" => "DataGrip",
        "code" or "code-insiders" => "VS Code",
        "cursor" => "Cursor",
        "devenv" => "Visual Studio",
        "sublime_text" => "Sublime Text",
        "notepad++" => "Notepad++",
        "vim" or "gvim" => "Vim",
        "antigravity" or "antigravity64" => "Antigravity",
        "codex" => "Codex",
        "windsurf" or "windsurf64" => "Windsurf",
        "zed" => "Zed",
        _ => name
    };

    /// <summary>
    /// 从编辑器窗口标题解析项目名：
    /// PyCharm: "project – file.py – PyCharm"；VS Code: "file.py - project - Visual Studio Code"。
    /// 解析不出时返回 null，由界面显示“—”。
    /// </summary>
    private static string? ParseProject(string? title, string editorDisplay)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var parts = title.Split(new[] { " - ", " – ", " — ", " | " }, StringSplitOptions.RemoveEmptyEntries)
                         .Select(p => p.Trim())
                         .Where(p => p.Length > 0)
                         .ToList();
        if (parts.Count == 0) return null;

        if (parts.Count > 1 && parts[^1].Contains(editorDisplay, StringComparison.OrdinalIgnoreCase))
            parts.RemoveAt(parts.Count - 1);
        if (parts.Count == 0) return null;

        static bool LooksLikeFile(string s)
            => s.Contains('.') && !s.Contains(' ') && s.Length < 80;

        var candidate = LooksLikeFile(parts[0]) && parts.Count > 1 ? parts[1] : parts[0];
        candidate = candidate.Trim();
        var slash = candidate.LastIndexOfAny(new[] { '/', '\\' });
        if (slash >= 0 && slash < candidate.Length - 1) candidate = candidate[(slash + 1)..];
        // 控制台类进程的“窗口标题”其实是可执行文件路径，解析出来会是 pycharm64.exe 这种名字，
        // 当项目名显示没有意义，直接当作未识别（界面显示“未识别项目”）。
        if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        return string.IsNullOrWhiteSpace(candidate) ? null : candidate;
    }

    private static int GetParentPid(int pid)
    {
        var handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero) return 0;
        try
        {
            var info = new PROCESS_BASIC_INFORMATION();
            var status = NtQueryInformationProcess(handle, 0, ref info,
                Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
            return status == 0 ? info.InheritedFromUniqueProcessId.ToInt32() : 0;
        }
        catch { return 0; }
        finally { CloseHandle(handle); }
    }

    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr handle, int cls,
        ref PROCESS_BASIC_INFORMATION info, int len, out int returnLength);

    /// <summary>
    /// 4.7.19：退出时结算正在进行的计算会话，避免 is_active=1 的行悬空到下次启动。
    /// </summary>
    public void Shutdown(string reason = "app_exit")
    {
        try
        {
            _cts?.Cancel();
            lock (_attrLock)
            {
                _shuttingDown = true;
                if (_activeComputeSessionId.HasValue)
                    _computeRepo.EndComputeSession(_activeComputeSessionId.Value);
                _activeComputeSessionId = null;
                _pendingSince = null;
                _pendingSamples = 0;
                ResetAttribution();
            }
            Log.Information("Compute monitor shutdown ({Reason})", reason);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Compute monitor shutdown failed");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        try { _sensors.Dispose(); } catch { }
    }
}
