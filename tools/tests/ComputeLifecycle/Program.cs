using System.IO.Compression;
using System.Reflection;
using Dapper;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.Database;
using Monitor.App.Infrastructure.System;
using Monitor.App.Models;
using Monitor.App.Repositories;
using Monitor.App.Services;

const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
void Set(object obj, string name, object? value) => obj.GetType().GetField(name, fields)!.SetValue(obj, value);
void Tick(RemoteMonitorService service) => service.GetType().GetMethod("CheckAndUpdate", fields)!.Invoke(service, [false]);
void Track(ComputeMonitorService service, ComputeInfo info)
{
    service.GetType().GetMethod("TrackSession", fields)!.Invoke(service, [info]);
    info.SampledAtTick = Environment.TickCount64;
    Set(service, "_status", info);
}
void Confirm(ComputeMonitorService service, ComputeInfo info)
{
    Track(service, info);
    Set(service, "_pendingSince", DateTime.Now.AddSeconds(-8));
    Set(service, "_pendingSamples", 2);
    Track(service, info);
}
PeerCandidate Peer(string id) => new("uuremote", id, id + "-device", 1, "ui") { IsConfirmed = true };
ComputeInfo Job() => new() { IsBusy = true, Status = "busy", ProcessCount = 1,
    Processes = [new() { Pid = 123, Name = "python", Editor = "PyCharm", Project = "fixture" }] };
void Connect(string id)
{
    ProcessDetector.Result = new();
    PeerIdentityResolver.Initial = [Peer(id)];
    PeerIdentityResolver.Late = [Peer(id)];
}
void Disconnect(RemoteMonitorService service)
{
    ProcessDetector.Result = new() { IsDetected = false };
    Tick(service); Tick(service);
}
int passed = 0, failed = 0;
void Check(string name, bool ok)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
}

Check("Python reports the entry basename without its path or following arguments",
    PythonScriptReader.FromCommandLine("""
        "C:\env root\python.exe" -u -X "pycache_prefix=C:\private cache" "D:\private work\求解.py" --input other.py
        """) == "求解.py");
Check("Python accepts clustered flags and attached warnings before the entry file",
    PythonScriptReader.FromCommandLine("""python.exe -IB -Wignore --check-hash-based-pycs always sub/run.pyw""") == "run.pyw");
Check("Python interactive, module and worker runs do not guess an entry file",
    new[] { """python.exe -c "print('fake.py')" unrelated.py""", "python.exe -m ipykernel_launcher -f unrelated.py",
        "python.exe -", "python.exe --unknown test.py", "python.exe" }
    .All(commandLine => PythonScriptReader.FromCommandLine(commandLine) == null));
Check("PyCharm resolves --file and does not mistake a debugger or module for the entry file",
    PythonScriptReader.FromCommandLine("""
        python.exe -X dev "C:\PyCharm\helpers\pydev\pydevd.py" --multiprocess --client 127.0.0.1 --port 1234 --file "D:\private work\prepare.py"
        """) == "prepare.py"
    && PythonScriptReader.FromCommandLine("""
        python.exe "C:\PyCharm\helpers\pydev\pydevd.py" --module --file private.module
        """) == null);
Check("VS Code resolves the launcher and debugger targets",
    PythonScriptReader.FromCommandLine("""
        python.exe "C:\extensions\bundled\libs\debugpy\launcher" 55000 -- "D:\private work\train.py" --other ignored.py
        """) == "train.py"
    && PythonScriptReader.FromCommandLine("""
        python.exe -X frozen_modules=off "C:\extensions\bundled\libs\debugpy" --connect 127.0.0.1:55000 --adapter-access-token secret "D:\private work\simulate.py"
        """) == "simulate.py");
Check("debugpy module and inline launches stay unreported as files",
    PythonScriptReader.FromCommandLine("""python.exe -m debugpy --listen localhost:5678 -m package.""") == null
    && PythonScriptReader.FromCommandLine("""python.exe -m debugpy --listen localhost:5678 -c "run.py" """) == null);

Check("Python module launch records an entry without mislabelling it as a file",
    PythonScriptReader.ParseEntry("python -m pytest test.py") is { Script: null, Module: "pytest", NeedsConfirmation: false });
Check("clustered flags and debugger launches resolve the actual module",
    PythonScriptReader.ParseEntry("python -Imtorch.distributed.run --nproc_per_node=2 run.py")?.Module == "torch.distributed.run"
    && PythonScriptReader.ParseEntry("python -m debugpy --listen localhost:5678 -m package.worker")?.Module == "package.worker"
    && PythonScriptReader.ParseEntry("python C:/pydev/pydevd.py --module --file package.worker")?.Module == "package.worker");
Check("a module field never contains an argument or a filesystem path",
    PythonScriptReader.ParseEntry("python -m ../private.py") == null
    && PythonScriptReader.ParseEntry("python -m package..worker") == null);
Check("recognised language services are distinct from a potentially active Jupyter kernel",
    PythonScriptReader.ParseEntry("python -m pylsp") is { IsLanguageService: true }
    && PythonScriptReader.ParseEntry("python -m ipykernel_launcher -f secret.json") is
        { IsLanguageService: false, NeedsConfirmation: true });
Check("GPU and disk readings distinguish true zero free space from unavailable values",
    GpuReading.FreeMemory(8192, 8192) == 0 && GpuReading.FreeMemory(null, 8192) == null
    && GpuReading.FreeMemory(8200, 8192) == null && new DriveReading("C:", 0, 1_000_000).IsLow);

var cfg = new AppSettings { MemberRoster = ["Alice", "Bob", "LateName", "OtherName", "Diana"], MemberDevices = [
    new() { Tool = "uuremote", DeviceId = "A", MemberName = "Alice" },
    new() { Tool = "uuremote", DeviceId = "B", MemberName = "Bob" }] };
Connect("A");
using var remote = new RemoteMonitorService(cfg, new MemoryRemoteRepo());
Tick(remote);
var repository = new MemoryComputeRepo();
var manual = new CodeAttributionService();
using var compute = new ComputeMonitorService(cfg, repository, remote, manual);
var status = new StatusService(remote, compute, cfg);
Confirm(compute, Job());
Check("background sampling records initial Alice without UI reads", repository.Rows[0].OperatorName == "Alice");
var aliceSession = repository.Rows[0].RemoteSessionId;
Disconnect(remote);
Check("disconnect preserves UI and recorded owner", status.GetFullStatus().Compute.AttributedOperator == "Alice"
    && repository.Rows[0].OperatorName == "Alice" && repository.Rows[0].Attribution == "remote");
Connect("B"); Tick(remote);
Track(compute, Job());
Check("later remote user cannot take an existing task", status.GetFullStatus().Compute.AttributedOperator == "Alice"
    && repository.Rows[0].OperatorName == "Alice" && repository.Rows[0].RemoteSessionId == aliceSession);

manual.Set("local");
var reassigned = status.GetFullStatus().Compute;
Check("manual local attribution clears old remote linkage", reassigned.Attribution == "local"
    && repository.Rows[0].Attribution == "local" && repository.Rows[0].RemoteSessionId == null);
manual.Set("remote", "Manual-A"); status.GetFullStatus();
var manualRemoteId = repository.Rows[0].RemoteSessionId;
Disconnect(remote); Connect("A"); Tick(remote); Track(compute, Job());
Check("unchanged manual assignment does not follow a later connection", repository.Rows[0].RemoteSessionId == manualRemoteId
    && repository.Rows[0].OperatorName == "Manual-A");
Disconnect(remote); Connect("B"); Tick(remote);
Track(compute, new()); Confirm(compute, Job());
Check("manual override cannot cross idle gap between UI reads", repository.Rows[1].OperatorName == "Bob"
    && status.GetFullStatus().Compute.AttributedOperator == "Bob" && manual.Get().Attribution == null);

var pendingRows = new MemoryComputeRepo();
using var pending = new ComputeMonitorService(cfg, pendingRows, remote, new());
Track(pending, Job());
Check("pending short task has no database row", pendingRows.Rows.Count == 0);
Disconnect(remote);
Set(pending, "_pendingSince", DateTime.Now.AddSeconds(-8)); Set(pending, "_pendingSamples", 2);
Track(pending, Job());
Check("confirmation delay retains observed origin without UI reads", pendingRows.Rows[0].Attribution == "remote"
    && pendingRows.Rows[0].OperatorName == "Bob" && pending.GetStatus().AttributedOperator == "Bob");

foreach (var firstRemoteReading in new[] { "local", "remote" })
{
    using var initializingRemote = new RemoteMonitorService(cfg, new MemoryRemoteRepo());
    var initialRows = new MemoryComputeRepo();
    using var initialCompute = new ComputeMonitorService(cfg, initialRows, initializingRemote, new());
    Track(initialCompute, Job());
    if (firstRemoteReading == "remote")
    {
        Connect("A");
        Tick(initializingRemote);
    }
    else
    {
        Disconnect(initializingRemote);
    }
    Set(initialCompute, "_pendingSince", DateTime.Now.AddSeconds(-8));
    Set(initialCompute, "_pendingSamples", 2);
    Track(initialCompute, Job());
    Check($"initializing can resolve to {firstRemoteReading} inside the observation period",
        initialRows.Rows.Single().Attribution == firstRemoteReading
        && initialRows.Rows[0].RemoteSessionId == initializingRemote.GetActiveSessionId());
}
Check("duration displays total hours after a day", TimeFormat.FormatDuration(90061) == "25:01:01");

var localRows = new MemoryComputeRepo();
using var local = new ComputeMonitorService(cfg, localRows, remote, new());
Confirm(local, Job()); Connect("A"); Tick(remote); Track(local, Job());
Check("remote arrival cannot take a locally started task", localRows.Rows[0].Attribution == "local"
    && local.GetStatus().Attribution == "local" && localRows.Rows[0].RemoteSessionId == null);

Connect("X"); Disconnect(remote); Connect("X"); Tick(remote);
var lateRows = new MemoryComputeRepo();
using var late = new ComputeMonitorService(cfg, lateRows, remote, new());
Confirm(late, Job()); remote.TrySetOperatorName("LateName", out _); Track(late, Job());
Check("late registration can fill the original remote session", lateRows.Rows[0].OperatorName == "LateName"
    && late.GetStatus().AttributedOperator == "LateName");
Set(late, "_lastComputeTouchUtc", DateTime.UtcNow.AddSeconds(-21)); Track(late, Job());
Check("unchanged process metadata still refreshes heartbeat", lateRows.Touches == 1);

manual.Set("local"); status.GetFullStatus(); cfg.ComputeMonitorEnabled = false;
compute.Sample();
Check("disabling monitoring ends the session and clears override", !repository.Rows[1].IsActive
    && manual.Get().Attribution == null && !compute.GetStatus().IsBusy);
cfg.ComputeMonitorEnabled = true;

var statisticsRows = new MemoryRemoteRepo();
statisticsRows.Rows.Add(new() { StartTime = DateTime.Today.AddMinutes(-10).ToString("s"),
    EndTime = DateTime.Today.AddMinutes(10).ToString("s"), DurationSeconds = 1200, OperatorName = "Alice" });
var statistics = new StatisticsService(statisticsRows);
var daily = statistics.GetDailyStats(2);
Check("overnight session splits between dates", daily.Count == 2 && daily.All(d => Math.Abs(d.Hours - .17) < .01));
Check("range includes carry-in from preceding day", statistics.GetDailyStats(1).Single().Date == DateTime.Today.ToString("yyyy-MM-dd")
    && Math.Abs(statistics.GetDailyStats(1).Single().Hours - .17) < .01);
Check("daily and hourly totals agree", Math.Abs(daily.Sum(d => d.Hours) - statistics.GetHourlyStats(2).Sum(h => h.Hours)) < .01);
statisticsRows.Rows.Add(new() { StartTime = DateTime.Today.AddDays(-1).AddHours(23).ToString("s"),
    EndTime = DateTime.Today.ToString("s"), DurationSeconds = 3600, OperatorName = "Alice" });
Check("midnight endpoint adds no zero-duration day or extra user", statistics.GetDailyStats(2).Last().Users == 1
    && statistics.GetDailyStats(2).Last().Hours == .17);
statisticsRows.Rows.Add(new() { StartTime = DateTime.Today.AddHours(1).ToString("s"),
    EndTime = DateTime.Today.AddHours(2).ToString("s"), OperatorName = "Bob", DurationSeconds = 3600 });
Check("daily user count is distinct per date", statistics.GetDailyStats(1).Single().Users == 2);
Check("nonpositive day range uses one day in both charts", statistics.GetDailyStats(0).Count == 1
    && statistics.GetHourlyStats(0).All(h => h.Date == DateTime.Today.ToString("yyyy-MM-dd")));
statisticsRows.Rows.Add(new() { StartTime = DateTime.Today.AddHours(2).ToString("s"),
    EndTime = DateTime.Today.AddHours(3).ToString("s"), RemoteType = "ToDesk", DurationSeconds = 3600 });
Check("active operator count ignores unbound buckets and counts overnight sessions in today",
    statistics.CountActiveOperatorsByDays(1) == 2 && statistics.CountActiveOperatorsByDays(30) == 2
    && statistics.GetUserStatsByDays(30).Any(u => u.UserName.Contains("未绑定")));

var overview = statistics.GetOverview(7);
Check("overview reuses the same interval for operators, daily totals and hour buckets",
    overview.OperatorCount == 2 && overview.TodayCount == 2
    && overview.Users.Sum(u => u.TotalSeconds) == 12000
    && overview.Hourly.Sum(h => h.Hours) == statistics.GetHourlyStats(7).Sum(h => h.Hours)
    && overview.Daily.Sum(d => d.Hours) == statistics.GetDailyStats(7).Sum(d => d.Hours));

// Actual production schema/repository against a disposable database, never ProgramData.
var dbPath = Path.Combine(AppContext.BaseDirectory, "compute-lifecycle-" + Guid.NewGuid().ToString("N") + ".db");
var factory = new DbConnectionFactory(dbPath);
using (var db = factory.CreateConnection())
{
    db.Execute(@"CREATE TABLE compute_sessions (
        id INTEGER PRIMARY KEY, start_time TEXT, end_time TEXT, duration_seconds INTEGER DEFAULT 0,
        is_active INTEGER DEFAULT 1, process_count INTEGER DEFAULT 1, top_process TEXT DEFAULT '',
        attribution TEXT DEFAULT '', operator_name TEXT DEFAULT '', peer_device_name TEXT DEFAULT '', peer_ip TEXT DEFAULT '',
        editor TEXT DEFAULT '', project TEXT DEFAULT '', remote_session_id INTEGER, created_at TEXT);
        CREATE TABLE schema_meta (key TEXT PRIMARY KEY, value TEXT, updated_at TEXT);
        INSERT INTO schema_meta(key,value) VALUES('schema_version','7');
        INSERT INTO compute_sessions(start_time) VALUES('2020-01-01 10:00:00');");
}
SchemaInitializer.Initialize(factory);
using (var db = factory.CreateConnection())
    Check("existing database gains heartbeat column without losing history", db.Query("PRAGMA table_info(compute_sessions)")
        .Any(c => (string)c.name == "last_seen_at") && db.ExecuteScalar<int>("SELECT COUNT(*) FROM compute_sessions") == 1);
var remoteStore = new RemoteSessionRepository(factory);
var measuredId = remoteStore.AddRemoteSession("UU远程");
var observedEnd = new DateTimeOffset(new DateTime(2026, 12, 4, 0, 21, 47));
using (var db = factory.CreateConnection())
    db.Execute("UPDATE remote_sessions SET start_time='2026-12-04 00:21:32' WHERE id=@Id", new { Id = measuredId });
remoteStore.EndRemoteSession(measuredId, endedAt: observedEnd);
remoteStore.UpdateOperator(measuredId, "Manual", "manual", completedOnly: true);
remoteStore.UpdateSessionIdentity(measuredId, "UU远程", "sim-device", null, "Automatic", "auto",
    ("uuremote", "sim-device"), completedOnly: true);
var measured = remoteStore.GetRecentRemoteSessions().Single();
Check("SQLite writes the observed end and exact 15-second duration; late repair preserves a manual operator",
    measured.EndTime == "2026-12-04 00:21:47" && measured.DurationSeconds == 15
    && measured.OperatorName == "Manual" && measured.PeerDeviceId == "sim-device");
Check("statistics includes sessions crossing the lower bound, excludes both endpoints",
    remoteStore.GetStatisticsSessions(observedEnd.LocalDateTime.AddSeconds(-2), observedEnd.LocalDateTime.AddDays(1)).Single().OperatorName == "Manual"
    && remoteStore.GetStatisticsSessions(observedEnd.LocalDateTime, observedEnd.LocalDateTime.AddDays(1)).Count == 0
    && remoteStore.GetStatisticsSessions(observedEnd.LocalDateTime.AddDays(-1), observedEnd.LocalDateTime.AddSeconds(-15)).Count == 0);
remoteStore.DeleteRemoteSession(measuredId);
var remoteId = remoteStore.AddRemoteSession("UU远程", peerDeviceId: "candidate");
Check("existing peer ID without confirmation is not an observed device",
    remoteStore.GetRecentRemoteSessions().Single().ConfirmedDeviceId == null);
remoteStore.UpdateSessionIdentity(remoteId, "UU远程", "confirmed", null, null, "", ("uuremote", "confirmed"));
remoteStore.UpdateSessionIdentity(remoteId, "UU远程", "candidate", null, null, "");
remoteStore.EndRemoteSession(remoteId);
var savedObservation = remoteStore.GetRecentRemoteSessions().Single();
Check("confirmed device pair survives a later candidate and disconnect",
    !savedObservation.IsActive && savedObservation.PeerDeviceId == "candidate"
    && savedObservation.ConfirmedDeviceId == "confirmed" && savedObservation.ConfirmedDeviceTool == "uuremote");
var nextRemoteId = remoteStore.AddRemoteSession("UU远程", confirmedDevice: ("uuremote", "second"));
Check("device confirmed on first observation persists with the new session",
    remoteStore.GetRecentRemoteSessions().Single(s => s.Id == nextRemoteId).ConfirmedDeviceId == "second");
using (var db = factory.CreateConnection())
    db.Execute("UPDATE remote_sessions SET start_time='2000-01-01 00:00:00' WHERE id=@Id", new { Id = remoteId });
Check("completed history excludes the active session before applying its limit",
    remoteStore.GetRecentRemoteSessions(1).Single().Id == nextRemoteId
    && remoteStore.GetRecentRemoteSessions(1, includeActive: false).Single().Id == remoteId);

remoteStore.DeleteRemoteSession(nextRemoteId);
Check("single delete preserves an active remote session", remoteStore.GetActiveRemoteSession()?.Id == nextRemoteId);
int incompleteId;
using (var db = factory.CreateConnection())
    incompleteId = db.ExecuteScalar<int>(@"INSERT INTO remote_sessions (remote_type, start_time, end_time, is_active)
        VALUES ('ToDesk', '2000-01-01 00:00:00', NULL, 0); SELECT last_insert_rowid();");
var deleted = remoteStore.DeleteRemoteSessions([nextRemoteId, remoteId, remoteId, incompleteId, -1]);
Check("mixed batch deletes only completed remote sessions and counts actual deletions",
    deleted == 1
    && remoteStore.GetActiveRemoteSession()?.Id == nextRemoteId
    && remoteStore.GetRemoteSessions().Select(session => session.Id).ToHashSet().SetEquals([nextRemoteId, incompleteId]));
remoteStore.EndRemoteSession(nextRemoteId);
Check("protected remote session can still be closed normally",
    remoteStore.GetRecentRemoteSessions(includeActive: false).Any(session =>
        session.Id == nextRemoteId && session.EndReason == "normal" && !string.IsNullOrEmpty(session.EndTime)));
remoteStore.DeleteRemoteSession(nextRemoteId);
Check("single delete removes a session after it ends", remoteStore.GetRemoteSessions().All(session => session.Id != nextRemoteId));

var actual = new ComputeSessionRepository(factory);
var started = DateTime.Today.AddDays(-1).AddHours(10);
var id = actual.AddComputeSession(1, "python", null, null, started);
using (var db = factory.CreateConnection())
    db.Execute("UPDATE compute_sessions SET last_seen_at=@Seen WHERE id=@Id",
        new { Seen = started.AddMinutes(5).ToString("yyyy-MM-dd HH:mm:ss"), Id = id });
actual.EndAllActiveComputeSessions();
var ended = actual.GetRecentComputeSessions().Single(s => s.Id == id);
Check("restart ends at last observation rather than next launch", ended.EndTime == started.AddMinutes(5).ToString("yyyy-MM-dd HH:mm:ss")
    && ended.DurationSeconds is >= 299 and <= 300 && !ended.IsActive);
var legacy = actual.GetRecentComputeSessions().Single(s => s.Id == 1);
Check("legacy missing heartbeat does not invent downtime", legacy.EndTime == legacy.StartTime && legacy.DurationSeconds == 0);
var overlapId = actual.AddComputeSession(1, "python", "VS Code", "Project A", DateTime.Today.AddDays(-2));
actual.UpdateComputeAttribution(overlapId, "remote", "Alice", null, null, null);
using (var db = factory.CreateConnection())
    db.Execute("UPDATE compute_sessions SET end_time=@End, duration_seconds=259200, is_active=0 WHERE id=@Id",
        new { Id = overlapId, End = DateTime.Today.AddMinutes(30).ToString("yyyy-MM-dd HH:mm:ss") });
var clippedSummary = actual.GetComputeSummary(1);
Check("compute summary intersects sessions spanning into today window",
    clippedSummary.Count == 1 && Math.Abs(clippedSummary.TotalSeconds - 1800) <= 5);
Check("compute per-user, per-editor, and per-project totals match the same clipped interval",
    clippedSummary.Usage is [{ Dimension: "使用人", Value: "Alice", Count: 1 }, { Dimension: "编辑器", Value: "VS Code", Count: 1 }, { Dimension: "项目", Value: "Project A", Count: 1 }]
    && clippedSummary.Usage.All(group => group.TotalSeconds == clippedSummary.TotalSeconds));
var liveId = actual.AddComputeSession(1, "python", null, null, DateTime.Now.AddSeconds(-20));
using (var db = factory.CreateConnection()) db.Execute("UPDATE compute_sessions SET last_seen_at='' WHERE id=@Id", new { Id = liveId });
actual.TouchComputeSession(liveId);
using (var db = factory.CreateConnection())
    Check("production heartbeat writes current observation time", DateTime.TryParse(db.ExecuteScalar<string>(
        "SELECT last_seen_at FROM compute_sessions WHERE id=@Id", new { Id = liveId }), out var seen) && Math.Abs((seen - DateTime.Now).TotalSeconds) < 5);
actual.UpdateComputeAttribution(liveId, "remote", "Alice", "device", "ip", 99);
actual.UpdateComputeAttribution(liveId, "local", null, null, null, null);
Check("manual local reassignment clears persisted remote ID", actual.GetRecentComputeSessions().Single(s => s.Id == liveId).RemoteSessionId == null);

var retryRows = new MemoryComputeRepo();
using var retry = new ComputeMonitorService(cfg, retryRows, remote, new());
Track(retry, Job()); Set(retry, "_pendingSince", DateTime.Now.AddSeconds(-8)); Set(retry, "_pendingSamples", 2);
retryRows.FailAttributionOnce = true;
try { Track(retry, Job()); Check("attribution write failure is visible", false); }
catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException)
{ Check("attribution write failure is visible", true); }
Track(retry, Job());
Check("failed initial attribution is retried instead of cached as success", retryRows.Rows.Single().Attribution == "remote");
Set(retry, "_status", new ComputeInfo { Status = "error", ErrorMessage = "isolated write failure" });
Check("compute error is not reported as idle", new StatusService(remote, retry, cfg).GetFullStatus().ComputerStatus == "error");

var disabledComputeConfig = new AppSettings { ComputeMonitorEnabled = false };
using var idleRemote = new RemoteMonitorService(disabledComputeConfig, new MemoryRemoteRepo());
Disconnect(idleRemote);
using var pausedCompute = new ComputeMonitorService(disabledComputeConfig, new MemoryComputeRepo(), idleRemote, new());
var idleStatus = new StatusService(idleRemote, pausedCompute, disabledComputeConfig);
Check("no aggregate idle status before the first compute reading",
    idleRemote.GetStatus().Status == "idle" && idleStatus.GetFullStatus().ComputerStatus == "unknown");
pausedCompute.Sample();
Check("disabled compute reaches the desktop summary and keeps aggregate state unknown",
    idleStatus.GetFullStatus().ComputerStatus == "unknown"
    && idleStatus.GetFullStatus().Compute.Status == "disabled"
    && idleStatus.GetSidebarStatus().ComputeStatus == "disabled");
disabledComputeConfig.ComputeMonitorEnabled = true;
Set(pausedCompute, "_status", new ComputeInfo { Status = "idle", SampledAtTick = Environment.TickCount64 - 20_000 });
Check("an old idle compute sample cannot advertise availability",
    idleStatus.GetFullStatus().ComputerStatus == "unknown" && idleStatus.GetSidebarStatus().ComputeStatus == "stale");
Set(pausedCompute, "_status", new ComputeInfo { Status = "idle", SampledAtTick = Environment.TickCount64 });
Check("a healthy idle sample restores the aggregate idle status", idleStatus.GetFullStatus().ComputerStatus == "idle");
Set(idleRemote, "_lastSampleTick", Environment.TickCount64 - 20_000);
Check("an old idle remote sample cannot advertise availability",
    idleStatus.GetFullStatus().ComputerStatus == "unknown" && idleStatus.GetSidebarStatus().Status == "stale");
Connect("A");
Tick(idleRemote);
Set(pausedCompute, "_status", new ComputeInfo { Status = "busy", IsBusy = true, SampledAtTick = Environment.TickCount64 });
var both = idleStatus.GetFullStatus();
Set(pausedCompute, "_status", new ComputeInfo { Status = "busy", IsBusy = true, SampledAtTick = Environment.TickCount64,
    ProcessCount = 1, Processes = [new JobProcessInfo { Pid = 1234, Name = "worker" }], CpuUsagePercent = 23, MemoryUsagePercent = 42 });
var light = idleStatus.GetSummaryStatus();
Check("summary keeps current occupancy, sample, usage and identity without copying tasks",
    light.Compute.Processes.Count == 0 && light.Compute.ProcessCount == 1 && light.Compute.IsBusy
    && light.Compute.CpuUsagePercent == 23 && light.Compute.MemoryUsagePercent == 42
    && light.Compute.SampledAtTick.HasValue && light.RemoteControl.ActiveSessionId == both.RemoteControl.ActiveSessionId
    && light.RemoteControl.OperatorName == both.RemoteControl.OperatorName);
Check("default visitor read skips task copies", idleStatus.GetPublicSnapshot().Compute.Processes.Count == 0);
disabledComputeConfig.PublishComputeDetails = true;
Check("changing visibility takes effect without a cached response", idleStatus.GetPublicSnapshot().Compute.Processes.Count == 1);
disabledComputeConfig.PublishComputeDetails = false;
Check("fresh remote occupancy and compute are evaluated together",
    both.ComputerStatus == "remote_controlled"
    && ConnectionState.Evaluate(both.RemoteControl.Status, both.RemoteControl.IsRemote, both.Compute.Status, both.Compute.IsBusy) == "remote_and_compute");
Check("expiry allows three intervals above the minimum grace period",
    !ConnectionState.SampleExpired(1_000, 31_000, 10) && ConnectionState.SampleExpired(1_000, 31_001, 10));

using var unknownRemote = new RemoteMonitorService(cfg, new MemoryRemoteRepo());
var unknownRows = new MemoryComputeRepo();
using var unknown = new ComputeMonitorService(cfg, unknownRows, unknownRemote, new());
Confirm(unknown, Job()); Connect("B"); Tick(unknownRemote); Track(unknown, Job());
Check("unknown origin is not assigned to a later visitor", unknownRows.Rows.Single().Attribution == "unknown"
    && unknown.GetStatus().Attribution == "unknown");

// Even if an upstream identity changes without a new session ID, known task ownership is immutable automatically.
var originalRemoteId = remote.GetActiveSessionId();
remote.TrySetOperatorName("OtherName", out _); Track(late, Job());
Check("same-session name change cannot replace known task owner", remote.GetActiveSessionId() == originalRemoteId
    && lateRows.Rows.Single().OperatorName == "LateName" && late.GetStatus().AttributedOperator == "LateName");
Connect("Unbound"); Disconnect(remote); Connect("Unbound"); Tick(remote);
var unboundRows = new MemoryComputeRepo();
using var unbound = new ComputeMonitorService(cfg, unboundRows, remote, new());
Confirm(unbound, Job());
Check("device label is not presented as a confirmed operator", unboundRows.Rows.Single().OperatorName == null
    && unbound.GetStatus().AttributedOperator == null && unbound.GetStatus().Attribution == "remote");

Disconnect(remote); Connect("A"); Tick(remote);
var insertRows = new MemoryComputeRepo();
using var insertion = new ComputeMonitorService(cfg, insertRows, remote, new());
Track(insertion, Job()); Set(insertion, "_pendingSince", DateTime.Now.AddSeconds(-8)); Set(insertion, "_pendingSamples", 2);
insertRows.FailAddOnce = true;
try { Track(insertion, Job()); Check("insert failure is visible", false); }
catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException)
{ Check("insert failure is visible", true); }
Disconnect(remote); Connect("B"); Tick(remote); Track(insertion, Job());
Check("insert retry preserves original pending owner and start", insertRows.Rows.Single().OperatorName == "Alice"
    && DateTime.Parse(insertRows.Rows[0].StartTime) < DateTime.Now.AddSeconds(-5));

// Normal exit must close the owned active row now; startup recovery alone uses the heartbeat.
var closing = new ComputeMonitorService(cfg, actual, remote, new());
using (var db = factory.CreateConnection()) db.Execute("UPDATE compute_sessions SET last_seen_at=@Seen WHERE id=@Id",
    new { Id = liveId, Seen = DateTime.Now.AddSeconds(-19).ToString("yyyy-MM-dd HH:mm:ss") });
Set(closing, "_activeComputeSessionId", liveId);
closing.Shutdown();
var closed = actual.GetRecentComputeSessions().Single(s => s.Id == liveId);
Check("normal shutdown settles at exit time", DateTime.TryParse(closed.EndTime, out var exited)
    && Math.Abs((exited - DateTime.Now).TotalSeconds) < 5 && closed.DurationSeconds >= 19 && !closed.IsActive);
Track(closing, Job());
Check("late sample cannot reopen a session after shutdown", actual.GetRecentComputeSessions().All(s => !s.IsActive));
closing.Dispose();

// Per-process attribution uses a disposable production database and synthetic observations.
var tracker = new ComputeProcessTracker(factory);
var t0 = DateTime.UtcNow.AddMinutes(-2);
RemoteControlStatus Remote(int id, string name, int count = 1) => new()
    { IsRemote = true, Status = "occupied", ActiveSessionId = id, OperatorName = name,
      RemoteType = "UU", ActiveToolCount = count, Conflict = count > 1 };
JobProcessInfo Proc(int pid, DateTime start) => new() { Pid = pid, Name = "python",
    StartTimeUtcTicks = start.Ticks, StartTime = start.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") };
var oldJob = Proc(7000, t0.AddMinutes(-1));
tracker.Observe([oldJob], t0, Remote(1, "Alice"));
Check("process already running when monitoring starts has unknown owner", oldJob.OwnerStatus == "unknown");
var aliceJob = Proc(7001, t0.AddSeconds(1));
tracker.Observe([oldJob, aliceJob], t0.AddSeconds(3), Remote(1, "Alice"));
Check("a stable remote session supplies only a per-process candidate", aliceJob.OwnerName == "Alice" && aliceJob.OwnerStatus == "candidate");
using (var db = factory.CreateConnection())
    Check("candidate retains its observed interval and session evidence", db.ExecuteScalar<int>(@"SELECT COUNT(*) FROM compute_processes
        WHERE pid=7001 AND candidate_remote_session_id=1 AND candidate_tool='UU'
          AND candidate_observed_from IS NOT NULL AND candidate_observed_to IS NOT NULL") == 1);
Check("manual confirmation succeeds for a live process", tracker.TrySetOwner(aliceJob.Pid, aliceJob.StartTimeUtcTicks!.Value, "Alice", out _));
tracker.Observe([oldJob, aliceJob], t0.AddSeconds(4), Remote(2, "Bob"));
var bobJob = Proc(7002, t0.AddSeconds(5));
tracker.Observe([oldJob, aliceJob, bobJob], t0.AddSeconds(7), Remote(2, "Bob"));
Check("later session creates a separate candidate and keeps the first confirmation",
    aliceJob.OwnerName == "Alice" && aliceJob.OwnerStatus == "confirmed"
    && bobJob.OwnerName == "Bob" && bobJob.OwnerStatus == "candidate");
Check("correcting one process does not change another", tracker.TrySetOwner(bobJob.Pid, bobJob.StartTimeUtcTicks!.Value, "Carol", out _));
tracker.ApplyOwners([aliceJob, bobJob]);
Check("independent manual owners are visible", aliceJob.OwnerName == "Alice" && bobJob.OwnerName == "Carol" && bobJob.OwnerStatus == "confirmed");
using (var perProcessService = new ComputeMonitorService(cfg, new MemoryComputeRepo(), remote, new(), tracker))
{
    Set(perProcessService, "_status", new ComputeInfo { IsBusy = true, Processes = [aliceJob, bobJob] });
    var startTicks = bobJob.StartTimeUtcTicks!.Value;
    Check("unlisted owner and blank text cannot overwrite an existing owner",
        !perProcessService.TrySetProcessOwner(bobJob.Pid, startTicks, "Carol", out _)
        && !perProcessService.TrySetProcessOwner(bobJob.Pid, startTicks, " ", out _)
        && perProcessService.GetStatus().Processes.Single(p => p.Pid == bobJob.Pid).OwnerName == "Carol");
    var changed = perProcessService.TrySetProcessOwner(bobJob.Pid, startTicks, " diana ", out _);
    var displayed = perProcessService.GetStatus().Processes;
    Check("service exposes each manual correction independently without waiting for another sample", changed
        && displayed.Single(p => p.Pid == aliceJob.Pid).OwnerName == "Alice"
        && displayed.Single(p => p.Pid == bobJob.Pid).OwnerName == "Diana");
    var roster = cfg.MemberRoster;
    cfg.MemberRoster = [];
    Check("an empty roster still permits explicit clearing",
        !perProcessService.TrySetProcessOwner(bobJob.Pid, startTicks, "Diana", out _)
        && perProcessService.TrySetProcessOwner(bobJob.Pid, startTicks, null, out _)
        && perProcessService.GetStatus().Processes.Single(p => p.Pid == bobJob.Pid).OwnerName == null);
    cfg.MemberRoster = roster;
}
var concurrent = Proc(7003, t0.AddSeconds(8));
tracker.Observe([oldJob, aliceJob, bobJob, concurrent], t0.AddSeconds(10), Remote(2, "Bob", 2));
Check("multiple remote tools leave new process owner unknown", concurrent.OwnerStatus == "unknown");
var missingStart = new JobProcessInfo { Pid = 7004, Name = "python" };
tracker.Observe([oldJob, aliceJob, bobJob, concurrent, missingStart], t0.AddSeconds(11), new());
Check("missing process start time cannot be attributed", missingStart.OwnerStatus == "unknown");
Check("clearing an owner also removes the candidate", tracker.TrySetOwner(bobJob.Pid, bobJob.StartTimeUtcTicks!.Value, null, out _));
tracker.ApplyOwners([bobJob]);
Check("cleared owner is unknown", bobJob.OwnerStatus == "unknown" && bobJob.OwnerName == null);
var restarted = new ComputeProcessTracker(factory);
restarted.Observe([oldJob, aliceJob, bobJob], t0.AddSeconds(12), Remote(3, "New user"));
Check("restart preserves a confirmed identity and cleared identity", aliceJob.OwnerName == "Alice"
    && aliceJob.OwnerStatus == "confirmed" && bobJob.OwnerStatus == "unknown");
restarted.Observe([oldJob, bobJob], t0.AddSeconds(14), new());
Check("process absent at next observation cannot be manually reassigned", !restarted.TrySetOwner(aliceJob.Pid, aliceJob.StartTimeUtcTicks!.Value, "Bob", out _));
using (var db = factory.CreateConnection())
    Check("process disappearance records last observation without inventing an end time", db.ExecuteScalar<int>(@"SELECT COUNT(*)
        FROM compute_processes WHERE pid=7001 AND is_observed=0 AND last_seen_at=@LastSeen",
        new { LastSeen = t0.AddSeconds(12).ToString("O") }) == 1);
var reusedPid = Proc(7001, t0.AddSeconds(15));
restarted.Observe([oldJob, bobJob, reusedPid], t0.AddSeconds(17), new());
Check("a reused PID does not inherit the former process owner", reusedPid.OwnerStatus == "unknown" && reusedPid.OwnerName == null);

var resetFolder = Directory.CreateTempSubdirectory("sentinel-reset-");
try
{
    var resetDb = Path.Combine(resetFolder.FullName, "monitor.db");
    var resetConfig = Path.Combine(resetFolder.FullName, "config.json");
    var resetBackups = Directory.CreateDirectory(Path.Combine(resetFolder.FullName, "backups"));
    File.WriteAllText(resetConfig, "{}");
    File.WriteAllText(Path.Combine(resetBackups.FullName, "backup.txt"), "fixture");
    using var connection = new DbConnectionFactory(resetDb).CreateConnection();
    connection.Execute("CREATE TABLE fixture(id INTEGER); INSERT INTO fixture VALUES (1);");

    using var stoppingRemote = new RemoteMonitorService(cfg, new MemoryRemoteRepo());
    using var stoppingCompute = new ComputeMonitorService(cfg, new MemoryComputeRepo(), stoppingRemote, new(),
        new ComputeProcessTracker(new DbConnectionFactory(resetDb)));
    using var remoteCancellation = new CancellationTokenSource();
    using var computeCancellation = new CancellationTokenSource();
    var samplerStillRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Set(stoppingRemote, "_monitorCts", remoteCancellation);
    Set(stoppingRemote, "_monitorTask", samplerStillRunning.Task);
    Set(stoppingCompute, "_cts", computeCancellation);
    Set(stoppingCompute, "_task", samplerStillRunning.Task);
    var stopped = Task.WhenAll(stoppingRemote.StopAsync(CancellationToken.None), stoppingCompute.StopAsync());
    var restarts = new List<Exception?>();
    var clean = AppControlService.ResetAndRestartAsync(
        () => AppControlService.DeleteFactoryDataAsync(stopped, resetDb, resetConfig, resetBackups.FullName),
        restarts.Add);
    try
    {
        await Task.Delay(3200);
        Check("factory reset waits for both cancelled monitors beyond the old timeouts",
            !clean.IsCompleted && restarts.Count == 0 && File.Exists(resetDb) && File.Exists(resetConfig)
            && File.Exists(resetDb + "-wal") && Directory.Exists(resetBackups.FullName));
    }
    finally
    {
        connection.Close();
        samplerStillRunning.TrySetResult();
    }
    await clean;
    Check("factory reset clears database, sidecars, configuration and backups after servicing stops",
        !File.Exists(resetDb) && !File.Exists(resetDb + "-wal") && !File.Exists(resetDb + "-shm")
        && !File.Exists(resetConfig) && !Directory.Exists(resetBackups.FullName));
    var lastStatus = stoppingCompute.Sample();
    Check("a synchronous sample cannot write after compute monitoring stops",
        lastStatus.Status == "unknown" && !File.Exists(resetDb));
    Check("successful reset restarts once without a failure notice", restarts is [null]);

    Directory.CreateDirectory(resetBackups.FullName);
    File.WriteAllText(resetConfig, "{}");
    var backupFile = Path.Combine(resetBackups.FullName, "backup.txt");
    File.WriteAllText(backupFile, "must survive");
    using var lockedDb = new DbConnectionFactory(resetDb).CreateConnection();
    lockedDb.Execute("CREATE TABLE fixture(id INTEGER); INSERT INTO fixture VALUES (42);");
    restarts.Clear();
    await AppControlService.ResetAndRestartAsync(
        () => AppControlService.DeleteFactoryDataAsync(stopped, resetDb, resetConfig, resetBackups.FullName),
        restarts.Add);
    Check("a refused database deletion restarts once with the original failure",
        restarts is [IOException]);
    Check("recovery preserves the locked database, configuration and backups",
        lockedDb.ExecuteScalar<int>("SELECT id FROM fixture") == 42 && File.Exists(resetConfig)
        && File.ReadAllText(backupFile) == "must survive");
}
finally
{
    resetFolder.Delete(recursive: true);
}

var historyFixture = Directory.CreateTempSubdirectory("sentinel-history-backup-");
try
{
    var historyDbPath = Path.Combine(historyFixture.FullName, "monitor.db");
    var historyConfig = Path.Combine(historyFixture.FullName, "config.json");
    var historyFactory = new DbConnectionFactory(historyDbPath);
    var historyComputes = new ComputeSessionRepository(historyFactory);
    var historyRemotes = new RemoteSessionRepository(historyFactory);
    SchemaInitializer.Initialize(historyFactory);
    using (var db = historyFactory.CreateConnection())
    {
        db.Execute("""
            WITH RECURSIVE sequence(n) AS (VALUES (1) UNION ALL SELECT n+1 FROM sequence WHERE n < 501)
            INSERT INTO remote_sessions(remote_type,start_time,end_time,is_active,operator_name)
            SELECT 'UU远程', @Today || ' 03:00:00', @Today || ' 03:05:00', 0, 'Fixture' FROM sequence;
            WITH RECURSIVE sequence(n) AS (VALUES (1) UNION ALL SELECT n+1 FROM sequence WHERE n < 201)
            INSERT INTO compute_sessions(start_time,end_time,is_active,top_process)
            SELECT @Today || 'T03:00:00', @Today || 'T03:05:00', 0, 'python' FROM sequence;
            INSERT INTO compute_sessions(start_time,end_time,is_active,top_process,project)
            VALUES ('2000-01-02 03:00:00', '2000-01-02 03:05:00', 0, 'solver', 'Älpha_100%');
            INSERT INTO remote_sessions(remote_type,start_time,end_time,is_active,operator_name)
            VALUES ('ToDesk', '2000-01-02 03:00:00', '2000-01-02 03:05:00', 0, 'Archive_100%');
            """, new { Today = DateTime.Today.ToString("yyyy-MM-dd") });
    }
    using (var db = historyFactory.CreateConnection())
    {
        var mixed = HistoryQuery.Timeline(db, HistoryQuery.Kind.All, "all", "_100%", 0, 1, 502);
        Check("timeline merges literal matches and orders equal timestamps by descending id",
            mixed.TotalCount == 2 && mixed.RemoteCount == 1 && mixed.Items.Single().Remote?.Id == 502);
        var focused = HistoryQuery.Timeline(db, HistoryQuery.Kind.All, "today", "", 0, 30, 43);
        Check("timeline focus counts both sources up to the last item of a page",
            focused.PageIndex == 21 && focused.Items.Last().Remote?.Id == 43);
        var filtered = HistoryQuery.Timeline(db, HistoryQuery.Kind.All, "today", "远程", 2, 30, 502);
        Check("timeline retains the requested page when search excludes the target",
            filtered.PageIndex == 2 && filtered.TotalCount == 501 && filtered.RemoteCount == 501);
    }
    var oldCompute = historyComputes.GetComputeHistoryPage("all", "älpha_100%", 0, 30);
    var oldRemote = historyRemotes.GetRemoteHistoryPage("all", "archive_100%", 0, 30);
    Check("history searches records beyond both previous scan limits and treats punctuation literally",
        oldCompute.TotalCount == 1 && oldCompute.Items.Single().TopProcess == "solver"
        && oldRemote.TotalCount == 1 && oldRemote.Items.Single().OperatorName == "Archive_100%"
        && historyRemotes.GetRemoteHistoryPage("all", "%", 0, 30).TotalCount == 1);
    Check("date and keyword filters are applied before pagination",
        historyComputes.GetComputeHistoryPage("today", "älpha", 0, 30).TotalCount == 0
        && historyComputes.GetComputeHistoryPage("this month", "python", 0, 30).TotalCount == 201
        && historyRemotes.GetRemoteHistoryPage("today", "Fixture", 0, 30).TotalCount == 501);
    var firstPage = historyRemotes.GetRemoteHistoryPage("all", "", 0, 30);
    var secondPage = historyRemotes.GetRemoteHistoryPage("all", "", 1, 30);
    var lastPage = historyRemotes.GetRemoteHistoryPage("all", "", 999, 30);
    Check("history order is stable across equal timestamps and out-of-range pages use the last page",
        firstPage.Items.Count == 30 && secondPage.Items.Count == 30
        && firstPage.Items.Last().Id > secondPage.Items.First().Id
        && lastPage.PageIndex == 16 && lastPage.Items.Count == 22 && lastPage.TotalCount == 502);
    Check("production operator update targets a single session and reports a missing row",
        historyRemotes.UpdateOperator(oldRemote.Items.Single().Id, "Alice", "manual")
        && !historyRemotes.UpdateOperator(-1, "Bob", "manual")
        && historyRemotes.GetRemoteHistoryPage("all", "Alice", 0, 30).Items.Single().OperatorSource == "manual"
        && historyRemotes.GetRemoteHistoryPage("all", "Fixture", 0, 30).TotalCount == 501);
    var activeCorrectionId = historyRemotes.AddRemoteSession("Fixture");
    Check("SQL limits web history corrections to completed sessions",
        !historyRemotes.UpdateOperator(activeCorrectionId, "Alice", "manual", completedOnly: true)
        && historyRemotes.UpdateOperator(oldRemote.Items.Single().Id, "Alice", "manual", completedOnly: true));

    var fixtureClock = new BackupClock(DateTimeOffset.UtcNow);
    var backupFolder = Path.Combine(historyFixture.FullName, "backups");
    var backupSettings = new AppSettings { BackupPath = backupFolder };
    var backupService = new BackupService(backupSettings, historyDbPath, historyConfig, fixtureClock);
    File.WriteAllText(historyConfig, """{"MemberRoster":["Alice"]}""");
    using (var cancel = new CancellationTokenSource())
    {
        var schedule = Task.Run(() => backupService.RunAutomaticBackupsAsync(cancel.Token, TimeSpan.FromMilliseconds(25)));
        try
        {
            async Task WaitForBackups(int count)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (backupService.GetBackupList().Count < count)
                    await Task.Delay(25, deadline.Token);
            }

            await WaitForBackups(1);
            var firstDay = backupService.GetBackupList().Single().Name;
            fixtureClock.AddDay();
            await WaitForBackups(2);
            await Task.Delay(100);
            Check("the same backup loop takes one snapshot on each day without a restart",
                backupService.GetBackupList() is [_, _]
                && backupService.GetBackupList().Any(entry => entry.Name == firstDay)
                && backupService.GetBackupList().All(entry => !entry.IsManual));
        }
        finally
        {
            cancel.Cancel();
            await schedule;
        }
    }

    var upgradeBackup = BackupService.CreateUpgradeBackup(historyDbPath, historyConfig)!;
    var chosen = Path.GetFileName(upgradeBackup);
    Check("upgrade snapshot is listed as a restorable manual backup",
        chosen.StartsWith("manual_backup_upgrade_") && backupService.GetBackupList().Any(entry => entry.Name == chosen));
    var configOnlyFolder = historyFixture.CreateSubdirectory("config-only");
    var configOnly = Path.Combine(configOnlyFolder.FullName, "config.json");
    File.Copy(historyConfig, configOnly);
    using (var archive = ZipFile.OpenRead(BackupService.CreateUpgradeBackup(Path.Combine(configOnlyFolder.FullName, "monitor.db"), configOnly)!))
        Check("upgrade snapshot of configuration-only data is complete without altering the source",
            archive.Entries.Count == 2 && archive.GetEntry("config.json") != null && archive.GetEntry("monitor.db") != null
            && !File.Exists(Path.Combine(configOnlyFolder.FullName, "monitor.db")));
    var invalidConfig = Path.Combine(configOnlyFolder.FullName, "invalid.json");
    File.WriteAllText(invalidConfig, "{");
    try
    {
        _ = BackupService.CreateUpgradeBackup(historyDbPath, invalidConfig);
        Check("an invalid configuration stops upgrade preparation", false);
    }
    catch (System.Text.Json.JsonException)
    {
        Check("an invalid configuration stops upgrade preparation", File.ReadAllText(invalidConfig) == "{");
    }
    using (var db = historyFactory.CreateConnection())
        db.Execute("UPDATE remote_sessions SET operator_name = 'BeforeRestore' WHERE id=@Id", new { oldRemote.Items.Single().Id });
    File.WriteAllText(historyConfig, """{"MemberRoster":["BeforeRestore"]}""");
    var corruptName = "manual_backup_corrupt.zip";
    using (var zip = ZipFile.Open(Path.Combine(backupFolder, corruptName), ZipArchiveMode.Create))
    using (var contents = new StreamWriter(zip.CreateEntry("monitor.db").Open()))
        contents.Write("Invalid SQLite");
    var stoppedForRestore = false;
    try
    {
        await backupService.RestoreAsync(corruptName, () => { stoppedForRestore = true; return Task.CompletedTask; });
        Check("a corrupt backup is rejected before shutdown", false);
    }
    catch (Microsoft.Data.Sqlite.SqliteException)
    {
        Check("a corrupt backup is rejected before shutdown", !stoppedForRestore
            && historyRemotes.GetRemoteHistoryPage("all", "BeforeRestore", 0, 30).TotalCount == 1);
    }

    var beforeRestore = backupService.GetBackupList().Count;
    await backupService.RestoreAsync(chosen, () => { stoppedForRestore = true; return Task.CompletedTask; });
    var restoredRows = historyRemotes.GetRemoteHistoryPage("all", "Alice", 0, 30);
    Check("after service stop, restore reloads both configuration and SQLite data",
        stoppedForRestore && restoredRows.TotalCount == 1 && File.ReadAllText(historyConfig).Contains("Alice"));
    var safety = backupService.GetBackupList().First();
    using (var zip = ZipFile.OpenRead(safety.Path))
    using (var savedConfig = new StreamReader(zip.GetEntry("config.json")!.Open()))
        Check("restoration preserves the replaced state in a separate safety backup",
            backupService.GetBackupList().Count == beforeRestore + 1 && safety.IsManual
            && savedConfig.ReadToEnd().Contains("BeforeRestore"));
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    historyFixture.Delete(recursive: true);
}

Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
return failed == 0 ? 0 : 1;

sealed class BackupClock(DateTimeOffset start) : TimeProvider
{
    private long _utcTicks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
    public void AddDay() => Interlocked.Add(ref _utcTicks, TimeSpan.TicksPerDay);
}
