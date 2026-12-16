using System.Reflection;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.System;
using Monitor.App.Services;

var tick = typeof(RemoteMonitorService).GetMethod("CheckAndUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!;
int passed = 0, failed = 0;
void Check(bool condition, string name)
{
    if (condition) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name); }
}
void Tick(RemoteMonitorService service) => tick.Invoke(service, [false]);
PeerCandidate Confirmed(string id, string? name = null) => new("uuremote", id, name ?? id + "-device", 1, "ui") { IsConfirmed = true };
AppSettings Settings() => new() { MemberRoster = ["Alice", "Bob", "Manual-A"], MemberDevices = new() {
    new() { Tool = "uuremote", DeviceId = "A", MemberName = "Alice" },
    new() { Tool = "uuremote", DeviceId = "B", MemberName = "Bob" } } };
RemoteMonitorService Create(AppSettings settings, MemoryRemoteRepo repo, params PeerCandidate[] initial)
{
    ProcessDetector.Result = new();
    PeerIdentityResolver.Initial = initial.ToList();
    PeerIdentityResolver.Current = initial.ToList();
    PeerIdentityResolver.RefreshCalls = 0;
    PeerNetworkResolver.Result = new(null, null);
    return new(settings, repo);
}

{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo);
    Tick(service);
    PeerIdentityResolver.Current = new() { Confirmed("A") };
    Tick(service);
    Check(service.GetStatus().OperatorName == "Alice" && service.GetStatus().OperatorSource == "auto", "late confirmation fills current automatic operator");
    Check(repo.Rows.Single().OperatorName == "Alice" && repo.Rows[0].PeerDeviceId == "A", "late confirmation updates the original row");
    var updates = repo.IdentityUpdates;
    Tick(service);
    Check(repo.IdentityUpdates == updates, "unchanged identity does not rewrite the database each tick");
}
{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo, new PeerCandidate("uuremote", "A", "Online device A", .4, "cli"));
    Tick(service);
    PeerIdentityResolver.Current = [];
    Tick(service); Tick(service);
    var status = service.GetStatus();
    Check(status.PeerDeviceId == null && status.PeerSource == null && repo.Rows.Single().PeerDeviceId == null
        && repo.IdentityUpdates == 1, "empty UI refresh clears an unconfirmed CLI candidate");
    Check(status.OperatorName == null && status.ConfirmedDeviceLabel == null && status.RememberableDevice == null
        && repo.Rows[0].ConfirmedDeviceId == null, "cleared CLI candidate cannot confirm or bind a device");
    PeerIdentityResolver.Current = [Confirmed("B")];
    Tick(service);
    Check(repo.Rows.Count == 1 && repo.Rows[0].ConfirmedDeviceId == "B" && service.GetStatus().OperatorName == "Bob",
        "confirmed UI observation fills the same segment");
}
{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo, new PeerCandidate("uuremote", "X", "guessed-name", .99, "fingerprint"));
    PeerNetworkResolver.Result = new("network-name", "192.0.2.1");
    Tick(service);
    PeerIdentityResolver.Current = new() { Confirmed("A") };
    Tick(service);
    Check(PeerIdentityResolver.RefreshCalls == 1 && service.GetStatus().PeerDeviceId == "A", "existing name and IP never block stronger UI observation");
    Check(repo.Rows.Count == 1 && repo.Rows[0].OperatorName == "Alice", "a guessed ID never splits a session when confirmation arrives");
}
foreach (var gap in new[] { "none", "empty", "multiple", "miss" })
{
    var repo = new MemoryRemoteRepo();
    var settings = Settings();
    using var service = Create(settings, repo, Confirmed("A"));
    Tick(service);
    service.TrySetOperatorName("Manual-A", false, out _);
    var originalId = service.GetActiveSessionId();
    if (gap != "none")
    {
        if (gap == "miss") ProcessDetector.Result = new() { IsDetected = false };
        else PeerIdentityResolver.Current = gap == "empty" ? new() : new() { new("uuremote", "", "two controllers", 1, "ui") };
        Tick(service);
        Check(service.GetStatus().IsRemote && repo.Rows.Count == 1, gap + ": missing identity does not end occupancy");
    }
    ProcessDetector.Result = new();
    PeerIdentityResolver.Current = new() { Confirmed("B") };
    Tick(service);
    Check(repo.Rows.Count == 2 && !repo.Rows[0].IsActive && repo.Rows[0].EndReason == "controller_changed", gap + ": confirmed A to B closes A and starts B");
    Check(repo.Rows[0].PeerDeviceId == "A" && repo.Rows[0].OperatorName == "Manual-A", gap + ": old history keeps A and its manual operator");
    Check(service.GetActiveSessionId() != originalId && service.GetStatus().OperatorName == "Bob" && repo.Rows[1].OperatorSource == "auto", gap + ": new controller does not inherit the previous manual name");
    Tick(service);
    Check(repo.Rows.Count == 2, gap + ": unchanged B does not split again");
}
{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo, Confirmed("A"));
    Tick(service);
    PeerIdentityResolver.Current = new() { Confirmed("B") };
    Tick(service);
    Check(repo.Rows.Count == 2 && repo.Rows[0].OperatorName == "Alice" && repo.Rows[1].OperatorName == "Bob", "automatic A to B keeps separate historical operators");
}
foreach (var observation in new[] { "empty", "multiple", "unconfirmed" })
{
    var settings = new AppSettings { MemberRoster = ["Manual-A"] };
    var repo = new MemoryRemoteRepo();
    using var service = Create(settings, repo, Confirmed("A"));
    Tick(service);
    PeerIdentityResolver.Current = observation switch {
        "empty" => new(),
        "multiple" => new() { Confirmed("A"), Confirmed("", "other controller") },
        _ => new() { new("uuremote", "A", "A-device", .99, "fingerprint") }
    };
    Tick(service);
    Check(service.GetStatus().IsRemote && service.GetStatus().OperatorName == null, observation + ": current automatic identity is withdrawn without ending occupancy");
    Check(service.TrySetOperatorName("Manual-A", true, out _) && settings.MemberDevices.Count == 0 && settings.Saves == 0, observation + ": remember device cannot reuse stale A or select one of multiple controllers");
    Check(repo.Rows[0].OperatorName == "Manual-A", observation + ": manual name saves even when binding is skipped");
}
{
    var settings = Settings();
    var repo = new MemoryRemoteRepo();
    using var service = Create(settings, repo, Confirmed("A"));
    Tick(service);
    PeerIdentityResolver.Current = new();
    Tick(service);
    Check(service.GetStatus().OperatorName == null && service.GetStatus().PeerDeviceId == null, "empty observation clears the previous automatic current identity");
    Check(repo.Rows[0].OperatorName == "Alice" && repo.Rows[0].PeerDeviceId == "A", "empty observation preserves the last confirmed historical identity");
    PeerIdentityResolver.Current = new() { Confirmed("A") };
    Tick(service);
    Check(repo.Rows.Count == 1 && service.GetStatus().OperatorName == "Alice", "the same confirmed controller recovers without a new session");
}
{
    var settings = new AppSettings { MemberRoster = ["Alice"], MemberDevices = new() { new() { Tool = "uuremote", DeviceId = "name:Known", MemberName = "Alice" } } };
    var repo = new MemoryRemoteRepo();
    using var service = Create(settings, repo, Confirmed("", "Known"));
    Tick(service);
    Check(service.GetStatus().OperatorName == null, "legacy name-only binding cannot assign a current operator");
    service.TrySetOperatorName("Alice", true, out _);
    Check(settings.MemberDevices.Count == 1 && settings.Saves == 0, "name-only identity cannot learn a new device binding");
    PeerIdentityResolver.Current = new() { Confirmed("A", "Known") };
    Tick(service);
    Check(service.GetStatus().PeerDeviceId == "A" && repo.Rows.Count == 1, "name-only identity keeps refreshing until a unique ID arrives");
}
{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo, Confirmed("A"));
    Tick(service);
    service.TrySetOperatorName("Manual-A", false, out _);
    PeerIdentityResolver.Current = new();
    Tick(service);
    Check(service.GetStatus().OperatorName == "Manual-A", "temporary identity loss preserves a manual name");
    ProcessDetector.Result = new() { RemoteType = "ToDesk", ActiveToolIds = new() { "todesk" }, ActiveToolNames = new() { "ToDesk" } };
    PeerIdentityResolver.Initial = new();
    Tick(service);
    Check(repo.Rows.Count == 2 && !repo.Rows[0].IsActive && repo.Rows[0].EndReason == "tool_changed"
        && repo.Rows[0].RemoteType == "UU远程" && repo.Rows[0].OperatorName == "Manual-A"
        && repo.Rows[0].ConfirmedDeviceId == "A", "tool change keeps the original tool, confirmed device and manual name in history");
    Check(repo.Rows[1].RemoteType == "ToDesk" && repo.Rows[1].OperatorName == null
        && repo.Rows[1].ConfirmedDeviceId == null, "new tool does not inherit the previous operator or device");
    ProcessDetector.Result = new();
    PeerIdentityResolver.Initial = new() { Confirmed("B") };
    Tick(service);
    Check(repo.Rows.Count == 3 && service.GetStatus().OperatorName == "Bob", "returning to UU registers its current controller in a new segment");
}
{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo, Confirmed("A"));
    Tick(service);
    ProcessDetector.Result = new()
    {
        RemoteType = "ToDesk + UU远程",
        ActiveToolIds = ["todesk", "uuremote"],
        ActiveToolNames = ["ToDesk", "UU远程"]
    };
    Tick(service); Tick(service);
    Check(repo.Rows.Count == 2 && repo.Rows[0].OperatorName == "Alice" && repo.Rows[0].ConfirmedDeviceId == "A"
        && repo.Rows[1].ConfirmedDeviceId == null && service.GetStatus().Conflict,
        "adding a concurrent tool keeps the confirmed single-tool history and opens one conflict segment");
    ProcessDetector.Result = new();
    Tick(service);
    Check(repo.Rows.Count == 3 && service.GetStatus().OperatorName == "Alice"
        && repo.Rows[1].EndReason == "tool_changed", "leaving a conflict opens a new confirmed single-tool segment");
}
{
    var settings = Settings();
    var repo = new MemoryRemoteRepo();
    using var service = Create(settings, repo, Confirmed("name:Example", "Example"));
    Tick(service);
    Check(service.GetStatus().RememberableDevice == null && repo.Rows[0].ConfirmedDeviceId == null
        && service.TrySetOperatorName("Alice", true, out _) && settings.MemberDevices.Count == 2,
        "name-prefixed candidates cannot be remembered or written as confirmed devices");
}
{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo, Confirmed("A"));
    ProcessDetector.Result.SunloginAgentStatus = "matched";
    PeerNetworkResolver.Result = new("remote-device", "192.0.2.2");
    Tick(service);
    Check(service.GetStatus().PeerIp == "192.0.2.2" && service.GetStatus().PeerConfidence > 0,
        "active session reports its current peer metadata");
    ProcessDetector.Result = new() { IsDetected = false, SunloginAgentStatus = "path_unavailable" };
    Tick(service);
    Check(service.GetStatus().IsRemote && service.GetStatus().SunloginAgentStatus == "path_unavailable",
        "held session reports the latest Sunlogin agent diagnostic");
    Tick(service);
    Check(!service.GetStatus().IsRemote && service.GetStatus().SunloginAgentStatus == "path_unavailable",
        "idle status keeps the Sunlogin agent diagnostic");
    var peer = service.GetActivePeer();
    var fields = BindingFlags.Instance | BindingFlags.NonPublic;
    Check(peer == (null, null, null)
        && typeof(RemoteMonitorService).GetField("_peerIp", fields)!.GetValue(service) == null
        && (double)typeof(RemoteMonitorService).GetField("_peerConfidence", fields)!.GetValue(service)! == 0
        && typeof(RemoteMonitorService).GetField("_peerSource", fields)!.GetValue(service) == null,
        "normal disconnect clears active peer metadata");
    ProcessDetector.Result = new();
    PeerIdentityResolver.Initial = new() { Confirmed("B") };
    Tick(service);
    Check(repo.Rows.Count == 2 && repo.Rows[0].EndReason == "normal" && service.GetStatus().OperatorName == "Bob", "normal disconnect clears the old identity anchor");
}
foreach (var initial in new[] { Confirmed("", "A-name"), Confirmed("A", "A-name") })
{
    var settings = Settings();
    settings.MemberDevices.Add(new() { Tool = "uuremote", DeviceId = "name:A-name", MemberName = "Alice" });
    settings.MemberDevices.Add(new() { Tool = "uuremote", DeviceId = "name:B-name", MemberName = "Bob" });
    var repo = new MemoryRemoteRepo();
    using var service = Create(settings, repo, initial);
    Tick(service);
    PeerIdentityResolver.Current = new() { Confirmed("", "B-name") };
    Tick(service);
    Check(repo.Rows.Count == 2 && repo.Rows[0].OperatorName == (initial.DeviceId == "A" ? "Alice" : null)
        && repo.Rows[1].OperatorName == null, "name-only handoff cannot assign the new operator");
}
{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo, Confirmed("A", "same-name"));
    Tick(service);
    PeerIdentityResolver.Current = new() { Confirmed("", "same-name") }; Tick(service);
    PeerIdentityResolver.Current = new() { Confirmed("B", "same-name") }; Tick(service);
    Check(repo.Rows.Count == 2, "temporarily missing ID does not discard known ID for same-name handoff");
}
foreach (var unavailable in new[] { "error", "disabled", "miss" })
{
    var settings = new AppSettings { MemberRoster = ["Manual-A"] };
    var repo = new MemoryRemoteRepo();
    using var service = Create(settings, repo, Confirmed("A")); Tick(service);
    if (unavailable == "error") ProcessDetector.Result = new() { ErrorMessage = "isolated failure" };
    else if (unavailable == "disabled") settings.RemoteMonitorEnabled = false;
    else ProcessDetector.Result = new() { IsDetected = false };
    Tick(service);
    Check(service.TrySetOperatorName("Manual-A", true, out _) && settings.MemberDevices.Count == 0 && settings.Saves == 0,
        unavailable + ": manual name can save without binding stale confirmation");
}
{
    var settings = Settings();
    settings.MemberRoster = [];
    var repo = new MemoryRemoteRepo();
    using var service = Create(settings, repo, Confirmed("A"));
    Tick(service);
    var active = service.GetStatus();
    Check(active.ConfirmedDeviceLabel == "A-device" && active.OperatorName == null,
        "a recognized device for a legacy unlisted member does not auto-register");
    Check(!service.TrySetOperatorName("Alice", true, out _) && repo.Rows[0].OperatorName == null
        && settings.MemberDevices.Count == 2, "an empty roster rejects even a previously bound member");
    Check(service.TryChangeMemberRoster(" Alice ", add: true, out _) && settings.MemberRoster.SequenceEqual(["Alice"])
        && !service.TryChangeMemberRoster("ALICE", add: true, out _), "roster saves canonical spelling and rejects duplicates");
    Check(!service.TrySetOperatorName("Alice", false, out _, active.ActiveSessionId!.Value + 1)
        && repo.Rows[0].OperatorName == null, "a stale popup cannot register into a different session");
    Check(service.TrySetOperatorName(" alice ", false, out _, active.ActiveSessionId)
        && repo.Rows[0].OperatorName == "Alice", "a valid popup registers the canonical roster name");
    Check(service.TryChangeMemberRoster("Alice", add: false, out _)
        && !service.TrySetOperatorName("Alice", false, out _) && repo.Rows[0].OperatorName == "Alice",
        "removing a member blocks new registration and preserves the recorded name");
}
{
    var settings = new AppSettings { MemberRoster = ["Alice"] };
    var repo = new MemoryRemoteRepo();
    using var service = Create(settings, repo, Confirmed("A"));
    Tick(service);
    var active = service.GetStatus();
    Check(active.RememberableDevice == ("uuremote", "A"), "the popup receives a bindable, confirmed controller");
    Check(!service.TrySetOperatorName("Alice", true, out _, active.ActiveSessionId, ("uuremote", "B"))
        && settings.MemberDevices.Count == 0 && repo.Rows[0].OperatorName == null,
        "a stale device selection cannot bind a different controller");
    Check(service.TrySetOperatorName("Alice", true, out _, active.ActiveSessionId, active.RememberableDevice)
        && settings.MemberDevices.Single().DeviceId == "A", "opt-in binds the controller shown in the popup");
}
{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo, Confirmed("A")); Tick(service);
    PeerIdentityResolver.Current = new() { Confirmed("B") };
    PeerIdentityResolver.Initial = new() { Confirmed("B") };
    repo.FailAddOnce = true;
    try { Tick(service); Check(false, "handoff insert failure is visible"); }
    catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException)
    { Check(true, "handoff insert failure is visible"); }
    Tick(service);
    Check(repo.Rows.Count == 2 && repo.Rows[0].OperatorName == "Alice" && !repo.Rows[0].IsActive
        && repo.Rows[1].OperatorName == "Bob" && repo.Rows[1].IsActive,
        "failed handoff insertion cannot reuse or overwrite the ended old record");
}
{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo); Tick(service);
    PeerIdentityResolver.Current = new() { Confirmed("A") }; repo.FailIdentityOnce = true;
    try { Tick(service); Check(false, "identity persistence failure is visible"); }
    catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException)
    { Check(true, "identity persistence failure is visible"); }
    Tick(service);
    Check(repo.Rows.Single().OperatorName == "Alice", "unchanged confirmed identity retries a failed database write");
}
{
    var repo = new MemoryRemoteRepo { FailAddOnce = true };
    using var service = Create(Settings(), repo, Confirmed("A"));
    PeerNetworkResolver.Result = new("network-name", "192.0.2.1");
    try { Tick(service); }
    catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
    ProcessDetector.Result = new() { IsDetected = false };
    Tick(service);
    var flags = BindingFlags.Instance | BindingFlags.NonPublic;
    object? ReadState(string field) => typeof(RemoteMonitorService).GetField(field, flags)!.GetValue(service);
    Check(repo.Rows.Count == 0 && service.GetStatus().Status == "idle"
        && ReadState("_peerDeviceId") == null && ReadState("_peerIp") == null
        && ReadState("_lastOperatorName") == null && ReadState("_lastPositiveDetection") == null
        && !(bool)ReadState("_identityNeedsPersistence")!,
        "failed session insertion followed by disconnect leaves no pending peer or operator state");
}
{
    var repo = new MemoryRemoteRepo { FailAddOnce = true };
    var settings = Settings(); settings.RemoteMonitorInterval = 1;
    using var service = Create(settings, repo, Confirmed("A"));
    await service.StartAsync(CancellationToken.None);
    for (int i = 0; i < 50 && service.GetActiveSessionId() == null; i++) await Task.Delay(100);
    Check(repo.AddAttempts >= 2 && repo.Rows.Count == 1 && service.GetStatus().OperatorName == "Alice",
        "real monitor loop recovers after a failed tick without restarting the service");
    await service.StopAsync(CancellationToken.None);
}
{
    var repo = new MemoryRemoteRepo();
    var settings = Settings();
    using var service = Create(settings, repo, new PeerCandidate("uuremote", "C", "candidate", 1, "cli"));
    Tick(service);
    Check(service.GetDeviceBindingState().Observations.Count == 0
        && !service.TryChangeDeviceBinding("uuremote", "C", "Alice", false, out _),
        "unconfirmed ID cannot be listed or bound");

    PeerIdentityResolver.Current = [Confirmed("C", "candidate")];
    Tick(service);
    ProcessDetector.Result = new() { IsDetected = false };
    Tick(service); Tick(service);
    Check(service.GetDeviceBindingState().Observations.Single().ConfirmedDeviceId == "C"
        && repo.Rows.Single().OperatorName == null && !repo.Rows.Single().IsActive,
        "confirmed ID stays available after disconnect without rewriting past operator");
    Check(service.TryChangeDeviceBinding("uuremote", "C", " alice ", false, out _)
        && settings.MemberDevices.Single(b => b.DeviceId == "C").MemberName == "Alice",
        "administrator binds a disconnected device to a canonical member");

    ProcessDetector.Result = new();
    PeerIdentityResolver.Initial = [Confirmed("C", "candidate")];
    Tick(service);
    Check(service.GetStatus().OperatorName == "Alice", "next positively identified session uses the binding");
    Check(service.TryChangeDeviceBinding("uuremote", "C", null, true, out _)
        && !service.TryChangeDeviceBinding("todesk", "C", "Alice", false, out _),
        "device can be unbound and observations remain scoped to the remote tool");
}
{
    var repo = new MemoryRemoteRepo();
    var settings = Settings();
    using var service = Create(settings, repo);
    ProcessDetector.Result = new() { IsDetected = false, ProbeUnavailable = true, RunningToolNames = ["ToDesk"] };
    Tick(service);
    Check(service.GetStatus().Status == "unknown" && !service.GetStatus().IsRemote,
        "unavailable remote probe reports unknown instead of idle");

    ProcessDetector.Result = new() { IsDetected = true, RemoteType = "UU远程", ActiveToolIds = ["uuremote"] };
    Tick(service);
    await service.SetEnabledAsync(false);
    await service.StopAsync(CancellationToken.None);
    await service.StopAsync(CancellationToken.None);
    Check(!settings.RemoteMonitorEnabled && service.GetStatus().Status == "disabled" && !repo.Rows.Single().IsActive,
        "disabling remote monitor closes active session cleanly and tolerates repeated stops");
    await service.SetEnabledAsync(true);
    Check(settings.RemoteMonitorEnabled && service.GetStatus().Status != "disabled",
        "re-enabling remote monitor restarts detection");
    await service.StopAsync(CancellationToken.None);
}

{
    var repo = new MemoryRemoteRepo();
    var config = Settings();
    using var service = Create(config, repo, Confirmed("A"));
    Tick(service);
    var first = repo.Rows.Single().Id;
    Check(service.TryCorrectSessionOperator(first, " bob ", out _)
        && service.GetStatus().OperatorName == "Bob" && service.GetStatus().OperatorSource == "manual",
        "administrator can correct a live automatically attributed session");
    Tick(service);
    Check(repo.Rows[0].OperatorName == "Bob" && repo.Rows[0].OperatorSource == "manual" && config.Saves == 0,
        "manual correction survives sampling and does not update a device binding");

    ProcessDetector.Result = new() { IsDetected = false };
    Tick(service); Tick(service);
    ProcessDetector.Result = new();
    Tick(service);
    Check(service.GetStatus().OperatorName == "Alice" && repo.Rows.Count == 2,
        "the next connection uses the original device binding");
    Check(service.TryCorrectSessionOperator(first, "Manual-A", out _)
        && repo.Rows[0].OperatorName == "Manual-A" && service.GetStatus().OperatorName == "Alice",
        "a correction after disconnect changes only the selected historical session");
    Check(!service.TryCorrectSessionOperator(first, "unknown member", out _)
        && !service.TryCorrectSessionOperator(int.MaxValue, "Alice", out _)
        && repo.Rows[0].OperatorName == "Manual-A",
        "unknown members and missing sessions cannot be corrected");
}

{
    var repo = new MemoryRemoteRepo();
    using var service = Create(Settings(), repo, Confirmed("A"));
    Tick(service);
    var first = service.GetActiveSessionId();
    ProcessDetector.Result = new() { IsDetected = false };
    Tick(service);
    ProcessDetector.Result = new();
    Tick(service);
    Check(service.GetActiveSessionId() == first && repo.Rows.Count == 1,
        "one missed UU sample followed by the same confirmed controller keeps the session");
    ProcessDetector.Result = new() { IsDetected = false };
    Tick(service);
    Tick(service);
    ProcessDetector.Result = new();
    Tick(service);
    Check(repo.Rows.Count == 2 && !repo.Rows[0].IsActive && repo.Rows[0].EndReason == "normal"
        && repo.Rows[1].IsActive && service.GetActiveSessionId() != first,
        "two missed UU samples close the old session before the same controller starts another");
}

AppPaths.Cleanup();
Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
return failed == 0 ? 0 : 1;
