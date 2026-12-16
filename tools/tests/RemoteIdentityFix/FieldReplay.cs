using System.Diagnostics;
using System.Reflection;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.System;
using Monitor.App.Services;

internal static class FieldReplay
{
    public static void Run(Action<bool, string> check)
    {
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Field459.txt"))
            .Where(line => !line.StartsWith('#'))
            .Select(line => line.Split(' ').Select(int.Parse).ToArray())
            .ToLookup(fields => fields[0]);
        foreach (var (row, phaseMs) in new[] { (1469, 58), (1470, 328), (1471, 30), (1472, 542) })
        foreach (int delayMs in new[] { 0, 1000, 2000, 2650 })
        {
            var samples = rows[row].ToDictionary(fields => fields[1]);
            var repo = new MemoryRemoteRepo();
            using var service = new RemoteMonitorService(new AppSettings(), repo);
            var window = new UuUdpWindow();
            var flow = new UuFlow(71, false, 101, 202);
            long sec = Stopwatch.Frequency;
            const int origin = 9000;
            var utc = new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var tracker = typeof(RemoteMonitorService).GetField("_uuFileTracker", flags)!.GetValue(service);
            var files = (UuFileOpenCorrelator)typeof(UuFileOpenTracker).GetField("_correlator", flags)!.GetValue(tracker)!;
            files.RecordOpen("external-fixture", (origin - 34) * sec);
            int delivered = -40;
            bool continuous = true;
            for (int t = -33; t <= 33; t += 3)
            {
                // Only aggregate event-time totals were captured. Simulate delayed, reversed batches.
                int through = t - 1 - (int)Math.Ceiling((delayMs - phaseMs) / 1000d);
                for (int i = Math.Min(through, 30); i > delivered; i--)
                {
                    // Synthetic pre-roll, trailing second and missing 1469 [-30,-14] interval.
                    int[] values = samples.TryGetValue(i, out var observed) ? observed
                        : [row, i, i < -30 ? 160000 : 32000, 1500, 64, 30];
                    for (int dir = 0; dir < 2; dir++)
                    {
                        int bytes = values[2 + dir], count = values[4 + dir];
                        for (int p = 0; p < count; p++)
                        {
                            long occurred = (origin + i) * sec + p * sec / count;
                            long arrived = (origin + t) * sec + phaseMs * sec / 1000;
                            window.AddEvent(occurred, arrived, bytes / count + (p < bytes % count ? 1 : 0), dir == 1, flow);
                        }
                    }
                }
                delivered = through;
                var snapshot = window.Snapshot(origin + t, flow);
                bool positive = t == -33 || snapshot.HasTraffic;
                var result = new DetectionResult
                {
                    IsDetected = positive, RemoteType = positive ? "UU远程" : null,
                    ActiveToolIds = positive ? ["uuremote"] : [],
                    ActiveToolNames = positive ? ["UU远程"] : [],
                    RunningToolNames = positive ? [] : ["UU远程"],
                    MatchedSignals = t == -33 ? ["uuremote:window"] : positive ? ["uuremote:udp"] : ["background_process"],
                    UuUdpSnapshot = snapshot
                };
                service.ApplyDetection(result, (origin + t) * sec + phaseMs * sec / 1000,
                    utc.AddSeconds(t).AddMilliseconds(phaseMs));
                var status = service.GetStatus(true);
                continuous &= status.IsRemote && status.ActiveSessionId == 1 && repo.Rows.Count == 1
                    && (t < -21 || status.PeerDeviceId == "external-fixture");
            }
            check(continuous, $"4.59 field {row}, synthetic delay {delayMs}ms: continuous single unbound session, no popup");
        }
        CheckReassessment(check);
    }

    private static void CheckReassessment(Action<bool, string> check)
    {
        var repo = new MemoryRemoteRepo();
        using var service = new RemoteMonitorService(new AppSettings(), repo);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var tracker = typeof(RemoteMonitorService).GetField("_uuFileTracker", flags)!.GetValue(service);
        var files = (UuFileOpenCorrelator)typeof(UuFileOpenTracker).GetField("_correlator", flags)!.GetValue(tracker)!;
        var popup = (UuControlPopup)typeof(RemoteMonitorService).GetField("_uuPopup", flags)!.GetValue(service)!;
        var window = new UuUdpWindow();
        var flow = new UuFlow(71, false, 101, 202);
        long sec = Stopwatch.Frequency;
        var start = DateTimeOffset.UtcNow;
        void Pair(int end)
        {
            for (int i = end; i >= end - 1; i--)
            {
                for (int p = 0; p < 8; p++)
                    window.AddEvent(i * sec + p * sec / 8, (end + 3) * sec, 1024, false, flow);
                window.AddEvent((i + 1) * sec - 1, (end + 3) * sec, 128, true, flow);
                window.AddEvent(i * sec, (end + 3) * sec, 128, true, flow);
            }
        }
        void Poll(int t, bool strong = false, bool exited = false, bool unavailable = false)
        {
            service.ApplyDetection(new DetectionResult
            {
                IsDetected = strong, RemoteType = strong ? "UU远程" : null,
                ActiveToolIds = strong ? ["uuremote"] : [], ActiveToolNames = strong ? ["UU远程"] : [],
                RunningToolNames = exited || strong ? [] : ["UU远程"],
                MatchedSignals = strong ? ["uuremote:window"] : [],
                UuUdpSnapshot = exited ? null : window.Snapshot(t, flow),
                ProbeUnavailable = unavailable
            }, t * sec, start.AddSeconds(t));
        }
        string At(int t) => start.AddSeconds(t).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");

        for (int t = 80; t <= 83; t += 3)
        {
            var other = flow with { LocalPort = (ushort)t };
            var burst = new UuUdpWindow();
            for (int i = t - 3; i < t; i++) burst.Add(i, 70000, false, other);
            service.ApplyDetection(new DetectionResult
            {
                IsDetected = true, RemoteType = "UU远程", ActiveToolIds = ["uuremote"],
                ActiveToolNames = ["UU远程"], MatchedSignals = ["uuremote:udp"],
                UuUdpSnapshot = burst.Snapshot(t)
            }, t * sec, start.AddSeconds(t));
        }
        check(repo.Rows.Count == 0 && !service.GetStatus().IsRemote,
            "adjacent three-second candidates on different channels cannot confirm one another");
        Poll(86);
        files.RecordOpen("unbound-fixture", 99 * sec);
        Poll(100, strong: true);
        Pair(109);
        Poll(112);
        check(service.GetStatus(true).HasConfirmedDevice, "window-only start can acquire a unique active pair when packets arrive");
        Poll(115);
        Poll(115);
        check(service.GetStatus().IsRemote, "the same empty snapshot cannot count as two misses");
        Pair(114);
        Poll(118);
        check(service.GetStatus().IsRemote && repo.Rows.Count == 1, "late pair cancels the previous miss before close");
        Poll(121);
        check(!service.GetStatus().IsRemote && repo.Rows.Single().EndTime == At(118),
            "late evidence covering only the previous miss moves the cutoff once, silence still ends the session");

        popup.Current = new(UuPopupState.Active, "00", 125 * sec);
        Poll(125);
        check(repo.Rows.Count == 1, "a popup alone cannot start a session");
        files.RecordOpen("new-fixture", 129 * sec);
        Poll(130, strong: true);
        popup.Current = new(UuPopupState.Active, "00", 142 * sec);
        Poll(142, strong: true);
        check(service.GetStatus(true).UuAccountSuffix == "00" && service.GetStatus().UuAccountSuffix == null
            && repo.Rows[^1].OperatorName == null && repo.Rows[^1].PeerDeviceName == null,
            "masked hint is temporary and excluded from attribution and session storage");
        Poll(150, strong: true);
        check(service.GetStatus(true).UuAccountSuffix == null, "expired hint clears even with a continuing connection");
        popup.Current = new(UuPopupState.Active, "00", 151 * sec);
        Poll(151);
        Poll(154);
        check(service.GetStatus().IsRemote, "fresh active popup allows a single extra network recheck");
        popup.Current = new(UuPopupState.Active, "00", 157 * sec);
        Poll(157);
        check(!service.GetStatus().IsRemote && repo.Rows[^1].EndTime == At(151),
            "a continually refreshed residual popup cannot extend the cutoff");

        Poll(170, strong: true);
        popup.Current = new(UuPopupState.Active, "00", 173 * sec);
        Poll(173, unavailable: true);
        Poll(176, unavailable: true);
        check(service.GetStatus().IsRemote, "probe failure is not a disconnect");
        popup.Current = new(UuPopupState.Active, "00", 179 * sec);
        Poll(179, exited: true);
        Poll(182, exited: true);
        check(!service.GetStatus().IsRemote && repo.Rows[^1].EndTime == At(179),
            "server process exit overrides a residual popup");

        Poll(200, strong: true);
        popup.Current = new(UuPopupState.Active, "44", 203 * sec);
        Poll(203);
        Poll(206);
        Pair(208);
        Poll(209);
        check(service.GetStatus().IsRemote && repo.Rows.Count == 4, "network recovery during popup recheck keeps the original session");
        popup.Current = default;
        Pair(211);
        Poll(212);
        check(service.GetStatus().IsRemote && service.GetStatus(true).UuAccountSuffix == null, "closing popup cannot end sustained network activity");
        Poll(215);
        popup.Current = new(UuPopupState.Ended, null, 218 * sec);
        Poll(218);
        check(!service.GetStatus().IsRemote && repo.Rows[^1].EndTime == At(215), "terminal popup does not defer a real disconnect");
        files.RecordOpen("lagged-fixture", 229 * sec);
        Poll(230, strong: true);
        Pair(232);
        Poll(233);
        Poll(236);
        for (int t = 239; t <= 257; t += 3)
        {
            Pair(t - 4);
            Poll(t);
        }
        check(service.GetStatus(true) is { IsRemote: true, PeerDeviceId: "lagged-fixture" } && repo.Rows.Count == 5,
            "a delay increase spanning several polls still advances device confirmation");
        Poll(260);
        check(!service.GetStatus().IsRemote && repo.Rows[^1].EndTime == At(257),
            "silence after repeated late corrections keeps the first uncorrected cutoff");

        // 4.61: Active -> Ended while network is still active revokes Active hint & suffix without falsely ending session.
        files.RecordOpen("device-tail-a", 279 * sec);
        Poll(280, strong: true);
        Pair(292);
        Poll(293);
        popup.Current = new(UuPopupState.Active, "44", 293 * sec);
        Poll(293);
        check(service.GetStatus(true) is { IsRemote: true, UuAccountSuffix: "44" },
            "4.61: active popup exposes masked suffix for confirmed unbound device");
        popup.Current = new(UuPopupState.Ended, null, 296 * sec);
        Pair(295);
        Poll(296);
        check(service.GetStatus(true) is { IsRemote: true, UuAccountSuffix: null } && repo.Rows.Count == 6,
            "4.61: Ended popup conflicting with live network revokes suffix without killing active session");

        // 4.61: Lingering Ended popup does not prevent a brand-new session or trigger spurious disconnect.
        Poll(299);
        Poll(302);
        check(!service.GetStatus().IsRemote && repo.Rows[^1].EndTime == At(299),
            "4.61: real disconnect with Ended popup closes cleanly without popup deferral");
        files.RecordOpen("device-tail-b", 309 * sec);
        popup.Current = new(UuPopupState.Ended, null, 310 * sec);
        Poll(310, strong: true);
        Pair(312);
        Poll(313);
        check(service.GetStatus(true) is { IsRemote: true, UuAccountSuffix: null } && repo.Rows.Count == 7,
            "4.61: residual Ended popup does not block new connection");
        // Same phone tail (**44) on a distinct device cannot reuse or merge previous device identity.
        popup.Current = new(UuPopupState.Active, "44", 322 * sec);
        Pair(321);
        Poll(322);
        check(service.GetStatus(true) is { IsRemote: true, PeerDeviceId: "device-tail-b", UuAccountSuffix: "44" }
            && repo.Rows[^2].PeerDeviceId == "device-tail-a" && repo.Rows[^1].PeerDeviceId == "device-tail-b",
            "4.61: identical masked suffix across two devices stays isolated per device ID");
        Poll(325);
        Poll(328);

        // 4.61: identityWake 150ms before regular 3s poll does NOT prematurely consume _lastPairEnd (fixes 1484 5x already-consumed wobbles).
        var applySample = typeof(RemoteMonitorService).GetMethod("ApplySample", flags)!;
        files.RecordOpen("wake-fixture", 349 * sec);
        Poll(350, strong: true);
        Pair(352);
        // Simulate identityWake at t=354.85s (just 150ms before regular poll at t=355.00s) with genuinely empty ActiveToolIds.
        var wakeSnap = window.Snapshot(354, flow);
        applySample.Invoke(service, [new DetectionResult
        {
            IsDetected = false, RemoteType = null, ActiveToolIds = [], ActiveToolNames = [],
            RunningToolNames = ["UU远程"], MatchedSignals = ["background_process"], UuUdpSnapshot = wakeSnap
        }, 354 * sec + 850 * sec / 1000, start.AddSeconds(354.85), true]);
        // Now regular poll runs 150ms later at t=355.00s with the exact same pair (351..352 still within delivery grace)
        Poll(355);
        var firstMissField = typeof(RemoteMonitorService).GetField("_firstMiss", flags)!;
        check(service.GetStatus().IsRemote && firstMissField.GetValue(service) == null,
            "4.61: identityWake 150ms before regular poll does not trigger spurious already-consumed first-miss");
        // Silence after regular poll still detects real disconnect immediately on the next regular polls.
        Poll(358);
        check(firstMissField.GetValue(service) != null, "4.61: real silence after regular poll still enters first-miss immediately");
        Poll(361);
        check(!service.GetStatus().IsRemote && repo.Rows[^1].EndTime == At(358),
            "4.61: real disconnect still confirms in one cycle and backfills firstMiss accurately");

        // 4.61 Codex #1 regression: identityWake rescuing a prior first-miss MUST consume that late pair immediately
        // so the subsequent regular poll cannot reuse it and shift disconnect EndTime by +3s.
        files.RecordOpen("wake-rescue-fixture", 369 * sec);
        Poll(370, strong: true);
        Poll(373);
        check(service.GetStatus().IsRemote && firstMissField.GetValue(service) != null,
            "4.61: silence after start enters first-miss at t=373");
        Pair(372);
        var rescueSnap = window.Snapshot(375, flow);
        applySample.Invoke(service, [new DetectionResult
        {
            IsDetected = false, RemoteType = null, ActiveToolIds = [], ActiveToolNames = [],
            RunningToolNames = ["UU远程"], MatchedSignals = ["background_process"], UuUdpSnapshot = rescueSnap
        }, 375 * sec + 850 * sec / 1000, start.AddSeconds(375.85), true]);
        check(service.GetStatus().IsRemote && firstMissField.GetValue(service) == null,
            "4.61: identityWake with late pair rescues prior first-miss");
        Poll(376);
        check(service.GetStatus().IsRemote && firstMissField.GetValue(service) != null,
            "4.61: regular poll right after identityWake rescue cannot reuse consumed pair and enters first-miss at t=376");
        Poll(379);
        check(!service.GetStatus().IsRemote && repo.Rows[^1].EndTime == At(376),
            "4.61: disconnect after identityWake rescue closes at t=376 without +3s cutoff shift");

        // 4.61: Real 4.60 server channel-20 low-traffic ETW samples (11:30:56-11:31:20, 25s) with NO popup and 1.5s/2.5s delay
        (int SendB, int RecvB, int SendP, int RecvP)[] field460 =
        [
            (33479, 1338, 59, 30), (23866, 1384, 46, 33), (23499, 1244, 52, 27), (21628, 1350, 48, 31), (33454, 1378, 73, 32),
            (21027, 1312, 47, 29), (22396, 1290, 50, 30), (21650, 1436, 49, 31), (22114, 1056, 49, 26), (22550, 1294, 49, 30),
            (21687, 1262, 49, 28), (22173, 1290, 49, 30), (22761, 1408, 51, 31), (20958, 1198, 45, 29), (32834, 1224, 70, 29),
            (21876, 1424, 51, 31), (22179, 1252, 49, 30), (23089, 9269, 55, 38), (21468, 1316, 46, 30), (22181, 1272, 50, 31),
            (22523, 1338, 49, 30), (21356, 1350, 47, 33), (22067, 1322, 50, 29), (21608, 1096, 47, 26), (32758, 1300, 71, 31)
        ];
        foreach (int delayMs in new[] { 0, 1500, 2500 })
        {
            var r460 = new MemoryRemoteRepo();
            using var s460 = new RemoteMonitorService(new AppSettings(), r460);
            var w460 = new UuUdpWindow();
            var f460 = new UuFlow(91, false, 2001, 3001);
            var t460 = typeof(RemoteMonitorService).GetField("_uuFileTracker", flags)!.GetValue(s460);
            var c460 = (UuFileOpenCorrelator)typeof(UuFileOpenTracker).GetField("_correlator", flags)!.GetValue(t460)!;
            const int baseSec = 5000;
            c460.RecordOpen("field460-sn", (baseSec - 2) * sec);
            int pushed = -5;
            bool stayedOnline = true;
            for (int t = 0; t <= 24; t += 3)
            {
                int through = t - 1 - (int)Math.Ceiling(delayMs / 1000d);
                for (int i = Math.Min(through, field460.Length - 1); i > pushed; i--)
                {
                    var sample = i < 0 ? (SendB: 200000, RecvB: 4000, SendP: 200, RecvP: 40) : field460[i];
                    for (int p = 0; p < sample.SendP; p++)
                        w460.AddEvent((baseSec + i) * sec + p * sec / sample.SendP, (baseSec + t) * sec,
                            sample.SendB / sample.SendP + (p < sample.SendB % sample.SendP ? 1 : 0), false, f460);
                    for (int p = 0; p < sample.RecvP; p++)
                        w460.AddEvent((baseSec + i) * sec + p * sec / sample.RecvP, (baseSec + t) * sec,
                            sample.RecvB / sample.RecvP + (p < sample.RecvB % sample.RecvP ? 1 : 0), true, f460);
                }
                pushed = through;
                var snap = w460.Snapshot(baseSec + t, f460);
                bool high = t == 0 || snap.HasTraffic;
                s460.ApplyDetection(new DetectionResult
                {
                    IsDetected = high, RemoteType = high ? "UU远程" : null,
                    ActiveToolIds = high ? ["uuremote"] : [], ActiveToolNames = high ? ["UU远程"] : [],
                    RunningToolNames = high ? [] : ["UU远程"],
                    MatchedSignals = t == 0 ? ["uuremote:window"] : high ? ["uuremote:udp"] : ["background_process"],
                    UuUdpSnapshot = snap
                }, (baseSec + t) * sec, start.AddSeconds(t));
                var st = s460.GetStatus(true);
                stayedOnline &= st.IsRemote && st.ActiveSessionId == 1 && r460.Rows.Count == 1;
            }
            check(stayedOnline, $"4.61: real 4.60 channel-20 low-traffic replay (no popup, delay {delayMs}ms) stays continuous single session");
        }
    }
}
