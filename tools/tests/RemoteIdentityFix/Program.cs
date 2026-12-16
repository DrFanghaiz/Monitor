using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.System;
using Monitor.App.Services;
using Monitor.App.Ui;

int passed = 0, failed = 0, skipped = 0;
void Check(bool condition, string name)
{
    if (condition) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name); }
}

const string suffix = @"\UUYC\GameViewer\config\server\";
Check(UuFileOpenTracker.TryExtractDeviceId(@"\Device\HarddiskVolume3" + suffix + "abc123.ini", suffix) == "abc123",
    "UU: NT path and installation suffix");
Check(UuFileOpenTracker.TryExtractDeviceId(@"D:\UUYC/GameViewer\config/server/ABC.INI") == "ABC",
    "UU: mixed DOS separators and case-insensitive extension");
foreach (var invalid in new[] { "sub\\abc.ini", ".ini", "abc.ini.tmp", "~abc.ini", "name:abc.ini", "a b.ini", "a、b.ini" })
    Check(UuFileOpenTracker.TryExtractDeviceId(suffix + invalid) == null, $"UU: rejects {invalid}");
Check(UuFileOpenTracker.TryExtractDeviceId(@"D:\Other\config\server\abc.ini", suffix) == null,
    "UU: does not match another installation");

{
    const int missing = unchecked((int)0xC0000034);
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    const string device = "fixture0000000wr";
    const string plugin = "plugins_setting_1234567890abcdef.ini";
    Check(UuFileOpenTracker.TryExtractDeviceId(suffix + plugin.ToUpperInvariant()) == null,
        "UU 4.59: plugin configuration is not a device, irrespective of case");
    var repo = new MemoryRemoteRepo();
    using var service = new RemoteMonitorService(new AppSettings(), repo);
    var tracker = Field<UuFileOpenTracker>(service, "_uuFileTracker");
    Field<Dictionary<int, string?>>(tracker, "_expectedSuffixes")[7722] = suffix;
    var create = typeof(UuFileOpenTracker).GetMethod("RecordCreate", flags)!
        .CreateDelegate<Func<int, int, int, int, string?, long, long, ulong, bool>>(tracker);
    var complete = typeof(UuFileOpenTracker).GetMethod("RecordCompletion", flags)!
        .CreateDelegate<Func<ulong, long, int, bool>>(tracker);
    ulong request = 0;
    long second = Stopwatch.Frequency;
    void Open(string file, long time, int? status)
    {
        create(7722, 1, 1, 8, suffix + file, time * second, time * second, ++request);
        if (status.HasValue) complete(request, time * second + 1, status.Value);
    }
    var live = new DetectionResult { MatchedSignals = ["uuremote:window"] };
    var idle = new DetectionResult { IsDetected = false, ActiveToolIds = [], ActiveToolNames = [] };
    void Sample(DetectionResult signal, long time) => service.ApplyDetection(signal, time * second);

    Open(plugin, 98, missing);
    Open(plugin, 99, 0);
    Sample(live, 100);
    Open(plugin, 101, null);
    Check(tracker.FindFreshCompletedOpen(95 * second, 102 * second) == null
        && tracker.InspectProvisional(102 * second).Status == UuFileCorrelationStatus.Pending,
        "UU 4.59: failed, successful and unpaired plugin queries cannot confirm a candidate or identify a device");
    Open(device + ".ini", 102, missing);
    Open(plugin, 103, 0);
    Sample(live, 112);
    Check(service.GetStatus() is { IsRemote: true, PeerDeviceId: null } && repo.Rows.Single().ConfirmedDeviceId == null,
        "UU 1395: initial name-not-found and interleaved plugin opens leave identity unknown");
    Open(device + ".ini", 157, 0);
    Sample(live, 158);
    Check(service.GetStatus().PeerDeviceId == device && repo.Rows.Single().ConfirmedDeviceId == device,
        "UU 1395: a successful same-device creation at +57s fills the original active row");
    Open(plugin, 159, 0);
    Open(device + ".ini", 159, 0);
    Sample(live, 160);
    Check(repo.Rows.Count == 1 && service.GetStatus().PeerDeviceId == device,
        "UU 4.59: plugin and repeated same-device opens cannot split a late-confirmed session");
    Open("fixture0000000pc.ini", 162, 0);
    Sample(live, 163);
    Sample(live, 175);
    Check(repo.Rows.Count == 2 && repo.Rows[0].EndReason == "controller_changed"
        && repo.Rows[0].ConfirmedDeviceId == device && repo.Rows[1].ConfirmedDeviceId == "fixture0000000pc",
        "UU 1395: a new controller after delayed confirmation still starts its own row");
    Sample(idle, 176);
    Sample(idle, 179);

    Sample(live, 200);
    Open(device + ".ini", 201, missing);
    Sample(live, 212);
    Open(device + ".ini", 257, null);
    var delayedRequest = request;
    Sample(idle, 260);
    Sample(idle, 263);
    Sample(live, 264);
    complete(delayedRequest, 265 * second, 0);
    Sample(live, 270);
    Check(repo.Rows[^2].ConfirmedDeviceId == device && repo.Rows[^1].ConfirmedDeviceId == null
        && service.GetStatus(true).PeerDeviceId == null,
        "UU 1395: deferred completion after reconnect updates only the row containing the create event");

    UuFileOpenCorrelator InitialMiss()
    {
        var trace = new UuFileOpenCorrelator(1);
        trace.BeginSession(100);
        trace.RecordOpen(new UuFileOpen(101, device, missing, 7));
        trace.Evaluate(112);
        return trace;
    }
    foreach (var other in new[] { new UuFileOpen(145, "competitor", 0, 7), new UuFileOpen(145, "competitor", null, 7) })
    {
        var trace = InitialMiss();
        trace.RecordOpen(other);
        trace.RecordOpen(new UuFileOpen(157, device, 0, 7));
        Check(trace.Evaluate(158).DeviceId == null, "UU 1395: competing evidence blocks delayed attribution");
    }
    foreach (var open in new[] { new UuFileOpen(157, device, 0, 8), new UuFileOpen(191, device, 0, 7),
        new UuFileOpen(157, "different", 0, 7) })
    {
        var trace = InitialMiss();
        trace.RecordOpen(open);
        Check(trace.Evaluate(192).DeviceId == null, "UU 1395: reject a different PID, expired evidence or different device");
    }
    var atClose = InitialMiss();
    atClose.RecordOpen(new UuFileOpen(157, device, 0, 7));
    Check(atClose.Evaluate(163, 160).DeviceId == device, "UU 1395: late creation is accepted at close before the cutoff");
    var afterClose = InitialMiss();
    afterClose.RecordOpen(new UuFileOpen(161, device, 0, 7));
    Check(afterClose.Evaluate(163, 160).DeviceId == null, "UU 1395: a post-cutoff creation never updates the closing row");
    var (from, to, guardTo) = afterClose.CloseRange(160);
    Check(guardTo == 160 && afterClose.ReadClosedDevice(from, to, guardTo) == null,
        "UU 1395: deferred history lookup also excludes the next controller after cutoff");
    var noInitialMiss = new UuFileOpenCorrelator(1);
    noInitialMiss.BeginSession(100);
    noInitialMiss.Evaluate(112);
    noInitialMiss.RecordOpen(new UuFileOpen(157, device, 0, 7));
    Check(noInitialMiss.Evaluate(160).DeviceId == null, "UU 1395: unrelated late success cannot establish identity alone");
}

var pathBytes = Encoding.Unicode.GetBytes(@"\Device\HarddiskVolume3" + suffix + "abc123.ini\0");
foreach (var (version, pointerSize, offset) in new[] { (0, 8, 36), (1, 8, 32), (0, 4, 24), (1, 4, 24) })
{
    var bytes = new byte[offset + pathBytes.Length];
    Array.Fill(bytes, (byte)0xff, 0, offset);
    pathBytes.CopyTo(bytes, offset);
    IntPtr buffer = Marshal.AllocHGlobal(bytes.Length);
    try
    {
        Marshal.Copy(bytes, 0, buffer, bytes.Length);
        Check(UuFileOpenTracker.ReadOpenPath(buffer, bytes.Length, version, pointerSize) ==
            @"\Device\HarddiskVolume3" + suffix + "abc123.ini", $"UU: ETW v{version} {pointerSize * 8}-bit payload");
        Check(UuFileOpenTracker.ReadOpenPath(buffer, bytes.Length - 2, version, pointerSize) == null,
            $"UU: ETW v{version} {pointerSize * 8}-bit payload must terminate within the event");
    }
    finally { Marshal.FreeHGlobal(buffer); }
}

foreach (int pointerSize in new[] { 4, 8 })
{
    int length = 2 * pointerSize + 4;
    IntPtr payload = Marshal.AllocHGlobal(length);
    try
    {
        Marshal.WriteInt32(payload, 0, 1234);
        if (pointerSize == 8) Marshal.WriteInt32(payload, 4, 0);
        Marshal.WriteInt32(payload, 2 * pointerSize, unchecked((int)0xC0000034));
        Check(UuFileOpenTracker.ReadRequest(payload, length, pointerSize) == 1234
            && UuFileOpenTracker.ReadCompletionStatus(payload, length, 0, pointerSize) == unchecked((int)0xC0000034)
            && UuFileOpenTracker.ReadCompletionStatus(payload, length - 1, 0, pointerSize) == null
            && UuFileOpenTracker.ReadCompletionStatus(payload, length, 1, pointerSize) == null,
            $"UU simulation: OperationEnd v0 {pointerSize * 8}-bit payload and invalid layouts");
    }
    finally { Marshal.FreeHGlobal(payload); }
}

var uu = new UuFileOpenCorrelator(1);
uu.RecordOpen("pc", 101);
uu.RecordOpen("PC", 102);
uu.BeginSession(103);
Check(uu.Evaluate(103).Status == UuFileCorrelationStatus.Pending, "UU: the first open cannot confirm identity before the window closes");
Check(uu.Evaluate(115) is { Status: UuFileCorrelationStatus.Unique, DeviceId: "pc" }, "UU: duplicate file opens collapse");
uu.RecordOpen("background", 119);
Check(uu.Evaluate(119).DeviceId == "pc", "UU: latched ID ignores later opens");
uu.EndSession(120);
uu.RecordOpen("phone", 121);
uu.BeginSession(125);
Check(uu.Evaluate(137).DeviceId == "phone", "UU: cutoff drops prior session and keeps a rapid new connection");
uu.EndSession(138);
uu.RecordOpen("phone", 138);
uu.RecordOpen("phone", 140);
uu.BeginSession(141);
Check(uu.Evaluate(153).DeviceId == "phone", "UU: reconnect keeps phone ID");
uu.EndSession(154);
uu.RecordOpen("first", 155);
uu.RecordOpen("second", 156);
uu.BeginSession(157);
Check(uu.Evaluate(169).Status == UuFileCorrelationStatus.Conflict, "UU: two different IDs conflict");
uu.RecordOpen("background", 300);
Check(uu.Evaluate(300).Status == UuFileCorrelationStatus.Conflict, "UU: conflict survives pruning");
uu.EndSession(300);
uu.BeginSession(301);
uu.RecordOpen("disconnect", 312);
Check(uu.Evaluate(313).Status == UuFileCorrelationStatus.None, "UU: cutoff and upper window bound exclude other sessions");

var delayed = new UuFileOpenCorrelator(1000);
delayed.BeginSession(100_000);
Check(delayed.Evaluate(100_000).Status == UuFileCorrelationStatus.Pending, "UU simulation: initial empty sample remains pending");
Check(delayed.Evaluate(110_999).Status == UuFileCorrelationStatus.Pending, "UU simulation: wait for ETW delivery after the event window");
delayed.RecordOpen("sim-delayed-pc", 109_999);
Check(delayed.Evaluate(112_000).DeviceId == "sim-delayed-pc", "UU simulation: a callback delivered after the window keeps its in-window event time");
Check(delayed.RecordOpen("sim-delivered-too-late", 109_998) == "after-decision", "UU simulation: post-decision arrivals have a distinct diagnostic");

var overflow = new UuFileOpenCorrelator(1);
overflow.BeginSession(101);
overflow.RecordOpen("sim-other-controller", 100);
for (int i = 0; i < 512; i++) overflow.RecordOpen("sim-repeated-controller", 102);
Check(overflow.Evaluate(113).Status == UuFileCorrelationStatus.Incomplete, "UU simulation: dropping a buffered event cannot turn a conflict into a unique ID");

Check(SunloginPopupTextParser.TryExtractDeviceName(["向 日 葵", "ATOM - QIN - LU 正 在 远 程 控 制 此 电 脑", "断 开"], true)
    == "ATOM-QIN-LU", "Sunlogin: inline text normalizes CJK spaces and ASCII hyphens");
Check(SunloginPopupTextParser.TryExtractDeviceName(["向 日 葵", "Xiaomi 2206123SC", "正 在 远 程 控 制", "拒 绝"], true)
    == "Xiaomi 2206123SC", "Sunlogin: multiline popup retains ASCII spaces");
Check(SunloginPopupTextParser.TryExtractDeviceName(["来自 小米 手机 的 远 程 协 助"], true) == "小米手机",
    "Sunlogin: source label supports Chinese names");
Check(SunloginPopupTextParser.TryExtractDeviceName(["控制端：AT***op"], false) == null, "Sunlogin: masked name rejected");
Check(SunloginPopupTextParser.TryExtractDeviceName(["向日葵", "正在远程控制", "断开", "关闭"], true) == null,
    "Sunlogin: boilerplate and action labels rejected");
Check(SunloginPopupTextParser.TryExtractDeviceName(["向日葵", "Xiaomi 2206123SC", "远程控制已结束"], false) == null,
    "Sunlogin: disconnect notices do not identify a connecting controller");
Check(SunloginPopupTextParser.TryExtractDeviceName(["Unrelated window"], true) == null, "Sunlogin: fallback requires connection context");

Check(SunloginPopupTextParser.TryExtractDeviceName(["贝锐向日葵", "ATOM-QIN-LU", "桌面控制中", "知道了"], true)
    == "ATOM-QIN-LU", "Sunlogin: desktop control status supplies screenshot context");
Check(SunloginPopupTextParser.TryExtractDeviceName(["Xiaomi 2206123SC 正在观看您的桌面"], true)
    == "Xiaomi 2206123SC", "Sunlogin: desktop viewing status supports inline names");
Check(SunloginPopupTextParser.TryExtractDeviceName(["收到来自 小米手机 的远控"], true) == "小米手机",
    "Sunlogin: remote control source uses the short wording");
Check(SunloginPopupTextParser.TryExtractDeviceName(["主控端：ATOM-QIN-LU"], true) == "ATOM-QIN-LU",
    "Sunlogin: controller label supplies the device name");

string[] garbledToast = ["贝锐", "ATOM-QIN-LU", "atom-qin-lu", "正?茬?遠", "知道了"];
Check(SunloginPopupTextParser.TryExtractDeviceName(garbledToast, false) == "ATOM-QIN-LU",
    "Sunlogin: verified window accepts one distinct clean name despite garbled status");
Check(SunloginPopupTextParser.TryExtractDeviceName(garbledToast, true) == null,
    "Sunlogin: screenshot fallback rejects the same text without connection context");
Check(SunloginPopupTextParser.TryExtractDeviceName(["贝锐", "ATOM-QIN-LU", "Xiaomi 2206123SC"], false) == null,
    "Sunlogin: verified window without status rejects multiple clean names");

foreach (var device in new[] { "ATOM-QIN-LU", "Xiaomi 2206123SC" })
{
    using var bitmap = new Bitmap(340, 122);
    using (var graphics = Graphics.FromImage(bitmap))
    using (var heading = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel))
    using (var body = new Font("Segoe UI", 16, GraphicsUnit.Pixel))
    {
        graphics.Clear(Color.White);
        graphics.DrawString("向日葵", heading, Brushes.Black, 14, 10);
        graphics.DrawString(device, body, Brushes.Black, 14, 40);
        graphics.DrawString("正在远程控制此电脑", body, Brushes.Black, 14, 68);
        graphics.DrawString("断开连接", body, Brushes.Black, 240, 94);
    }
    using var enlarged = WindowsOcrEngine.Upscale2x(bitmap);
    var lines = WindowsOcrEngine.RecognizeLines(enlarged);
    var extracted = lines == null ? null : SunloginPopupTextParser.TryExtractDeviceName(lines, false);
    Console.WriteLine($"OCR {device}: [{(lines == null ? "(unavailable)" : string.Join(" | ", lines))}]");
    Check(enlarged.Width == 680 && enlarged.Height == 244 && extracted == device,
        $"Sunlogin: live WinRT OCR extracts the exact name {device} from a 2x toast");
}

var sun = new SunloginPopupCorrelator(1);
sun.RecordPopup(" Phone ", 90);
sun.BeginSession(100);
Check(sun.Evaluate(100) is { DeviceName: "Phone", EventTicks: 90 }, "Sunlogin: buffered popup before session");
sun.RecordPopup("phone", 92);
Check(sun.Evaluate(101) is { DeviceName: "Phone", EventTicks: 92 },
    "Sunlogin: duplicates within five seconds advance the watermark and preserve the name");
sun.RecordPopup("phone", 103);
Check(sun.Evaluate(103) is { DeviceName: "Phone", EventTicks: 103 }, "Sunlogin: same controller advances the watermark");
sun.RecordPopup("PC", 104);
Check(sun.Evaluate(104) is { DeviceName: "PC", EventTicks: 104 } && sun.Evaluate(105).DeviceName == "PC",
    "Sunlogin: handoff remains pending until committed");
sun.CommitHandoff("PC", 104);
Check(sun.Evaluate(270).DeviceName == "PC", "Sunlogin: name survives popup disappearance");
sun.EndSession(271);
sun.BeginSession(272);
Check(sun.Evaluate(272).Status == SunloginPopupStatus.None, "Sunlogin: previous name does not leak into next connection");
sun.RecordPopup("PC", 276);
sun.RecordPopup("Phone", 277);
Check(sun.Evaluate(278).Status == SunloginPopupStatus.Conflict && sun.Evaluate(450).Status == SunloginPopupStatus.Conflict,
    "Sunlogin: conflicting popup names stay unrecognized");
sun.EndSession(451);
sun.BeginSession(452);
sun.RecordPopup("PC", 453);
sun.Evaluate(453);
sun.RecordPopup("PC", 459);
sun.RecordPopup("Phone", 460);
Check(sun.Evaluate(460).Status == SunloginPopupStatus.Conflict,
    "Sunlogin: two names in an unconsumed batch do not trigger a handoff");

var lateSun = new SunloginPopupCorrelator(1);
lateSun.RecordPopup("Old PC", 84);
lateSun.BeginSession(100);
lateSun.RecordPopup("Late PC", 120);
Check(lateSun.Evaluate(119).Status == SunloginPopupStatus.None,
    "Sunlogin: pre-session watermark and current time exclude stale and future popups");
Check(lateSun.Evaluate(120) is { DeviceName: "Late PC", EventTicks: 120 },
    "Sunlogin: first popup can identify a controller more than 15 seconds into the session");
lateSun.EndSession(121);
lateSun.BeginSession(122);
lateSun.RecordPopup("PC", 140);
lateSun.RecordPopup("Phone", 141);
Check(lateSun.Evaluate(141).Status == SunloginPopupStatus.Conflict,
    "Sunlogin: distinct late popups still conflict");

const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
var tick = typeof(RemoteMonitorService).GetMethod("CheckAndUpdate", privateInstance)!;
void Tick(RemoteMonitorService service) => tick.Invoke(service, [false]);
T Field<T>(object owner, string field) => (T)owner.GetType().GetField(field, privateInstance)!.GetValue(owner)!;
void SelectTool(string tool) => ProcessDetector.Result = new()
{
    ActiveToolIds = [tool], ActiveToolNames = [tool], RemoteType = tool
};
void Disconnect(RemoteMonitorService service)
{
    ProcessDetector.Result = new() { IsDetected = false, ActiveToolIds = [], ActiveToolNames = [] };
    Tick(service);
    Check(service.GetStatus().IsRemote, "first miss keeps occupancy");
    Tick(service);
    Check(!service.GetStatus().IsRemote, "second miss ends occupancy");
}

{
    // All UU IDs, filenames, PIDs and timestamps here are synthetic. The disk is never queried for these paths.
    const string pc = "fixture-local-pc";
    const string phone = "simulated-phone-controller";
    const int simulatedPid = 13924;
    var noIni = new string('T', 32);
    var otherIni = new string('U', 32) + ".ini";
    long second = Stopwatch.Frequency;
    var repo = new MemoryRemoteRepo();
    var settings = new AppSettings { MemberRoster = ["Alice"], MemberDevices = [new()
        { Tool = "uuremote", DeviceId = pc, MemberName = "Alice" }] };
    using var service = new RemoteMonitorService(settings, repo);
    var tracker = Field<UuFileOpenTracker>(service, "_uuFileTracker");
    Field<Dictionary<int, string?>>(tracker, "_expectedSuffixes").Add(simulatedPid, suffix);
    var record = typeof(UuFileOpenTracker).GetMethod("RecordCreate", privateInstance)!
        .CreateDelegate<Func<int, int, int, int, string?, long, long, ulong, bool>>(tracker);
    var complete = typeof(UuFileOpenTracker).GetMethod("RecordCompletion", privateInstance)!
        .CreateDelegate<Func<ulong, long, int, bool>>(tracker);
    ulong request = 0;
    var positive = new DetectionResult { MatchedSignals = ["uuremote:window"] };
    var missed = new DetectionResult { IsDetected = false, ActiveToolIds = [], ActiveToolNames = [] };
    (bool CreateWake, bool CompletionWake) Open(string fileName, long eventTicks, long receiptTicks, int pid = simulatedPid, int? completion = 0)
    {
        var createWake = record(pid, 235, 1, 8, @"\Device\HarddiskVolume3" + suffix + fileName, eventTicks, receiptTicks, ++request);
        return (createWake, completion is int status && complete(request, eventTicks + second / 1000, status));
    }
    void Sample(DetectionResult detection, long ticks) => service.ApplyDetection(detection, ticks);
    void Close(long firstMiss)
    {
        Sample(missed, firstMiss);
        Check(service.GetStatus().IsRemote, "UU simulation: first miss keeps occupancy");
        Sample(missed, firstMiss + 3 * second);
        Check(!service.GetStatus().IsRemote, "UU simulation: second miss ends occupancy");
    }
    const int notFound = unchecked((int)0xC0000034);
    var cases = new (string Path, int? Status, bool Unique)[]
    {
        (noIni, 0, true), (otherIni, notFound, true), (otherIni, 0, false), (otherIni, null, false)
    };
    foreach (var (scenario, index) in cases.Select((scenario, index) => (scenario, index)))
    {
        long start = (100 + 21 * index) * second;
        Sample(positive, start);
        var row = repo.Rows.Last();
        Check(row.IsActive && row.PeerDeviceId == null, "UU simulation: occupancy is inserted before the PC events arrive");
        Check(service.GetStatus().IdentityPending, "UU: an unresolved live window reports identity pending");
        var beforeUpdates = repo.IdentityUpdates;
        for (int i = 0; i < 31; i++)
        {
            if (i == 21)
            {
                Sample(positive, start + 3 * second);
                Check(row.PeerDeviceId == null && row.OperatorName == null, "UU simulation: the first batch cannot trigger early auto-binding");
            }
            long eventTicks = start + (650 + i * (4172 - 650) / 30) * second / 1000;
            var wake = Open(pc + ".ini", eventTicks, eventTicks + second / 1000);
            if (i == 0)
            {
                Check(wake == (false, true), "UU: a successful first completion requests a wakeup");
                Sample(positive, eventTicks + second / 10);
                Check(service.GetStatus(includeProvisional: true) is { IdentityPending: true, OperatorName: null },
                    "UU: a lone completed open waits for the quiet period without UI corroboration");
                Sample(positive, eventTicks + 650 * second / 1000);
                Check(service.GetStatus(includeProvisional: true) is { OperatorName: "Alice", IdentityPending: false,
                        PeerDeviceId: pc, PeerSource: "file-trace-provisional", RememberableDevice: null, HasConfirmedDevice: false }
                    && service.GetStatus() is { OperatorName: null, PeerDeviceId: null }
                    && repo.IdentityUpdates == beforeUpdates && row.PeerDeviceId == null && row.OperatorName == null,
                    "UU: the bound name appears within 650 ms for display, with no database update or attribution snapshot");
            }
        }
        var alternateWake = Open(scenario.Path, start + 5 * second, start + 5 * second, completion: scenario.Status);
        if (!scenario.Unique)
        {
            Check(alternateWake.CreateWake, "UU: the second distinct candidate requests a wakeup at create time");
            Sample(positive, start + 5 * second + second / 100);
            Check(service.GetStatus(includeProvisional: true) is { Conflict: true, OperatorName: null, PeerDeviceId: null,
                    IdentityPending: false, RememberableDevice: null }
                && repo.IdentityUpdates == beforeUpdates && row.OperatorName == null,
                "UU: a second device revokes provisional display before the final decision, including unverified opens");
        }
        ulong alternateRequest = request;
        Open("simulated-unmatched-process.ini", start + 5 * second, start + 5 * second, simulatedPid + 1);
        Open("simulated-missing-event-time.ini", 0, start + 5 * second);
        Sample(positive, start + 12 * second);
        if (scenario.Unique)
        {
            Check(repo.Rows.Count == index + 1 && row.PeerDeviceId == pc && row.ConfirmedDeviceId == pc
                && row.OperatorName == "Alice" && row.OperatorSource == "auto" && service.GetStatus().PeerSource == "file-trace",
                "UU simulation: 31 successful opens plus one invalid path or failed open backfill the original row");
        }
        else
        {
            Check(row.IsActive && row.PeerDeviceId == null && row.ConfirmedDeviceId == null && row.OperatorName == null,
                "UU simulation: 31 successes plus a successful or unverified 36-character filename stay unresolved");
            if (!scenario.Status.HasValue)
            {
                complete(alternateRequest, start + 5 * second, notFound);
                Sample(positive, start + 13 * second);
                Check(row.PeerDeviceId == pc, "UU simulation: late failure resolves a previously unverified competing request");
            }
        }
        Close(start + 15 * second);
    }

    long phoneStart = 185 * second;
    Open(phone + ".ini", phoneStart - second / 10, phoneStart);
    Sample(positive, phoneStart);
    Sample(positive, phoneStart + 12 * second);
    Check(repo.Rows[^1].PeerDeviceId == phone && repo.Rows[^1].OperatorName == null
        && !service.GetStatus().IdentityPending && service.GetDeviceBindingState().Observations.Any(row => row.ConfirmedDeviceId == phone),
        "UU simulation: a phone open just before detection identifies the unbound device");
    Close(phoneStart + 14 * second);

    long phoneReconnect = 203 * second;
    Open(phone + ".ini", phoneReconnect, phoneReconnect);
    Sample(positive, phoneReconnect);
    long cutoff = phoneReconnect + 3 * second;
    Sample(missed, cutoff);
    Open(pc + ".ini", cutoff + second, cutoff + second);
    Sample(missed, cutoff + 3 * second);
    var shortPhoneRow = repo.Rows[^1];
    Check(!shortPhoneRow.IsActive && shortPhoneRow.PeerDeviceId == phone && shortPhoneRow.EndReason == "normal",
        "UU simulation: the same phone ID is written at short-session close, excluding new opens after the first miss");
    Open(phone + ".ini", cutoff, cutoff + 3 * second);
    Sample(positive, cutoff + 4 * second);
    Sample(positive, cutoff + 16 * second);
    Check(repo.Rows[^1].PeerDeviceId == pc && repo.Rows.Count == 7 && shortPhoneRow.PeerDeviceId == phone,
        "UU simulation: quick switch reuses only the new PC event and never changes the closed phone row");
    Close(cutoff + 18 * second);

    var logs = Serilog.Log.Events;
    Check(logs.Any(e => e.Message.StartsWith("UU file create:") && e.Args.Last() is "non-ini")
        && logs.Any(e => e.Message.StartsWith("UU file create:") && e.Args.Last() is "pid-mismatch")
        && logs.Any(e => e.Message.StartsWith("UU file create:") && e.Args.Last() is "missing-event-qpc")
        && logs.Any(e => e.Message.StartsWith("UU file decision:") && e.Args.Contains(UuFileCorrelationStatus.Conflict))
        && logs.Any(e => e.Message.StartsWith("UU identity write:") && e.Args[0] is "close-update" && e.Args[1] is "ok"),
        "UU simulation: diagnostics distinguish path, PID, timestamp, correlation and database result");
    Check(logs.Any(e => e.Args.Contains(UuFileOpenTracker.MaskDeviceId(pc)))
        && !logs.SelectMany(e => e.Args.OfType<string>()).Any(value => value.Contains(pc) || value.Contains(phone) || value.Contains(otherIni)),
        "UU simulation: diagnostics contain comparable tokens without raw IDs or paths");

    long unavailableStart = 230 * second;
    typeof(UuFileOpenTracker).GetField("_unavailable", privateInstance)!.SetValue(tracker, true);
    Sample(positive, unavailableStart);
    Sample(positive, unavailableStart + 12 * second);
    Check(tracker.IsUnavailable && service.GetStatus() is { Status: "occupied", PeerDeviceId: null, OperatorName: null, IdentityPending: false }
        && repo.Rows.Last().ConfirmedDeviceId == null, "UU: unavailable tracing leaves occupancy and identity independent");
    Close(unavailableStart + 15 * second);

    long uiVetoStart = 250 * second;
    Open(pc + ".ini", uiVetoStart, uiVetoStart);
    UuControllerUi.Current = new("Multiple controllers", 2, null);
    Sample(positive, uiVetoStart);
    Check(service.GetStatus(includeProvisional: true) is { Conflict: true, IdentityPending: false, OperatorName: null },
        "UU: UIA reports multiple controllers before the file window is ready");
    UuControllerUi.Current = null;
    Close(uiVetoStart + 3 * second);
    Check(repo.Rows[^1].PeerDeviceId == null, "UU simulation: an observed UI veto survives a short session's close");

    long failedWriteStart = 260 * second;
    Open(pc + ".ini", failedWriteStart, failedWriteStart);
    Sample(positive, failedWriteStart);
    Sample(missed, failedWriteStart + 3 * second);
    repo.FailIdentityOnce = true;
    try
    {
        Sample(missed, failedWriteStart + 6 * second);
        Check(false, "UU simulation: a write failure at close is visible");
    }
    catch (InvalidOperationException ex) when (ex.Message == "isolated identity write failure")
    {
        Check(!repo.Rows[^1].IsActive && repo.Rows[^1].PeerDeviceId == null && service.GetActiveSessionId() == null
            && logs.Any(e => e.Message.StartsWith("UU identity write:") && e.Args[0] is "close-update" && e.Args[1] is "failed"),
            "UU simulation: a failed close-time backfill is logged and the occupancy row still ends");
    }

    settings.MemberDevices.Add(new() { Tool = "uuremote", DeviceId = phone, MemberName = "Alice" });
    long continuousStart = 280 * second;
    Open(phone + ".ini", continuousStart, continuousStart);
    Sample(positive, continuousStart);
    Sample(positive, continuousStart + 15 * second);
    var oldRow = repo.Rows[^1];
    Check(oldRow.PeerDeviceId == phone && oldRow.OperatorSource == "auto", "UU simulation: phone starts with auto attribution");
    Open(phone.ToUpperInvariant() + ".ini", continuousStart + 30 * second, continuousStart + 30 * second);
    Open(otherIni, continuousStart + 31 * second, continuousStart + 31 * second, completion: notFound);
    Sample(positive, continuousStart + 33 * second);
    Check(service.GetActiveSessionId() == oldRow.Id, "UU simulation: a repeat or failed file open cannot split occupancy");

    long switchTime = continuousStart + 47 * second;
    for (int i = 0; i < 31; i++)
    {
        long eventTicks = switchTime + i * second / 5;
        Open(pc + ".ini", eventTicks, eventTicks);
        if (i == 10)
        {
            Sample(positive, eventTicks);
            Check(!oldRow.IsActive && oldRow.EndReason == "controller_changed" && oldRow.PeerDeviceId == phone
                && service.GetStatus(includeProvisional: true) is { IsRemote: true, PeerDeviceId: pc, PeerSource: "file-trace-provisional", RememberableDevice: null }
                && repo.Rows[^1].PeerDeviceId == null && repo.Rows[^1].OperatorSource == "",
                "UU simulation: handoff shows the new provisional identity and releases old attribution without storing the new ID");
        }
    }
    var newRow = repo.Rows[^1];
    Sample(positive, switchTime + 12 * second);
    Check(newRow.Id != oldRow.Id && newRow.PeerDeviceId == pc && oldRow.PeerDeviceId == phone,
        "UU simulation: successful late PC events write only the new row");
    long uncertainSwitch = switchTime + 30 * second;
    Open(phone + ".ini", uncertainSwitch, uncertainSwitch, completion: null);
    Sample(positive, uncertainSwitch + 3 * second);
    Sample(positive, uncertainSwitch + 12 * second);
    Check(!newRow.IsActive && service.GetStatus() is { IsRemote: true, PeerDeviceId: null, OperatorName: null }
        && repo.Rows[^1].ConfirmedDeviceId == null,
        "UU simulation: an unverified new device leaves continuous occupancy unattributed");
    Close(uncertainSwitch + 14 * second);

    long timing = 400 * second;
    var wall = new DateTimeOffset(new DateTime(2026, 12, 4, 0, 21, 32));
    void At(DetectionResult detection, int offset) =>
        service.ApplyDetection(detection, timing + offset * second, wall.AddSeconds(offset));
    At(positive, 0);
    var historical = repo.Rows[^1];
    At(missed, 3);
    At(positive, 6);
    At(missed, 9);
    At(new DetectionResult { IsDetected = false, ProbeUnavailable = true }, 10);
    At(positive, 12);
    Open(phone + ".ini", timing + 8 * second, timing + 8 * second, completion: null);
    ulong lateRequest = request;
    At(missed, 15);
    Check(service.GetActiveSessionId() == historical.Id && historical.IsActive,
        "first reliable miss keeps current occupation after recovery and an unavailable sample");
    At(missed, 18);
    Check(!historical.IsActive && historical.EndTime == "2026-12-04 00:21:47" && historical.PeerDeviceId == null,
        "confirmed end persists the first reliable miss from the 18-second field sequence");
    At(positive, 19);
    complete(lateRequest, timing + 20 * second, 0);
    At(positive, 24);
    Check(historical.PeerDeviceId == phone && historical.OperatorName == "Alice" && repo.Rows[^1].Id != historical.Id
        && service.GetStatus().PeerDeviceId == null && service.GetStatus().OperatorName == null,
        "a late completion updates only the timed-out history row, even with the next connection active");
    Close(timing + 27 * second);

    foreach (var (otherTool, index) in new[] { "sunlogin", "todesk" }.Select((tool, index) => (tool, index)))
    {
        long start = timing + (40 + 25 * index) * second;
        Open(pc + ".ini", start - second, start - second);
        Sample(positive, start);
        var singleToolRow = repo.Rows[^1];
        Check(service.GetStatus(includeProvisional: true).OperatorName == "Alice", "UU: single-tool display is provisional before overlap");
        var overlap = new DetectionResult
        {
            ActiveToolIds = ["uuremote", otherTool], ActiveToolNames = ["uuremote", otherTool], RemoteType = "uuremote + " + otherTool
        };
        Sample(overlap, start + second);
        Check(service.GetStatus(includeProvisional: true) is { Conflict: true, ActiveToolCount: 2, OperatorName: null,
                PeerDeviceId: null, IdentityPending: false, RememberableDevice: null }
            && singleToolRow.OperatorName == null && repo.Rows[^1].OperatorName == null,
            "UU: overlap with " + otherTool + " immediately suppresses the individual operator and leaves both rows unattributed");
        Close(start + 14 * second);
    }

    long bufferStart = timing + 90 * second;
    Open(pc + ".ini", bufferStart, bufferStart);
    Sample(positive, bufferStart + second);
    // The second file starts in the delivery buffer, one second before the final sample.
    Open(phone + ".ini", bufferStart + 12 * second, bufferStart + 12 * second);
    Sample(positive, bufferStart + 13 * second);
    var ambiguous = repo.Rows[^1];
    Check(service.GetStatus(includeProvisional: true) is { Conflict: true, OperatorName: null }
        && ambiguous.PeerDeviceId == null && ambiguous.OperatorName == null,
        "UU: an additional controller in the delivery buffer vetoes the final single-device decision");
    Close(bufferStart + 15 * second);
    Sample(missed, bufferStart + 26 * second);
    Check(ambiguous.ConfirmedDeviceId == null && ambiguous.OperatorName == null,
        "UU: deferred close attribution also respects the competing device in the delivery buffer");

    File.WriteAllText(Path.Combine(AppPaths.DataDirectory, "uu_peers.json"), """{"fixture-local-pc":"Old desktop"}""");
    Check(UuPeerNameCache.TryGet(pc) == "Old desktop" && UuPeerNameCache.Get(pc) == null,
        "UU: legacy names are historical and not verified profiles");
    var lateCli = new TaskCompletionSource<UuDeviceProfile?>(TaskCreationOptions.RunContinuationsAsynchronously);
    UuDeviceCatalog.Lookup = id => id == pc ? lateCli.Task : Task.FromResult<UuDeviceProfile?>(null);
    long uiStart = bufferStart + 30 * second;
    Open(pc + ".ini", uiStart, uiStart);
    UuControllerUi.Current = new("Working PC", 1, null);
    Sample(positive, uiStart + second / 50);
    Check(service.GetStatus(true).OperatorName == null && repo.Rows[^1].PeerDeviceId == null,
        "UU: a matching name cannot bypass debounce or prove an ID");
    UuControllerUi.Current = new("Phone", 1, null);
    Sample(positive, uiStart + second);
    Check(service.GetStatus(true) is { PeerDeviceId: pc, OperatorName: "Alice", RememberableDevice: null },
        "UU: changing a display name cannot change provisional file identity");
    Sample(positive, uiStart + 13 * second);
    Check(repo.Rows[^1].ConfirmedDeviceId == pc && repo.Rows[^1].OperatorName == "Alice",
        "UU: only the unique successful file determines the binding");
    UuControllerUi.Current = new("Renamed desktop", 1, null);
    Sample(positive, uiStart + 15 * second);
    UuControllerUi.Current = null;
    lateCli.SetResult(new("Older CLI", "Windows", DateTimeOffset.UtcNow.AddMinutes(-5)));
    Sample(positive, uiStart + 18 * second);
    Check(service.GetStatus() is { PeerDeviceName: "Renamed desktop", PeerPlatform: "Windows" }
        && repo.Rows[^1].PeerDeviceName == "Renamed desktop" && UuPeerNameCache.TryGet(pc) == "Renamed desktop"
        && UuPeerNameCache.Get(pc) is { NameSource: "ui", NameUpdatedAt: not null },
        "UU 1457: lock retains renamed UI label and older CLI supplies only platform");
    var currentCli = new UuDeviceProfile("New CLI", "Windows", DateTimeOffset.UtcNow.AddSeconds(2));
    UuDeviceCatalog.Lookup = _ => Task.FromResult<UuDeviceProfile?>(currentCli);
    Sample(positive, uiStart + 21 * second);
    var afterSwitch = new TaskCompletionSource<UuDeviceProfile?>();
    UuDeviceCatalog.Lookup = _ => afterSwitch.Task;
    Sample(positive, uiStart + 24 * second);
    var saved = repo.Rows[^1];
    Check(saved.PeerDeviceName == "New CLI" && saved.OperatorName == "Alice" && UuPeerNameCache.Get(pc)?.NameSource == "cli",
        "UU: a newer exact-ID CLI observation updates the same row without assigning a member");
    Open(phone + ".ini", uiStart + 25 * second, uiStart + 25 * second);
    UuDeviceCatalog.Lookup = _ => Task.FromResult<UuDeviceProfile?>(null);
    Sample(positive, uiStart + 27 * second);
    afterSwitch.SetResult(new("Wrong device", "Windows", DateTimeOffset.UtcNow.AddMinutes(1)));
    Sample(positive, uiStart + 39 * second);
    Sample(positive, uiStart + 42 * second);
    Check(saved.EndReason == "controller_changed" && saved.PeerDeviceName == "New CLI"
        && service.GetStatus() is { PeerDeviceId: phone, PeerPlatform: null, PeerDeviceName: null }
        && UuPeerNameCache.Get(phone) == null && UuPeerNameCache.Get(pc)?.Name == "New CLI",
        "UU: a delayed response cannot overwrite the next device or the closed row");
}

{
    var repo = new MemoryRemoteRepo();
    var settings = new AppSettings { RemoteMonitorInterval = 10, MemberRoster = ["Alice"], MemberDevices = [new()
        { Tool = "uuremote", DeviceId = "wakeup-pc", MemberName = "Alice" }] };
    using var service = new RemoteMonitorService(settings, repo);
    var tracker = Field<UuFileOpenTracker>(service, "_uuFileTracker");
    var correlation = Field<UuFileOpenCorrelator>(tracker, "_correlator");
    var gate = Field<object>(tracker, "_gate");
    SelectTool("uuremote");
    await service.StartAsync(CancellationToken.None);
    try
    {
        Check(SpinWait.SpinUntil(() => service.GetStatus().IdentityPending, 2000), "UU loop: the first scheduled check opens the correlation window");
        void Inject(string id)
        {
            lock (gate) correlation.RecordOpen(id, Stopwatch.GetTimestamp());
            Field<Action>(tracker, "CandidateArrived")();
        }
        Inject("wakeup-pc");
        Check(SpinWait.SpinUntil(() => service.GetStatus(includeProvisional: true).OperatorName == "Alice", 2000),
            "UU loop: candidate arrival plus debounce wakes display before the 10-second poll");
        ProcessDetector.Result = new() { IsDetected = false, ActiveToolIds = [], ActiveToolNames = [] };
        Inject("wakeup-phone");
        Check(SpinWait.SpinUntil(() => service.GetStatus(includeProvisional: true) is { IsRemote: true, Conflict: true, OperatorName: null }, 2000),
            "UU loop: a second candidate clears the provisional operator immediately despite a transient occupancy miss");
        Check(repo.Rows.Single().OperatorName == null && repo.IdentityUpdates == 0,
            "UU loop: neither wakeup persists the individual operator");
    }
    finally { await service.StopAsync(CancellationToken.None); }
}

{
    var repo = new MemoryRemoteRepo();
    using var service = new RemoteMonitorService(new AppSettings(), repo);
    var popups = Field<SunloginPopupCorrelator>(Field<SunloginPopupWatcher>(service, "_sunloginPopups"), "_correlator");
    long start = Stopwatch.GetTimestamp(), second = Stopwatch.Frequency;
    SelectTool("sunlogin");
    service.ApplyDetection(ProcessDetector.Result, start);
    Check(service.GetStatus().IdentityPending, "Sunlogin: initial popup wait reports identity pending");
    service.ApplyDetection(ProcessDetector.Result, start + 15 * second);
    Check(!service.GetStatus().IdentityPending, "Sunlogin: initial wait ends without disabling late OCR");
    var missed = new DetectionResult { IsDetected = false, ActiveToolIds = [], ActiveToolNames = [] };
    service.ApplyDetection(missed, start + 18 * second);
    service.ApplyDetection(missed, start + 21 * second);
    popups.RecordPopup("模拟向日葵设备", start + second);
    service.ApplyDetection(missed, start + 27 * second);
    Check(repo.Rows.Single() is { IsActive: false, PeerDeviceName: "模拟向日葵设备", OperatorName: null }
        && !service.GetStatus().IsRemote, "late Sunlogin OCR updates the closed device name without attributing an operator");
}

foreach (bool buffered in new[] { true, false })
{
    var repo = new MemoryRemoteRepo();
    using var service = new RemoteMonitorService(new AppSettings(), repo);
    var watcher = Field<SunloginPopupWatcher>(service, "_sunloginPopups");
    var popups = Field<SunloginPopupCorrelator>(watcher, "_correlator");
    SelectTool("sunlogin");
    // Keep the desktop poller idle. These observations enter at its correlation boundary.
    if (buffered) popups.RecordPopup("Xiaomi 2206123SC", Stopwatch.GetTimestamp());
    Tick(service);
    Check(repo.Rows.Single().PeerDeviceName == (buffered ? "Xiaomi 2206123SC" : null),
        $"Sunlogin: session insert with buffered popup={buffered}");
    if (!buffered) popups.RecordPopup("Xiaomi 2206123SC", Stopwatch.GetTimestamp());
    Tick(service);
    var row = repo.Rows.Single();
    Check(service.GetStatus() is { PeerDeviceName: "Xiaomi 2206123SC", PeerDeviceId: null, OperatorName: null, RememberableDevice: null }
        && row is { PeerDeviceName: "Xiaomi 2206123SC", ConfirmedDeviceId: null, PeerDeviceId: null, OperatorName: null },
        "Sunlogin: full name is recorded without a device ID or operator");
    int updates = repo.IdentityUpdates;
    popups.RecordPopup("Xiaomi 2206123SC", Stopwatch.GetTimestamp());
    Tick(service);
    Check(repo.Rows.Count == 1 && repo.IdentityUpdates == updates, "Sunlogin: duplicate / disappearing popup does not rewrite identity");

    if (buffered)
    {
        popups.RecordPopup("ATOM-QIN-LU", Stopwatch.GetTimestamp());
        repo.FailAddOnce = true;
        try { Tick(service); Check(false, "Sunlogin: failed handoff insert is visible"); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException)
        { Check(true, "Sunlogin: failed handoff insert is visible"); }
        Tick(service);
        Check(repo.Rows.Count == 2 && row is { IsActive: false, EndReason: "controller_changed", PeerDeviceName: "Xiaomi 2206123SC" }
            && repo.Rows[1] is { IsActive: true, PeerDeviceName: "ATOM-QIN-LU", PeerDeviceId: null, OperatorName: null },
            "Sunlogin: distinct popup hands off cleanly, including persistence retry");
    }
    Disconnect(service);
    Check(repo.Rows.Last().PeerDeviceName == (buffered ? "ATOM-QIN-LU" : "Xiaomi 2206123SC"),
        "Sunlogin: session history retains the full name after disconnect");
}

foreach (bool conflict in new[] { false, true })
{
    var repo = new MemoryRemoteRepo();
    using var service = new RemoteMonitorService(new AppSettings(), repo);
    var popups = Field<SunloginPopupCorrelator>(Field<SunloginPopupWatcher>(service, "_sunloginPopups"), "_correlator");
    SelectTool("sunlogin");
    if (conflict)
    {
        popups.RecordPopup("PC", Stopwatch.GetTimestamp());
        popups.RecordPopup("Phone", Stopwatch.GetTimestamp());
    }
    Tick(service);
    Check(service.GetStatus() is { Status: "occupied", PeerDeviceName: null, OperatorName: null }
        && repo.Rows.Single().PeerDeviceName == null,
        $"Sunlogin: {(conflict ? "conflicting" : "unavailable")} popup evidence never affects occupancy");
    Disconnect(service);
}

{
    var repo = new MemoryRemoteRepo();
    using var service = new RemoteMonitorService(new AppSettings(), repo);
    var popups = Field<SunloginPopupCorrelator>(Field<SunloginPopupWatcher>(service, "_sunloginPopups"), "_correlator");
    SelectTool("todesk");
    Tick(service);
    Check(!service.GetStatus().IdentityPending, "ToDesk: no automatic identification window is advertised");
    popups.RecordPopup("New PC", Stopwatch.GetTimestamp());
    SelectTool("sunlogin");
    Tick(service);
    Check(repo.Rows.Count == 2 && repo.Rows[0].EndReason == "tool_changed" && repo.Rows[1].PeerDeviceName == "New PC",
        "Sunlogin: popup observed before tool switch belongs to its own connection");
}

// UU 3-second false-positive pending-confirmation & lifecycle tests (Sentinel 4.56)
{
    var nonPublic = BindingFlags.Instance | BindingFlags.NonPublic;
    long sec = Stopwatch.Frequency;
    var settings = new AppSettings
    {
        MemberRoster = ["Alice", "Bob"],
        MemberDevices =
        [
            new() { Tool = "uuremote", DeviceId = "ae-phone-5u", MemberName = "Alice" },
            new() { Tool = "uuremote", DeviceId = "pc-office-01", MemberName = "Bob" }
        ]
    };
    var repo = new MemoryRemoteRepo();
    using var service = new RemoteMonitorService(settings, repo);
    var tracker = Field<UuFileOpenTracker>(service, "_uuFileTracker");
    var trackerTargets = Field<Dictionary<int, string?>>(tracker, "_expectedSuffixes");
    const int uuPid = 8801;
    trackerTargets[uuPid] = suffix;
    var recordCreate = typeof(UuFileOpenTracker).GetMethod("RecordCreate", nonPublic)!;
    var recordComplete = typeof(UuFileOpenTracker).GetMethod("RecordCompletion", nonPublic)!;
    ulong reqId = 50000;
    void OpenIni(string deviceId, long eventTicks, int? completion = 0)
    {
        reqId++;
        recordCreate.Invoke(tracker, [uuPid, 1, 1, 8, @"\Device\HarddiskVolume3" + suffix + deviceId + ".ini", eventTicks, eventTicks, reqId]);
        if (completion.HasValue)
            recordComplete.Invoke(tracker, [reqId, eventTicks + sec / 100, completion.Value]);
    }
    DetectionResult WeakUdp(long currentSec, long streakStart, long streakEnd, long latestTraffic, int qualifying = 3) => new()
    {
        IsDetected = true,
        RemoteType = "UU远程",
        ActiveToolIds = ["uuremote"],
        ActiveToolNames = ["UU远程"],
        RunningToolNames = [],
        MatchedSignals = ["uuremote:udp"],
        Source = "process,udp",
        Confidence = "medium",
        Message = "检测到 UU远程 远程会话",
        UuUdpSnapshot = new UuUdpSnapshot(true, currentSec, streakStart, streakEnd, latestTraffic, qualifying, "t-3:80K,t-2:84K,t-1:76K")
    };
    DetectionResult StrongWindow() => new()
    {
        IsDetected = true,
        RemoteType = "UU远程",
        ActiveToolIds = ["uuremote"],
        ActiveToolNames = ["UU远程"],
        RunningToolNames = [],
        MatchedSignals = ["uuremote:window"],
        Source = "process,window",
        Confidence = "high",
        Message = "检测到 UU远程 远程会话"
    };
    DetectionResult IdleUu() => new()
    {
        IsDetected = false,
        RemoteType = null,
        ActiveToolIds = [],
        ActiveToolNames = [],
        RunningToolNames = ["UU远程"],
        MatchedSignals = ["background_process"],
        Source = "process",
        Confidence = "low",
        Message = "UU远程 正在后台运行，未检测到远程会话"
    };

    var tBase = new DateTimeOffset(new DateTime(2026, 12, 12, 14, 20, 0));
    long qBase = 1000 * sec;
    void At(DetectionResult r, long offsetSec) =>
        service.ApplyDetection(r, qBase + offsetSec * sec, tBase.AddSeconds(offsetSec));

    // 1) Single UDP burst then silence -> filtered, 0 DB rows, clean idle status
    At(WeakUdp(1013, 1010, 1012, 1012), 13);
    var pendingStatus = service.GetStatus(includeProvisional: true);
    Check(!pendingStatus.IsRemote && pendingStatus.Status == "idle" && repo.Rows.Count == 0
        && !pendingStatus.MatchedSignals.Contains("uuremote:udp") && pendingStatus.RunningTools.Contains("UU远程"),
        "UU 4.56 [1]: single weak UDP burst enters silent pending without DB row or HUD alert");
    At(IdleUu(), 16);
    Check(!service.GetStatus().IsRemote && repo.Rows.Count == 0,
        "UU 4.56 [1b]: single UDP burst followed by silence cancels candidate cleanly");

    // 3) Same 3s UDP burst re-evaluated by adjacent sliding windows (t=23,24,25) -> never double-counted
    At(WeakUdp(1023, 1020, 1022, 1022), 23);
    At(WeakUdp(1024, 1020, 1022, 1022), 24);
    At(WeakUdp(1025, 1020, 1022, 1022), 25);
    Check(!service.GetStatus().IsRemote && repo.Rows.Count == 0,
        "UU 4.56 [3]: same 3s UDP burst reused across sliding-window polls cannot self-confirm");
    At(IdleUu(), 26);
    Check(repo.Rows.Count == 0, "UU 4.56 [3b]: reused burst cancels once window ages out");

    // 13) Exact simulated server 1429-1433 timelines (9s/12s repeating isolated 3s bursts)
    // 1429: 14:21:56 (offset 116), .ini opened -5.265s prior, 3s burst with no traffic after 115
    OpenIni("ae-phone-5u", qBase + 116 * sec - (long)(5.265 * sec));
    At(WeakUdp(1116, 1113, 1115, 1115), 116);
    At(IdleUu(), 119);
    // 1430: 14:22:05 (offset 125), no fresh .ini (-14.28s)
    At(WeakUdp(1125, 1122, 1124, 1124), 125);
    At(IdleUu(), 128);
    // 1431: 14:22:14 (offset 134), no fresh .ini (-23.31s)
    At(WeakUdp(1134, 1131, 1133, 1133), 134);
    At(IdleUu(), 137);
    // 1432: +4400s, 1433: +4412s
    At(WeakUdp(5516, 5513, 5515, 5515), 4516);
    At(IdleUu(), 4519);
    At(WeakUdp(5528, 5525, 5527, 5527), 4528);
    At(IdleUu(), 4531);
    Check(repo.Rows.Count == 0 && !service.GetStatus().IsRemote,
        "UU 4.56 [13]: simulated server 1429-1433 isolated 3s bursts produce 0 false sessions");

    // 4 & 12) Sustained UDP (>=5s) without window or file open -> confirmed, start time backfilled, disconnect end time backfilled
    long s4 = 4600;
    At(WeakUdp(s4, s4 - 3, s4 - 1, s4 - 1), s4);
    Check(repo.Rows.Count == 0, "UU 4.56 [4a]: headless sustained UDP starts in pending");
    At(WeakUdp(s4 + 3, s4 - 2, s4 + 2, s4 + 2, 5), s4 + 3);
    Check(repo.Rows.Count == 1 && service.GetStatus().IsRemote
        && repo.Rows[0].StartTime == tBase.AddSeconds(s4).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
        "UU 4.56 [4b/12a]: sustained new UDP confirms headless session and backfills StartTime to first detection");

    // 8) Brief signal loss during active session then recovery -> single continuous session, no split
    At(IdleUu(), s4 + 6);
    Check(service.GetStatus().IsRemote && repo.Rows.Count == 1, "UU 4.56 [8a]: single miss during active session keeps occupancy");
    At(WeakUdp(s4 + 9, s4 + 6, s4 + 8, s4 + 8), s4 + 9);
    Check(service.GetStatus().IsRemote && repo.Rows.Count == 1, "UU 4.56 [8b]: weak UDP recovery cancels pending end without re-entering pending");
    // Disconnect and verify end-time backfill
    At(IdleUu(), s4 + 12);
    At(IdleUu(), s4 + 15);
    Check(!service.GetStatus().IsRemote && !repo.Rows[0].IsActive
        && repo.Rows[0].EndTime == tBase.AddSeconds(s4 + 12).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
        "UU 4.56 [12b]: disconnect end time still backfills to first miss");

    // 2) Residual .ini open from previous closed session (<= previousCutoff) cannot confirm a new UDP burst
    long s2 = s4 + 20;
    OpenIni("ae-phone-5u", qBase + (s4 + 10) * sec); // strictly before cutoff (s4 + 12)
    At(WeakUdp(s2, s2 - 3, s2 - 1, s2 - 1), s2);
    At(WeakUdp(s2 + 3, s2 - 2, s2, s2), s2 + 3); // only +1 streak second (not >=+2), requires fresh post-cutoff file open
    Check(repo.Rows.Count == 1 && !service.GetStatus().IsRemote,
        "UU 4.56 [2]: residual file open before previous cutoff cannot confirm a new UDP burst");
    At(IdleUu(), s2 + 6);

    // 5) Explicit UU window before UDP reaches sustained threshold -> immediate confirmation + backfilled StartTime
    long s5 = s2 + 20;
    At(WeakUdp(s5, s5 - 3, s5 - 1, s5 - 1), s5);
    Check(repo.Rows.Count == 1, "UU 4.56 [5a]: initial UDP enters pending");
    At(StrongWindow(), s5 + 1);
    Check(repo.Rows.Count == 2 && service.GetStatus().IsRemote
        && repo.Rows[1].StartTime == tBase.AddSeconds(s5).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
        "UU 4.56 [5b]: explicit UU window confirms pending candidate immediately and preserves original StartTime");
    At(IdleUu(), s5 + 4);
    At(IdleUu(), s5 + 7);

    // 6) Real short connection disconnecting before 12s identity confirmation finishes -> confirmed via udp+file, resolved on close
    long s6 = s5 + 20;
    OpenIni("ae-phone-5u", qBase + (s6 - 2) * sec);
    At(WeakUdp(s6, s6 - 3, s6 - 1, s6 - 1), s6);
    Check(repo.Rows.Count == 2, "UU 4.56 [6a]: short phone connect enters pending on poll 1");
    At(WeakUdp(s6 + 3, s6 - 2, s6, s6), s6 + 3); // +1 new UDP second + fresh post-cutoff .ini open
    Check(repo.Rows.Count == 3 && service.GetStatus(includeProvisional: true) is { IsRemote: true, OperatorName: "Alice", PeerSource: "file-trace-provisional" }
        && repo.Rows[2].StartTime == tBase.AddSeconds(s6).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
        "UU 4.56 [6b]: fresh file open + new UDP second confirms short phone connection with immediate provisional identity");
    At(IdleUu(), s6 + 6);
    Check(service.GetStatus(includeProvisional: true) is { IsRemote: true, OperatorName: "Alice", PeerDeviceId: "ae-phone-5u", IdentityPending: false, Conflict: false }
        && service.GetStatus() is { IsRemote: true, OperatorName: null, PeerDeviceId: null },
        "UU 4.57 [6b2]: first miss (Remote end pending) preserves provisional display identity without leaking to default status");
    At(IdleUu(), s6 + 9);
    Check(!repo.Rows[2].IsActive && repo.Rows[2].PeerDeviceId == "ae-phone-5u" && repo.Rows[2].OperatorName == "Alice"
        && repo.Rows[2].EndTime == tBase.AddSeconds(s6 + 6).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
        "UU 4.56 [6c]: short phone connection disconnecting before 12s resolves identity at close with accurate start/end");

    // 7 & 9) Confirmed phone session (started via UDP-only): repeated same-device open does not split; fast handoff to PC splits cleanly
    long s7 = s6 + 20;
    OpenIni("ae-phone-5u", qBase + (s7 - 1) * sec);
    At(WeakUdp(s7, s7 - 3, s7 - 1, s7 - 1), s7);
    At(WeakUdp(s7 + 3, s7 - 2, s7 + 2, s7 + 2, 5), s7 + 3);
    At(WeakUdp(s7 + 12, s7 + 7, s7 + 11, s7 + 11, 5), s7 + 12);
    var phoneRow = repo.Rows[^1];
    Check(phoneRow.PeerDeviceId == "ae-phone-5u" && phoneRow.OperatorName == "Alice",
        "UU 4.56 [7a]: UDP-only phone session completes full identity confirmation at FirstDetected + 12s");
    // 9) Repeated open by same device
    OpenIni("ae-phone-5u", qBase + (s7 + 15) * sec);
    At(WeakUdp(s7 + 16, s7 + 11, s7 + 15, s7 + 15, 5), s7 + 16);
    Check(repo.Rows.Count == 4 && service.GetActiveSessionId() == phoneRow.Id,
        "UU 4.56 [9]: repeated config file open by same device does not create duplicate session");
    // 7) Fast handoff to PC
    OpenIni("pc-office-01", qBase + (s7 + 18) * sec);
    At(WeakUdp(s7 + 20, s7 + 15, s7 + 19, s7 + 19, 5), s7 + 20);
    Check(repo.Rows.Count == 5 && !phoneRow.IsActive && phoneRow.EndReason == "controller_changed"
        && service.GetStatus(includeProvisional: true) is { IsRemote: true, OperatorName: "Bob", PeerDeviceId: "pc-office-01" },
        "UU 4.56 [7b]: confirmed phone session fast handoff to PC splits immediately without pending delay");
    At(WeakUdp(s7 + 32, s7 + 27, s7 + 31, s7 + 31, 5), s7 + 32);
    Check(repo.Rows[^1].PeerDeviceId == "pc-office-01" && repo.Rows[^1].OperatorName == "Bob",
        "UU 4.56 [7c]: PC handoff row persists Bob after full confirmation window");
    At(IdleUu(), s7 + 35);
    At(IdleUu(), s7 + 38);

    // 10) Unbound device / ETW unavailable -> sustained UDP still records real session cleanly
    long s10 = s7 + 50;
    typeof(UuFileOpenTracker).GetField("_unavailable", nonPublic)!.SetValue(tracker, true);
    At(WeakUdp(s10, s10 - 3, s10 - 1, s10 - 1), s10);
    At(WeakUdp(s10 + 3, s10 - 2, s10 + 2, s10 + 2, 5), s10 + 3);
    Check(repo.Rows.Count == 6 && service.GetStatus() is { IsRemote: true, PeerDeviceId: null, OperatorName: null },
        "UU 4.56 [10]: ETW unavailable + unbound device still records sustained UDP session cleanly");
    At(IdleUu(), s10 + 6);
    At(IdleUu(), s10 + 9);
    typeof(UuFileOpenTracker).GetField("_unavailable", nonPublic)!.SetValue(tracker, false);

    // 4.57 regression: exact 1444 timeline (window-detected short phone session disconnecting at ~12s before next positive confirmation)
    long s1444 = s10 + 20;
    OpenIni("ae-phone-5u", qBase + s1444 * sec);
    At(StrongWindow(), s1444);
    At(StrongWindow(), s1444 + 1);
    Check(service.GetStatus(includeProvisional: true) is { IsRemote: true, OperatorName: "Alice", PeerSource: "file-trace-provisional" },
        "UU 4.57 [1444a]: short window-detected phone session shows provisional operator before 12s");
    At(IdleUu(), s1444 + 12);
    Check(service.GetStatus(includeProvisional: true) is { IsRemote: true, OperatorName: "Alice", PeerDeviceId: "ae-phone-5u", Conflict: false },
        "UU 4.57 [1444b]: Remote end pending at 12s retains provisional operator across HUD/Web instead of flashing unidentified");
    At(IdleUu(), s1444 + 15);
    var row1444 = repo.Rows[^1];
    Check(!row1444.IsActive && row1444.PeerDeviceId == "ae-phone-5u" && row1444.OperatorName == "Alice"
        && !service.GetStatus(includeProvisional: true).IsRemote,
        "UU 4.57 [1444c]: confirmed disconnect closes 1444 cleanly with resolved identity");

    // 4.57 safety: conflict arriving during Remote end pending still revokes provisional operator immediately
    long s1444Conflict = s1444 + 20;
    OpenIni("ae-phone-5u", qBase + s1444Conflict * sec);
    At(StrongWindow(), s1444Conflict);
    At(StrongWindow(), s1444Conflict + 1);
    OpenIni("pc-office-01", qBase + (s1444Conflict + 3) * sec);
    At(IdleUu(), s1444Conflict + 4);
    Check(service.GetStatus(includeProvisional: true) is { IsRemote: true, Conflict: true, OperatorName: null, PeerDeviceId: null },
        "UU 4.57 [1444-conflict]: competing device during Remote end pending still revokes provisional identity immediately");
    At(IdleUu(), s1444Conflict + 7);

    // Replay the production five-second window at every offset of the default three-second poll.
    long scenarioStart = s1444Conflict + 30;
    foreach (bool withFile in new[] { false, true })
    foreach (int length in new[] { 3, 4, 5, 6, 7, 8 })
    foreach (int phase in new[] { 0, 1, 2 })
    {
        var window = new UuUdpWindow();
        int before = repo.Rows.Count;
        if (withFile) OpenIni("ae-phone-5u", qBase + scenarioStart * sec);
        for (int t = 0; t <= length + 10; t++)
        {
            if (t > 0 && t <= length) window.Add(scenarioStart + t - 1, 80 * 1024);
            if (t % 3 != phase) continue;
            var snapshot = window.Snapshot(scenarioStart + t);
            var sample = snapshot.HasTraffic
                ? WeakUdp(snapshot.CurrentSecond, snapshot.StreakStartSecond, snapshot.StreakEndSecond,
                    snapshot.LatestTrafficSecond, snapshot.QualifyingSeconds)
                : IdleUu();
            At(sample, scenarioStart + t);
        }
        bool expected = length >= (withFile ? 4 : 5);
        Check(repo.Rows.Count == before + (expected ? 1 : 0) && !service.GetStatus().IsRemote
            && (!expected || (repo.Rows[^1].StartTime == tBase.AddSeconds(scenarioStart + 3 + phase).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss")
                && (!withFile || repo.Rows[^1].OperatorName == "Alice"))),
            $"UU 4.58: {length}s UDP, file={withFile}, poll offset={phase}s, expected sessions={(expected ? 1 : 0)}");
        scenarioStart += 30;
    }

    int beforeGap = repo.Rows.Count;
    At(WeakUdp(100, 96, 98, 98), scenarioStart);
    At(WeakUdp(103, 100, 102, 102), scenarioStart + 3);
    Check(repo.Rows.Count == beforeGap && !service.GetStatus().IsRemote,
        "UU 4.58: two isolated three-second bursts separated by a quiet second never confirm each other");
    At(IdleUu(), scenarioStart + 6);
    At(IdleUu(), scenarioStart + 9);

    // 1463/1464: measured bytes for the sampled seconds. Packet counts and gaps are synthetic.
    long connection = scenarioStart + 30;
    var stream = new UuUdpWindow();
    var flow = new UuFlow(uuPid, false, 8001, 8002);
    void Second(int offset, int sent, int received, UuFlow channel)
    {
        for (int i = 0; i < 32; i++)
            stream.Add(connection + offset, sent / 32 + (i < sent % 32 ? 1 : 0), false, channel);
        for (int i = 0; i < 8; i++)
            stream.Add(connection + offset, received / 8 + (i < received % 8 ? 1 : 0), true, channel);
    }
    var hud = new MiniOverlayState(false);
    int connects = 0, disconnects = 0;
    void Poll(int offset)
    {
        var snapshot = stream.Snapshot(connection + offset, Field<UuFlow?>(service, "_uuFlow"));
        var detection = snapshot.HasTraffic
            ? WeakUdp(snapshot.CurrentSecond, snapshot.StreakStartSecond, snapshot.StreakEndSecond,
                snapshot.LatestTrafficSecond, snapshot.QualifyingSeconds)
            : IdleUu();
        detection.UuUdpSnapshot = snapshot;
        At(detection, connection + offset);
        var status = service.GetStatus(true);
        var before = hud.Notice;
        hud.ObserveRemote(status.Status, status.ActiveSessionId, status.OperatorName, offset * 1000L);
        hud.Tick(offset * 1000L);
        if (before != hud.Notice && hud.Notice?.StartsWith("远控已连接") == true) connects++;
        if (before != hud.Notice && hud.DisconnectNotice) disconnects++;
    }
    int priorRows = repo.Rows.Count;
    for (int t = -12; t < -6; t++) Second(t, 37767, 1496, flow);
    Poll(-6);
    Check(!service.GetStatus().IsRemote && repo.Rows.Count == priorRows, "UU: low bidirectional traffic alone cannot start a session");
    OpenIni("ae-phone-5u", qBase + (connection - 3) * sec);
    int[] initialKiB = [424, 479, 387, 348];
    for (int i = 0; i < 4; i++) Second(i - 5, initialKiB[i] * 1024, 2048, flow);
    Poll(0);
    var original = repo.Rows[^1];
    Check(original.IsActive && repo.Rows.Count == priorRows + 1, "UU 1463: UDP and file establish a windowless session");
    bool continuous = true;
    for (int t = 0; t < 540; t++)
    {
        var (send, receive) = t switch
        {
            126 => (37767, 1496), 131 => (53594, 1338), 136 => (36010, 1566),
            205 => (278742, 10487), 207 => (372499, 7488), 211 => (349710, 7044),
            225 => (381721, 8682), 228 => (53633, 1722), 229 => (18450, 1612),
            236 => (39262, 1540), 240 => (24949, 1710), 243 => (28156, 1614),
            >= 204 and < 228 => (310000, 7200),
            _ => (36000, 1500)
        };
        Second(t, send, receive, flow);
        if ((t + 1) % 3 != 0) continue;
        Poll(t + 1);
        var live = service.GetStatus(true);
        continuous &= live.IsRemote && live.ActiveSessionId == original.Id && live.OperatorName == "Alice"
            && live.PeerDeviceId == "ae-phone-5u" && repo.Rows.Count == priorRows + 1;
        if (t + 1 is 30 or 210 or 237 or 540)
            Check(continuous, $"UU 1463/1464: one identified row at +{t+1}s, including five minutes of static reading");
    }
    Check(connects == 1 && disconnects == 0 && hud.Notice == null,
        "UU 1463/1464: no repeated HUD connection or disconnect while reading and scrolling");
    Poll(543);
    Check(service.GetStatus(true) is { IsRemote: true, OperatorName: "Alice" }, "UU: first miss retains confirmed identity");
    for (int t = 543; t < 546; t++) Second(t, 22000, 1400, flow);
    Poll(546);
    Check(service.GetActiveSessionId() == original.Id && original.IsActive, "UU: recovery cancels disconnect without splitting");
    OpenIni("pc-office-01", qBase + (connection + 547) * sec);
    for (int t = 546; t < 561; t++)
    {
        Second(t, 28000, 1600, flow);
        if ((t + 1) % 3 == 0) Poll(t + 1);
    }
    Check(original.EndReason == "controller_changed" && original.OperatorName == "Alice"
        && repo.Rows.Count == priorRows + 2 && service.GetStatus().OperatorName == "Bob",
        "UU: low-flow handoff still segments by file and refreshes identity");
    for (int t = 561; t < 573; t++)
    {
        Second(t, 240, 96, flow);
        Second(t, 32000, 1500, flow with { PeerPort = 9999 });
        if ((t + 1) % 3 == 0) Poll(t + 1);
    }
    Check(!service.GetStatus().IsRemote && repo.Rows.Count == priorRows + 2
        && repo.Rows[^1].EndTime == tBase.AddSeconds(connection + 564).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
        "UU: background heartbeat and unrelated traffic cannot extend the session past the first miss");
    Check(disconnects == 1, "UU: one HUD disconnect after confirmed end");

    // 11) Shutdown / monitor disabled while in Pending candidate -> cancelled cleanly, 0 new DB rows
    long s11 = connection + 600;
    int rowsBeforeS11 = repo.Rows.Count;
    At(WeakUdp(s11, s11 - 3, s11 - 1, s11 - 1), s11);
    service.Shutdown("app_exit");
    Check(repo.Rows.Count == rowsBeforeS11 && !service.GetStatus().IsRemote,
        "UU 4.56 [11a]: Shutdown while pending cancels candidate with 0 DB rows");

    At(WeakUdp(s11 + 10, s11 + 7, s11 + 9, s11 + 9), s11 + 10);
    await service.SetEnabledAsync(false);
    Check(repo.Rows.Count == rowsBeforeS11 && service.GetStatus().Status == "disabled",
        "UU 4.56 [11b]: SetEnabledAsync(false) while pending cancels candidate with 0 DB rows");

    // Verify candidate diagnostic logs exist and never leak raw device IDs or file paths
    var candidateLogs = Serilog.Log.Events.Where(e => e.Message.StartsWith("UU remote candidate ")).ToList();
    Check(candidateLogs.Any(e => e.Message.StartsWith("UU remote candidate started:"))
        && candidateLogs.Any(e => e.Message.StartsWith("UU remote candidate confirmed:"))
        && candidateLogs.Any(e => e.Message.StartsWith("UU remote candidate canceled:"))
        && !candidateLogs.SelectMany(e => e.Args.OfType<string>()).Any(s => s.Contains("ae-phone-5u") || s.Contains("pc-office-01") || s.Contains(@"\config\server\")),
        "UU 4.56 [diag]: candidate lifecycle logs are structured and never leak raw device IDs or paths");
}

FieldReplay.Run(Check);
StartupIdentityReplay.Run(Check);

var folder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "config", "server");
Directory.CreateDirectory(folder);
var file = Path.Combine(folder, "readonly-device.ini");
try
{
    File.WriteAllText(file, "test");
    var mtime = File.GetLastWriteTimeUtc(file);
    try
    {
        using var session = new TraceEventSession($"Sentinel-UU-File-Test-{Environment.ProcessId}") { BufferSizeMB = 8 };
        var provider = new Guid("edd08927-9cc4-4e65-b970-c2560fb5c289");
        var observed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong openRequest = 0;
        session.EnableProvider(provider, TraceEventLevel.Informational, 0xC0UL);
        session.Source.AllEvents += data =>
        {
            if (data.ProviderGuid != provider) return;
            if ((int)data.ID == 24 && openRequest != 0
                && UuFileOpenTracker.ReadRequest(data.DataStart, data.EventDataLength, data.PointerSize) == openRequest
                && UuFileOpenTracker.ReadCompletionStatus(data.DataStart, data.EventDataLength, data.Version, data.PointerSize) is int status)
                observed.TrySetResult(status);
            if (data.ProcessID != Environment.ProcessId || (int)data.ID != 12) return;
            var path = UuFileOpenTracker.ReadOpenPath(data.DataStart, data.EventDataLength, data.Version, data.PointerSize);
            if (path != null && UuFileOpenTracker.TryExtractDeviceId(path) == "readonly-device")
                openRequest = UuFileOpenTracker.ReadRequest(data.DataStart, data.EventDataLength, data.PointerSize);
        };
        var reader = Task.Run(() => session.Source.Process());
        using (File.OpenRead(file)) { }
        bool captured = observed.Task.Wait(TimeSpan.FromSeconds(8));
        Check(captured && observed.Task.Result == 0, "UU: live ETW Create and OperationEnd match a successful read-only open");
        session.Stop(noThrow: true);
        await reader.WaitAsync(TimeSpan.FromSeconds(5));
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException
        || ex is Win32Exception { NativeErrorCode: 5 or 1314 }
        || ex.HResult == unchecked((int)0x80070005))
    {
        using (File.OpenRead(file)) { }
        skipped++;
        Console.WriteLine($"SKIP UU: live ETW subscription denied ({ex.GetType().Name}, 0x{ex.HResult:X8}): {ex.Message}");
    }
    Check(File.GetLastWriteTimeUtc(file) == mtime, "UU: a read-only open does not change mtime");
}
finally
{
    File.Delete(file);
    Directory.Delete(folder);
    Directory.Delete(Path.GetDirectoryName(folder)!);
    Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(folder))!);
}

AppPaths.Cleanup();
Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped={skipped}");
return failed == 0 ? 0 : 1;
