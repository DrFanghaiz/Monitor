using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Monitor.App.Infrastructure.System;
using static Monitor.App.Infrastructure.System.UuPopupState;

int passed = 0, failed = 0;
void Check(bool ok, string name)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
}

const string actual = "正被【手机尾号**44】的用户远程控制中";
Check(UuControlPopup.Parse([actual], true) == (Active, "44"), "recorded masked account text and disconnect action");
Check(UuControlPopup.Parse([actual], false) == (Unknown, null), "text alone cannot prove control");
Check(UuControlPopup.Parse([], true) == (Unknown, null), "button alone cannot prove control");
Check(UuControlPopup.Parse(["客户端已锁定", "手机尾号**44"], true) == (Unknown, null), "lock-page mask cannot identify a remote account");
Check(UuControlPopup.Parse(["正在连接"], true) == (Unknown, null), "other text stays unknown");
foreach (var token in new[] { "（手机尾号 ****00）", "【 手机尾号 ＊ 00 】", "(手机尾号*00)", "[手机尾号***00]", "手机尾号**00" })
    Check(UuControlPopup.Parse([$"正被 {token} 的用户远程控制中"], true) == (Active, "00"), "mask and bracket variants preserve leading zeros");
foreach (var suspect in new[] { "手机尾号44", "手机尾号**1", "手机尾号**123", "手机尾号**ab", "手机尾号13800000000",
             "手机尾号138****0044", "手机尾号**44**55", "设备尾号**44", "手机尾号**44（电脑）" })
    Check(UuControlPopup.Parse([$"正被【{suspect}】的用户远程控制中"], true) == (Active, null), "state is independent of ambiguous or unmasked account data");
Check(UuControlPopup.Parse([actual, actual.Replace("44", "55")], true) == (Unknown, null), "two simultaneous account statements are ambiguous");
Check(UuControlPopup.Parse([actual, actual], true) == (Unknown, null), "same suffix cannot disambiguate two controls");
Check(UuControlPopup.Parse(["正被【手机尾号**44、手机尾号**55】的用户远程控制中"], true) == (Unknown, null), "multiple suffixes in a single text are rejected");
foreach (string ended in new[] { "远程控制已结束", "远控已断开", "连接失败", "断开与【手机尾号****44】的远程连接", "已断开与【手机尾号**44】的远程连接" })
{
    Check(UuControlPopup.Parse([ended], false) == (Ended, null), $"terminal phrase '{ended}' yields Ended with no suffix");
    Check(UuControlPopup.Parse([actual, ended], true).State != Active, "terminal state vetoes residual active label");
    Check(UuControlPopup.Parse([actual + ended], true).State != Active, "terminal wording vetoes active substring");
    Check(UuControlPopup.Parse([ended], true) == (Unknown, null), "terminal wording with live disconnect button stays Unknown");
}
Check(UuControlPopup.Parse(["断开与", "【手机尾号****44】", "的远程连接"], false) == (Ended, null),
    "4.61: split middleWidget ended labels parse as Ended without exposing suffix");
Check(UuControlPopup.Parse(["确定断开与【手机尾号****44】的远程连接？"], false) == (Unknown, null),
    "4.61: confirmation prompt wording is not treated as Ended");
Check(UuControlPopup.Parse(["是否断开远程连接"], false) == (Unknown, null),
    "4.61: question wording is not treated as Ended");
Check(UuControlPopup.Parse(["断开远控"], false) == (Unknown, null),
    "4.61: button label alone is not treated as Ended");
// 4.61 Codex #9 regressions: split veto words, interrogative 吗, copy-failure false Ended, double-ended reinforcement, split Active.
Check(UuControlPopup.Parse(["断开与对方的远程连接吗？"], false) == (Unknown, null),
    "4.61: interrogative '吗？' wording is not treated as Ended");
Check(UuControlPopup.Parse(["正在", "断开与对方的远程连接"], false) == (Unknown, null),
    "4.61: split in-progress '正在' + '断开与...' stays Unknown");
Check(UuControlPopup.Parse(["确", "认断开与对方的远程连接？"], false) == (Unknown, null),
    "4.61: split confirmation '确' + '认断开与...' stays Unknown");
Check(UuControlPopup.Parse(["远程连接中", "复制失败"], false) == (Unknown, null),
    "4.61: unrelated failure ('复制失败') alongside '远程连接中' is not treated as Ended");
Check(UuControlPopup.Parse(["远程连接已断开", "已结束"], false) == (Ended, null),
    "4.61: reinforced terminal labels ('远程连接已断开', '已结束') still parse as Ended");
Check(UuControlPopup.Parse(["正被", "【手机尾号****44】", "的用户远程控制中"], true) == (Active, "44"),
    "4.61: split multi-node Active wording parses Active and extracts masked suffix");
Check(!new UuPopupSample(Active, "44", 1).ToString().Contains("44"), "default diagnostic string omits masked suffix");
Check(UuControlPopup.Parse(["查询设置失败"], false) == (Unknown, null), "a generic error cannot establish a terminal state");
Check(UuControlPopup.Parse([actual, "正在断开"], true) == (Unknown, null), "an ambiguous transition clears the hint");
Check(!UuDeviceCatalog.IsTrustedBinary(typeof(UuControlPopup).Assembly.Location, "GameViewer.exe"),
    "an unsigned binary fails the GameViewer trust gate");

// Synchronous UIA providers are replaced by controlled callbacks. No live client is queried.
long sec = Stopwatch.Frequency;
var pending = typeof(UuControlPopup).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!;
Task Finish(UuControlPopup popup) => ((Task)pending.GetValue(popup)!).WaitAsync(TimeSpan.FromSeconds(3));
var initial = new UuControlPopup.Reading(10, 20, Active, "00");
var reading = initial;
bool visible = true;
int scans = 0;
using (var popup = new UuControlPopup(_ => { Interlocked.Increment(ref scans); return reading; },
           (pid, _) => visible && pid == 10, TimeSpan.FromSeconds(1), (pid, _) => pid == 10))
{
    Check(popup.Observe(1, sec).State == Unknown, "first call only schedules background scan");
    await Finish(popup);
    Check(popup.Observe(1, sec + 1) == new UuPopupSample(Active, "00", sec), "finished UIA observation has its own monotonic sample time");
    Check(scans == 1, "frequent polls reuse a fresh observation");
    Check(popup.Observe(1, 9 * sec).State == Unknown, "an old observation cannot extend a session");
    await Finish(popup);
    Check(popup.Observe(2, 9 * sec).State == Unknown, "handoff ignores a completed old-session query");
    await Finish(popup);
    Check(popup.Observe(2, 9 * sec + 1).State == Unknown, "a residual dialog cannot be assigned to the new session");
    visible = false;
    popup.Observe(2, 9 * sec + 2);
    visible = true;
    popup.Observe(2, 10 * sec);
    await Finish(popup);
    Check(popup.Observe(2, 10 * sec + 1).State == Unknown, "restoring an old hidden dialog cannot reactivate it");
    reading = initial with { Window = 21 };
    popup.Observe(2, 11 * sec);
    await Finish(popup);
    Check(popup.Observe(2, 11 * sec + 1).Suffix == "00", "a distinct dialog can have the same suffix");
    visible = false;
    Check(popup.Observe(2, 11 * sec + 2).State == Unknown, "closing or minimizing the dialog clears its hint");
    visible = true;
    reading = initial with { Window = 22, Pid = 99 };
    popup.Observe(2, 12 * sec);
    await Finish(popup);
    Check(popup.Observe(2, 12 * sec + 1).State == Unknown, "wrong or exited process cannot retain a positive result");
    reading = initial with { Window = 23, State = Ended, Suffix = "44", Width = 376, Height = 128 };
    popup.Observe(2, 13 * sec);
    await Finish(popup);
    var endedSample = popup.Observe(2, 13 * sec + 1);
    Check(endedSample.State == Ended && endedSample.Suffix == null && endedSample.SizeText == "376x128",
        "4.61: Ended observation strips any suffix and preserves diagnostic size");

    // 4.61: lingering Ended popup from previous session is quarantined for a new session,
    // yet if UU reuses the same HWND and turns it back to Active, the new session accepts it cleanly.
    popup.Clear();
    reading = new UuControlPopup.Reading(10, 23, Ended, null, 376, 128);
    popup.Observe(3, 15 * sec);
    await Finish(popup);
    Check(popup.Observe(3, 15 * sec + 1).State == Unknown,
        "4.61: residual Ended popup from previous session is ignored by a newly established session");
    reading = new UuControlPopup.Reading(10, 23, Active, "88", 376, 173);
    popup.Observe(3, 17 * sec);
    await Finish(popup);
    var reusedActive = popup.Observe(3, 17 * sec + 1);
    Check(reusedActive.State == Active && reusedActive.Suffix == "88" && reusedActive.SizeText == "376x173",
        "4.61: reused HWND transitioning from retired Ended back to Active is accepted for the new session");

    // 4.61: Active -> Unknown -> Active within the same session recovers cleanly.
    reading = new UuControlPopup.Reading(10, 23, Unknown, null);
    popup.Observe(3, 19 * sec);
    await Finish(popup);
    Check(popup.Observe(3, 19 * sec + 1).State == Unknown, "4.61: Active -> Unknown clears temporary hint");
    reading = new UuControlPopup.Reading(10, 23, Active, "88", 376, 173);
    popup.Observe(3, 21 * sec);
    await Finish(popup);
    Check(popup.Observe(3, 21 * sec + 1) is { State: Active, Suffix: "88" }, "4.61: Active -> Unknown -> Active restores hint");

    // 4.61: Active -> Ended on same session immediately transitions to Ended with null suffix.
    reading = new UuControlPopup.Reading(10, 23, Ended, "88", 376, 128);
    popup.Observe(3, 23 * sec);
    await Finish(popup);
    Check(popup.Observe(3, 23 * sec + 1) is { State: Ended, Suffix: null }, "4.61: Active -> Ended revokes suffix immediately");

    popup.Clear();
    Check(popup.Observe(4, 25 * sec).State == Unknown, "explicit clear discards observation");
}

using (var stalled = new ManualResetEventSlim())
using (var started = new ManualResetEventSlim())
using (var popup = new UuControlPopup(ct =>
{
    started.Set();
    if (!stalled.Wait(TimeSpan.FromSeconds(4))) throw new TimeoutException();
    return initial;
}, (_, _) => true, TimeSpan.FromMilliseconds(300)))
{
    popup.Observe(3, sec);
    Check(started.Wait(TimeSpan.FromSeconds(2)), "collector is scheduled independently");
    var first = pending.GetValue(popup);
    await Task.Delay(350);
    Check(popup.Observe(3, 2 * sec).State == Unknown && ReferenceEquals(first, pending.GetValue(popup)),
        "timed-out provider remains single-flight until it returns");
    popup.Observe(4, 3 * sec);
    stalled.Set();
    await Finish(popup);
    Check(popup.Observe(4, 4 * sec).State == Unknown, "late completion is discarded after a session switch");
    await Finish(popup);
    Check(popup.Observe(4, 4 * sec + 1).State == Unknown, "the old window remains quarantined after its query returns");
}
using (var popup = new UuControlPopup((Func<CancellationToken, UuControlPopup.Reading>)(_ => throw new COMException()), (_, _) => true, TimeSpan.FromSeconds(1)))
{
    popup.Observe(1, sec);
    bool providerFailed = false;
    try { await Finish(popup); }
    catch (COMException) { providerFailed = true; }
    Check(providerFailed && popup.Observe(1, sec + 1).State == Unknown, "UIA provider errors leave the network decision independent");
}

// 4.61 Codex #2 regression: Session 1 observes window A (Active) -> hides A -> observes window B (Ended) -> Clear().
// Restoring window A in Session 2 must NOT leak Session 1's suffix.
{
    var visibleWindows = new HashSet<nint> { 100 };
    var currentReadings = new List<UuControlPopup.Reading> { new(10, 100, Active, "44", 376, 173) };
    using var popup = new UuControlPopup(_ => currentReadings.ToArray(),
        (pid, hwnd) => pid == 10 && visibleWindows.Contains(hwnd), TimeSpan.FromSeconds(1), (pid, _) => pid == 10);
    popup.Observe(1, sec);
    await Finish(popup);
    Check(popup.Observe(1, sec + 1) is { State: Active, Suffix: "44" }, "4.61 #2 setup: Session 1 accepts window A");
    visibleWindows.Remove(100);
    visibleWindows.Add(101);
    currentReadings = [new(10, 101, Ended, null, 376, 128)];
    popup.Observe(1, 3 * sec);
    await Finish(popup);
    Check(popup.Observe(1, 3 * sec + 1).State == Ended, "4.61 #2 setup: Session 1 observes window B Ended");
    popup.Clear();
    visibleWindows.Clear();
    visibleWindows.Add(100);
    currentReadings = [new(10, 100, Active, "44", 376, 173)];
    popup.Observe(2, 5 * sec);
    await Finish(popup);
    Check(popup.Observe(2, 5 * sec + 1) is { State: Unknown, Suffix: null },
        "4.61 #2: hidden earlier Active window A retired on Clear cannot leak suffix into Session 2");
}

// 4.61 Codex #5 regression: Residual retired Ended window alongside a brand-new Active window must NOT hide the new Active window,
// while two concurrent non-retired Active windows still resolve to Unknown (conflict).
{
    var currentReadings = new List<UuControlPopup.Reading> { new(10, 200, Ended, null, 376, 128) };
    using var popup = new UuControlPopup(_ => currentReadings.ToArray(),
        (pid, _) => pid == 10, TimeSpan.FromSeconds(1), (pid, _) => pid == 10);
    popup.Observe(1, sec);
    await Finish(popup);
    Check(popup.Observe(1, sec + 1).State == Ended, "4.61 #5 setup: Session 1 retires Ended window B");
    popup.Clear();
    currentReadings =
    [
        new(10, 200, Ended, null, 376, 128),
        new(10, 201, Active, "77", 376, 173)
    ];
    popup.Observe(2, 3 * sec);
    await Finish(popup);
    Check(popup.Observe(2, 3 * sec + 1) is { State: Active, Suffix: "77" },
        "4.61 #5a: residual retired Ended window alongside new Active window still exposes new Active suffix");
    currentReadings =
    [
        new(10, 201, Active, "77", 376, 173),
        new(10, 202, Active, "88", 376, 173)
    ];
    popup.Observe(2, 5 * sec);
    await Finish(popup);
    Check(popup.Observe(2, 5 * sec + 1).State == Unknown,
        "4.61 #5b: two concurrent Active windows still yield Unknown conflict");
}

// 4.61 Codex #6 regression: Cancelled in-flight scan returning Unknown after Clear() must NOT overwrite an already-retired Ended window with Active,
// preserving same-HWND Active reuse in Session 2.
{
    using var scanStarted = new ManualResetEventSlim();
    using var releaseScan = new ManualResetEventSlim();
    int callCount = 0;
    using var popup = new UuControlPopup(ct =>
    {
        int n = Interlocked.Increment(ref callCount);
        if (n == 1) return [new UuControlPopup.Reading(10, 300, Ended, null, 376, 128)];
        if (n == 2)
        {
            scanStarted.Set();
            releaseScan.Wait(TimeSpan.FromSeconds(3));
            // Simulate cancelled scan returning Unknown for the same window.
            return [new UuControlPopup.Reading(10, 300, Unknown, null)];
        }
        return [new UuControlPopup.Reading(10, 300, Active, "99", 376, 173)];
    }, (pid, _) => pid == 10, TimeSpan.FromSeconds(2), (pid, _) => pid == 10);

    popup.Observe(1, sec);
    await Finish(popup);
    Check(popup.Observe(1, sec + 1).State == Ended, "4.61 #6 setup: Session 1 observes window 300 Ended");
    // Trigger 2nd scan (after freshness window) and call Clear() while scan #2 is in-flight.
    popup.Observe(1, 5 * sec);
    Check(scanStarted.Wait(TimeSpan.FromSeconds(2)), "4.61 #6 setup: second scan entered in-flight");
    popup.Clear();
    releaseScan.Set();
    await Finish(popup);
    // Session 2 reuses HWND 300 as Active("99").
    popup.Observe(2, 7 * sec);
    await Finish(popup);
    Check(popup.Observe(2, 7 * sec + 1) is { State: Active, Suffix: "99" },
        "4.61 #6: cancelled in-flight Unknown scan after Clear preserves Ended retirement and allows same-HWND Active reuse");
}

Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
return failed == 0 ? 0 : 1;
