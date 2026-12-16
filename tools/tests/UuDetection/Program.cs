using System.Diagnostics;
using Monitor.App.Infrastructure.System;

if (args.Contains("--fixture"))
{
    Thread.Sleep(TimeSpan.FromSeconds(30));
    return;
}

var passed = 0;
var failed = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (ok) passed++; else failed++;
}

var executable = Environment.ProcessPath!;
var fixturePath = Path.Combine(Path.GetDirectoryName(executable)!, "GameViewerServer.exe");
File.Copy(executable, fixturePath, overwrite: true);
using var fixture = Process.Start(new ProcessStartInfo(fixturePath, "--fixture")
{
    UseShellExecute = false,
    CreateNoWindow = true
})!;
try
{
    Process[] UuProcesses() => [Process.GetProcessById(fixture.Id)];
    var detector = new ProcessDetector();
    foreach (var count in new[] { 1, 2 })
    {
        UuControllerUi.Current = new("", count, null);
        var result = detector.Detect(UuProcesses, () => false);
        Check($"{count} explicit controllers mark UU active and identify the UI signal",
            result.IsDetected && result.ActiveToolIds.Contains("uuremote")
            && result.MatchedSignals.Contains("uuremote:ui") && result.Source.Contains("ui"));
    }

    foreach (var count in new int?[] { 0, -1, null })
    {
        UuControllerUi.Current = count.HasValue ? new("", count.Value, null) : null;
        var result = detector.Detect(UuProcesses, () => false);
        Check($"{count?.ToString() ?? "unavailable"} does not generate a UU UI signal",
            !result.MatchedSignals.Contains("uuremote:ui"));
    }
    var udpDetector = new ProcessDetector(pids => pids.Contains(fixture.Id), _ => false);
    var udpResult = udpDetector.Detect(UuProcesses, () => false);
    Check("UDP activates GameViewerServer without UU UI", udpResult.ActiveToolIds.Contains("uuremote")
        && udpResult.MatchedSignals.Contains("uuremote:udp")
        && udpResult.Confidence == (udpResult.MatchedSignals.Count == 1 ? "medium" : "high"));

    UuControllerUi.Current = null;
    var reading = new UuUdpSnapshot(false, 10, -1, -1, -1, 0, "") { Sustained = true };
    var readingDetector = new ProcessDetector(_ => new UuUdpProbeResult(false, reading), _ => false);
    var readingResult = readingDetector.Detect(UuProcesses, () => false);
    Check("background UU retains sustain evidence without starting a session",
        !readingResult.IsDetected && readingResult.UuUdpSnapshot == reading);
    var unavailableDetector = new ProcessDetector((int[] _) => (bool?)null, (IReadOnlySet<int> _) => (bool?)null);
    var unavailableResult = unavailableDetector.Detect(UuProcesses, () => false);
    Check("unavailable UU media probe prevents asserting idle when UI cannot report 0 controllers",
        !unavailableResult.IsDetected && unavailableResult.ProbeUnavailable);
    UuControllerUi.Current = new("", 0, null);
    var explicitZeroResult = unavailableDetector.Detect(UuProcesses, () => false);
    Check("explicit zero UI controllers allows idle even when UDP probe is unavailable",
        !explicitZeroResult.IsDetected && !explicitZeroResult.ProbeUnavailable);
    UuControllerUi.Current = null;
}
finally
{
    fixture.Kill();
    fixture.WaitForExit();
    File.Delete(fixturePath);
}
var todeskPath = Path.Combine(Path.GetDirectoryName(executable)!, "ToDesk.exe");
File.Copy(executable, todeskPath);
var todeskFixtures = new List<Process>();
try
{
    for (int i = 0; i < 3; i++)
        todeskFixtures.Add(Process.Start(new ProcessStartInfo(todeskPath, "--fixture")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!);
    var result = new ProcessDetector().Detect(() =>
        todeskFixtures.Select(process => Process.GetProcessById(process.Id)).ToArray(), () => false);
    Check("three idle ToDesk processes do not produce any ToDesk session signal",
        result.ErrorMessage == null && !result.ActiveToolIds.Contains("todesk")
        && result.RunningToolNames.Contains("ToDesk"));
}
finally
{
    foreach (var process in todeskFixtures)
    {
        if (!process.HasExited) process.Kill();
        process.WaitForExit();
        process.Dispose();
    }
    File.Delete(todeskPath);
}

Check("only visible UU frontend and server windows can signal a session",
    ProcessDetector.IsUuSessionWindowOwner(true, "gameviewer")
    && ProcessDetector.IsUuSessionWindowOwner(true, "GameViewerServer")
    && !ProcessDetector.IsUuSessionWindowOwner(false, "GameViewerServer")
    && !ProcessDetector.IsUuSessionWindowOwner(true, "NotGameViewer"));

const long start = 1_800_000_000;
foreach (var capture in new[]
{
    (Name: "server idle", Expected: false, Bytes: new int[15]),
    (Name: "server inbound static", Expected: true,
        Bytes: new[] { 209255, 190233, 194566, 190079, 177380, 238061, 175925, 176708, 181830, 181706, 177586, 175961, 184577, 176370, 176663 }),
    (Name: "server inbound motion", Expected: true,
        Bytes: new[] { 261279, 651933, 1373873, 382431, 1028051, 1014041, 1543990, 873034, 1089307, 903409, 1113332, 603004, 519656, 686698, 512121 }),
    (Name: "server disconnected", Expected: false, Bytes: new int[15]),
    (Name: "isolated burst", Expected: false, Bytes: new[] { 0, 1200000, 0, 0, 0 })
})
{
    var window = new UuUdpWindow();
    for (int second = 0; second < capture.Bytes.Length; second++)
        window.Add(start + second, capture.Bytes[second]);
    long cutoff = start + capture.Bytes.Length;
    Check(capture.Name, window.HasTraffic(cutoff) == capture.Expected);
    if (capture.Expected)
        Check($"{capture.Name} ages out after silence", !window.HasTraffic(cutoff + 3));
}

var collecting = new UuUdpWindow();
for (int second = 0; second < 3; second++)
{
    collecting.Add(start + second, 32 * 1024);
    collecting.Add(start + second, 32 * 1024);
}
Check("only completed seconds are used and packets are accumulated",
    !collecting.HasTraffic(start + 2) && collecting.HasTraffic(start + 3));

var early = new UuUdpWindow();
for (int second = 0; second < 3; second++) early.Add(second, 64 * 1024);
Check("startup seconds preserve a complete streak without negative indexing",
    !early.HasTraffic(long.MinValue) && !early.HasTraffic(2) && early.HasTraffic(3));
var ordered = new UuUdpWindow();
for (int second = 10; second < 13; second++) ordered.Add(second, 64 * 1024);
ordered.Add(4, 1);
Check("a delayed packet cannot overwrite a newer sample in the ring", ordered.HasTraffic(13));

// Snapshot streak tracking prevents sliding-window sample reuse for a single 3s burst.
var burst = new UuUdpWindow();
for (int second = 10; second < 13; second++) burst.Add(second, 80 * 1024);
var s13 = burst.Snapshot(13);
var s14 = burst.Snapshot(14);
var s15 = burst.Snapshot(15);
var s16 = burst.Snapshot(16);
Check("single 3s burst keeps identical streak bounds across sliding-window polls",
    s13.HasTraffic && s13.StreakStartSecond == 10 && s13.StreakEndSecond == 12 && s13.LatestTrafficSecond == 12 && s13.QualifyingSeconds == 3
    && s14.HasTraffic && s14.StreakEndSecond == 12 && s14.LatestTrafficSecond == 12
    && s15.HasTraffic && s15.StreakEndSecond == 12 && s15.LatestTrafficSecond == 12
    && !s16.HasTraffic && s16.LatestTrafficSecond == 12 && s16.QualifyingSeconds == 2);

var sustained = new UuUdpWindow();
for (int second = 10; second < 15; second++) sustained.Add(second, 80 * 1024);
var sus13 = sustained.Snapshot(13);
var sus16 = sustained.Snapshot(16);
Check("sustained 5s stream advances StreakEndSecond by at least 2 seconds",
    sus13.HasTraffic && sus13.StreakEndSecond == 12
    && sus16.HasTraffic && sus16.StreakEndSecond == 14 && sus16.StreakEndSecond >= sus13.StreakEndSecond + 2
    && !string.IsNullOrWhiteSpace(sus16.SampleSummary));

var snapDetector = new ProcessDetector(
    pids => new UuUdpProbeResult(true, s13),
    _ => false);
var snapResult = snapDetector.Detect(() => Array.Empty<Process>(), () => false);
Check("ProcessDetector exposes UuUdpSnapshot when probe overload is used",
    !snapResult.IsDetected || snapResult.UuUdpSnapshot == s13);

var mixed = new UuUdpWindow();
var splitHigh = new UuUdpWindow();
for (int t = 40; t < 45; t++)
{
    splitHigh.Add(t, 40000, false, new UuFlow(12, false, 100, 200));
    splitHigh.Add(t, 40000, false, new UuFlow(12, false, 100, 201));
}
Check("two sub-threshold channels cannot combine into a new connection", !splitHigh.HasTraffic(45));
var activeFlow = new UuFlow(12, false, 100, 200);
for (int t = 50; t < 52; t++)
{
    for (int packet = 0; packet < 8; packet++)
    {
        mixed.Add(t, 1200, false, activeFlow);
        mixed.Add(t, 100, true, activeFlow);
    }
    mixed.Add(t, 50000, false, activeFlow with { PeerPort = 201 });
}
Check("an unrelated larger burst cannot hide a continuing confirmed port pair",
    mixed.Snapshot(52, activeFlow) is { Sustained: true, HasTraffic: false } selected && selected.Flow == activeFlow);
Check("continuity expires on a silent latest second", !mixed.Snapshot(53, activeFlow).Sustained);

foreach (var (sendCount, receiveCount, samePair) in new[] { (4, 0, true), (0, 2, true), (3, 2, true), (4, 1, true), (4, 2, false), (4, 2, true) })
{
    var boundary = new UuUdpWindow();
    long hz = Stopwatch.Frequency;
    // Reverse delivery on either side of a QPC second boundary, including the last tick.
    foreach (int second in new[] { 31, 30 })
    {
        for (int p = 0; p < sendCount; p++)
            boundary.AddEvent(second * hz, 34 * hz, 3000, false, activeFlow);
        for (int p = 0; p < receiveCount; p++)
            boundary.AddEvent((second + 1) * hz - 1, 34 * hz, 256, true,
                samePair ? activeFlow : activeFlow with { LocalPort = 333 });
    }
    var pair = boundary.Snapshot(34, activeFlow);
    bool valid = sendCount == 4 && receiveCount == 2 && samePair;
    Check($"event-time pairing: {sendCount} sends, {receiveCount} receives, same flow={samePair}",
        pair.Paired == valid && (!valid || (pair.First.Second == 30 && pair.Last.Second == 31
            && pair.First.Sent == 12000 && pair.Last.Received == 512 && !pair.Sustained
            && pair.Channel != null && pair.EventTicks == 31 * hz - 1 && pair.ReceiptTicks == 34 * hz)));
}

var started = DateTime.Now;
var todesk = new Dictionary<int, TodeskInboundProbe.ProcessInfo>
{
    [10] = new(10, 1, 0, started, "ToDesk.exe", "\"C:\\Program Files\\ToDesk\\ToDesk.exe\" --runservice"),
    [20] = new(20, 10, 1, started.AddMinutes(1), "ToDesk.exe", "ToDesk.exe --show --localPort"),
    [30] = new(30, 10, 1, started.AddMinutes(2), "ToDesk.exe", "ToDesk.exe --localPort \"--isVideoSession\"")
};
Check("ToDesk worker with its own hidden client window", TodeskInboundProbe.Matches(todesk, new HashSet<int> { 30 }, 1));
Check("ToDesk tray and service are not the session worker", !TodeskInboundProbe.Matches(todesk, new HashSet<int> { 10, 20 }, 1));
Check("ToDesk worker from another session does not match", !TodeskInboundProbe.Matches(todesk, new HashSet<int> { 30 }, 2));
todesk[30] = todesk[30] with { CommandLine = "ToDesk.exe --localPort --isVideoSessionOther" };
Check("ToDesk argument prefix does not identify a worker", !TodeskInboundProbe.Matches(todesk, new HashSet<int> { 30 }, 1));

Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
if (failed > 0) Environment.ExitCode = 1;
