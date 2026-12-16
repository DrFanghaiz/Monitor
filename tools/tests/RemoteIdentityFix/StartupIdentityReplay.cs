using System.Diagnostics;
using System.Reflection;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.System;
using Monitor.App.Services;

internal static class StartupIdentityReplay
{
    internal static void Run(Action<bool, string> check)
    {
        const string a = "fixture-restart-a", b = "fixture-restart-b";
        const string label = "Shared desktop label";
        long hz = Stopwatch.Frequency;
        long exitAt = Stopwatch.GetTimestamp() - hz;
        long originalStart = exitAt - 40 * hz;
        long startupAt = exitAt + 27 * hz;
        const long processStarted = 638000000000000000;
        const int pid = 8001;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var settings = new AppSettings
        {
            MemberRoster = ["Alice", "Bob", "Carol"],
            MemberDevices =
            [
                new() { Tool = "uuremote", DeviceId = a, MemberName = "Alice" },
                new() { Tool = "uuremote", DeviceId = b, MemberName = "Bob" }
            ]
        };

        UuConnectionObservation Stamp(long now, long start, long process = processStarted)
        {
            string duration = $"连接时间 {TimeSpan.FromSeconds((now - start) / hz):hh\\:mm\\:ss}";
            return UuConnectionObservation.FromUi(pid, process, now, label, duration)!.Value;
        }
        void SetUi(long now, long start, long process = processStarted) =>
            UuControllerUi.Current = new(label, 1, null) { Connection = Stamp(now, start, process) };
        void Sample(RemoteMonitorService service, long ticks) =>
            service.ApplyDetection(new() { Source = "process,window", MatchedSignals = ["uuremote:window"] }, ticks);
        void Idle(RemoteMonitorService service, long ticks) =>
            service.ApplyDetection(new() { IsDetected = false, ActiveToolIds = [], ActiveToolNames = [] }, ticks);
        void DeviceOpen(RemoteMonitorService service, string device, long timestamp)
        {
            var tracker = (UuFileOpenTracker)typeof(RemoteMonitorService).GetField("_uuFileTracker", fields)!.GetValue(service)!;
            ((UuFileOpenCorrelator)typeof(UuFileOpenTracker).GetField("_correlator", fields)!.GetValue(tracker)!)
                .RecordOpen(device, timestamp);
        }

        MemoryRemoteRepo EndPrevious(bool conflict = false)
        {
            settings.MemberDevices[0].MemberName = "Alice";
            var repo = new MemoryRemoteRepo();
            using var old = new RemoteMonitorService(settings, repo);
            DeviceOpen(old, a, originalStart - hz);
            SetUi(originalStart, originalStart);
            Sample(old, originalStart);
            SetUi(originalStart + 13 * hz, originalStart);
            Sample(old, originalStart + 13 * hz);
            if (conflict)
                UuControllerUi.Current = new(label, 2, null);
            else
                SetUi(exitAt, originalStart);
            Sample(old, exitAt);
            old.Shutdown();
            return repo;
        }

        var previous = EndPrevious();
        var file = Path.Combine(AppPaths.DataDirectory, "uu_restart_identity.json");
        string? checkpoint = File.Exists(file) ? File.ReadAllText(file) : null;
        check(checkpoint != null && !checkpoint.Contains(a) && !checkpoint.Contains(label) && !checkpoint.Contains("Alice"),
            "UU startup: a clean exit keeps a checkpoint without a raw device ID, label or member name");
        settings.MemberDevices[0].MemberName = "Carol";
        using (var current = new RemoteMonitorService(settings, previous))
        {
            SetUi(startupAt, originalStart);
            Sample(current, startupAt);
            check(current.GetStatus(true) is { IsRemote: true, OperatorName: null } && !File.Exists(file),
                "UU startup: checkpoint is used once and waits for the new evidence window");
            SetUi(startupAt + 13 * hz, originalStart);
            Sample(current, startupAt + 13 * hz);
            check(current.GetStatus(true) is { IsRemote: true, HasConfirmedDevice: true, OperatorName: "Carol", PeerSource: "startup-continuity" }
                && previous.Rows.Count == 2 && previous.Rows[0] is { EndReason: "app_exit", OperatorName: "Alice" }
                && previous.Rows[1] is { OperatorName: "Carol", ConfirmedDeviceId: a, OperatorSource: "auto" },
                "UU startup: same live controller is recognized in the new row using the current binding");
            // Keep reading the continuing connection while the restart window elapses.
            for (int t = 16; t <= 106; t += 3)
            {
                SetUi(startupAt + t * hz, originalStart);
                Sample(current, startupAt + t * hz);
            }
            check(current.GetStatus().OperatorName == "Carol", "UU startup: fresh matching readings sustain recovered identity");
            SetUi(startupAt + 110 * hz, startupAt + 108 * hz);
            Sample(current, startupAt + 110 * hz);
            check(current.GetStatus().OperatorName == null && previous.Rows.Count == 3
                && previous.Rows[1] is { OperatorName: "Carol", EndReason: "controller_changed" }
                && previous.Rows[2] is { OperatorName: null, ConfirmedDeviceId: null, IsActive: true },
                "UU startup: a later same-label connection gets a separate row with no inherited identity");
            DeviceOpen(current, b, startupAt + 111 * hz);
            SetUi(startupAt + 123 * hz, startupAt + 108 * hz);
            Sample(current, startupAt + 123 * hz);
            check(current.GetStatus().OperatorName == "Bob" && previous.Rows.Count == 3
                && previous.Rows[2].ConfirmedDeviceId == b,
                "UU startup: verified handoff evidence resolves the new row independently");
        }

        foreach (var mismatch in new[] { "same-name reconnect", "process restarted", "unavailable UI",
            "expired checkpoint", "prior conflicts", "initial idle", "legacy process without a checkpoint", "binding removed" })
        {
            var repo = EndPrevious(conflict: mismatch == "prior conflicts");
            if (mismatch == "legacy process without a checkpoint") File.Delete(file);
            var oldBinding = settings.MemberDevices[0];
            if (mismatch == "binding removed") settings.MemberDevices.RemoveAt(0);
            using var restarted = new RemoteMonitorService(settings, repo);
            long start = mismatch == "expired checkpoint" ? exitAt + 91 * hz : startupAt;
            if (mismatch == "initial idle") Idle(restarted, start - hz);
            for (int i = 0; i <= 13; i += 13)
            {
                if (mismatch == "unavailable UI") UuControllerUi.Current = new(label, 1, null);
                else SetUi(start + i * hz, mismatch == "same-name reconnect" ? exitAt + 10 * hz : originalStart,
                    mismatch == "process restarted" ? processStarted + 1 : processStarted);
                Sample(restarted, start + i * hz);
            }
            check(restarted.GetStatus(true) is { IsRemote: true, OperatorName: null, HasConfirmedDevice: false }
                && repo.Rows.Count == 2 && repo.Rows[1].ConfirmedDeviceId == null,
                $"UU startup: {mismatch} never inherits the last member");
            if (mismatch == "binding removed") settings.MemberDevices.Insert(0, oldBinding);
        }

        var switched = EndPrevious();
        using (var restarted = new RemoteMonitorService(settings, switched))
        {
            SetUi(startupAt, originalStart);
            Sample(restarted, startupAt);
            DeviceOpen(restarted, b, startupAt + 2 * hz);
            SetUi(startupAt + 13 * hz, originalStart);
            Sample(restarted, startupAt + 13 * hz);
            check(restarted.GetStatus(true) is { OperatorName: "Bob", PeerSource: "file-trace" }
                && switched.Rows[0].ConfirmedDeviceId == a && switched.Rows[1].ConfirmedDeviceId == b,
                "UU startup: newly verified device evidence takes precedence over a restart checkpoint");
        }
        var delayedSwitch = EndPrevious();
        using (var restarted = new RemoteMonitorService(settings, delayedSwitch))
        {
            SetUi(startupAt, originalStart);
            Sample(restarted, startupAt);
            // 新控制端信号在初始关联窗口之外到达，旧 UI 计时暂时还没刷新。
            DeviceOpen(restarted, b, startupAt + 13 * hz);
            SetUi(startupAt + 14 * hz, originalStart);
            Sample(restarted, startupAt + 14 * hz);
            check(restarted.GetStatus(true) is { OperatorName: null, HasConfirmedDevice: false }
                && delayedSwitch.Rows[1].ConfirmedDeviceId == null,
                "UU startup: conflicting evidence arriving after the initial window vetoes restoration");
        }
        check(UuConnectionObservation.FromUi(pid, processStarted, startupAt, label, "链接时间未知") == null,
            "UU startup: an unrecognized timer produces no continuity evidence");
        UuControllerUi.Current = null;
    }
}
