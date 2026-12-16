using Microsoft.Diagnostics.Tracing.Session;
using Monitor.App.Infrastructure.System;

int passed = 0, failed = 0;
void Check(string description, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {description}");
    if (ok) passed++; else failed++;
}

using var activity = new UuNetworkActivity();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
activity.Observe([101]);
var old = await TraceEventSession.Readers.Reader.ReadAsync(timeout.Token);
old.PauseDisposal = true;
try
{
    activity.Stop();
    await old.Disposing.Task.WaitAsync(timeout.Token);
    activity.Observe([102]);
    Check("a replacement waits for the old reader to release ETW", !TraceEventSession.Readers.Reader.TryPeek(out _));

    old.EmitTraffic(102);
    Check("events from a stopped reader cannot populate the new target", !activity.Observe([102]));
}
finally
{
    old.ReleaseDisposal.Set();
}

var replacement = await TraceEventSession.Readers.Reader.ReadAsync(timeout.Token);
replacement.EmitTraffic(102);
Check("the new target survives cleanup and its reader starts without another poll",
    replacement != old && activity.Observe([102]));

foreach (bool ipv6 in new[] { false, true })
{
    var pid = ipv6 ? 204 : 203;
    activity.Observe([pid]);
    long now = System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency;
    replacement.EmitPaired(pid, ipv6, now, samePort: false);
    Check($"IPv6={ipv6}: unrelated receive port cannot sustain", activity.ObserveSnapshot([pid]).Snapshot is { Sustained: false });
    replacement.EmitPaired(pid, ipv6, now, samePort: true);
    Check($"IPv6={ipv6}: ETW pairs reverse ports and counts bytes and packets without establishing a session",
        activity.ObserveSnapshot([pid]).Snapshot is { Sustained: true, HasTraffic: false, SendBytes: 57600,
            ReceiveBytes: 2400, SendPackets: 48, ReceivePackets: 12 });
}
activity.Dispose();
await replacement.Disposing.Task.WaitAsync(timeout.Token);
Check("final disposal prevents new readers", !activity.Observe([103]) && !TraceEventSession.Readers.Reader.TryPeek(out _));

Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
return failed == 0 ? 0 : 1;
