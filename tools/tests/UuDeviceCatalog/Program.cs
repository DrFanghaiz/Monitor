using Monitor.App.Infrastructure.System;

int passed = 0, failed = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (ok) passed++; else failed++;
}

const string response = """
    {"success":true,"data":{"items":[
        {"deviceId":"desktop-sn","deviceName":"同名电脑","platform":"Windows","isOnline":false},
        {"deviceId":"laptop-sn","deviceName":"同名电脑","platform":"macOS","isOnline":true},
        {"deviceId":"duplicate","deviceName":"A"},
        {"deviceId":"duplicate","deviceName":"B"},
        {"deviceId":"nameless","deviceName":"  ","platform":"Windows"},
        {"deviceId":"empty","deviceName":null,"platform":""}
    ]},"error":null}
    """;
var clock = new TestClock();
int calls = 0;
var queryReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var catalog = new UuDeviceCatalog(async token =>
{
    Interlocked.Increment(ref calls);
    await queryReady.Task.WaitAsync(token);
    return (0, calls == 1 ? response : response.Replace("同名电脑", "已更新"));
}, clock);
var desktop = catalog.LookupAsync("desktop-sn", default);
var laptop = catalog.LookupAsync("laptop-sn", default);
queryReady.SetResult();
await Task.WhenAll(desktop, laptop);
Check("concurrent requests share one CLI invocation", calls == 1);
Check("same names and offline status do not affect exact ID lookup",
    desktop.Result is { Name: "同名电脑", Platform: "Windows" } && laptop.Result?.Platform == "macOS");
Check("unknown external, mobile, suffix and case variants stay unknown",
    await catalog.LookupAsync("external-sn", default) == null && await catalog.LookupAsync("mobile-qf", default) == null
    && await catalog.LookupAsync("sn", default) == null && await catalog.LookupAsync("Desktop-sn", default) == null);
Check("duplicate IDs are ambiguous", await catalog.LookupAsync("duplicate", default) == null);
Check("empty name does not displace a known name; platform can be independent",
    await catalog.LookupAsync("nameless", default) is { Name: null, Platform: "Windows" }
    && await catalog.LookupAsync("empty", default) == null);
clock.Advance(59);
Check("cached response retains its original observation time",
    await catalog.LookupAsync("desktop-sn", default) == desktop.Result && calls == 1);
clock.Advance(1);
var renamed = await catalog.LookupAsync("desktop-sn", default);
Check("one-minute refresh observes a renamed device", renamed?.Name == "已更新"
    && renamed.ObservedAt == clock.GetUtcNow() && calls == 2);

foreach (string failure in new[] { "106", "missing", "unauthenticated", "invalid-json", "timeout" })
{
    int attempts = 0;
    var retry = new UuDeviceCatalog(async token =>
    {
        if (Interlocked.Increment(ref attempts) > 1) return (0, response);
        switch (failure)
        {
            case "106": return (106, "");
            case "missing": throw new FileNotFoundException();
            case "unauthenticated": return (0, """{"success":false,"error":{"code":106}}""");
            case "invalid-json": return (0, "unsupported");
            default: await Task.Delay(Timeout.Infinite, token); return (0, response);
        }
    }, clock, TimeSpan.FromMilliseconds(200));
    var first = await retry.LookupAsync("desktop-sn", default);
    clock.Advance(119);
    var second = await retry.LookupAsync("desktop-sn", default);
    Check($"{failure} returns unknown with backoff", first == null && second == null && attempts == 1);
    clock.Advance(1);
    Check($"{failure} recovers on retry", await retry.LookupAsync("desktop-sn", default) != null && attempts == 2);
}

Check("other signed Windows executables are rejected",
    !UuDeviceCatalog.IsTrustedBinary(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "cmd.exe"));
Check("unsigned test assembly is rejected", !UuDeviceCatalog.IsTrustedBinary(typeof(TestClock).Assembly.Location, "uuyc-cli.exe"));
// 可选参数仅用于验签，不启动 CLI，也不访问账号。
if (args is [var path])
{
    Check("CLI discovered beside a trusted running UU executable",
        string.Equals(UuDeviceCatalog.FindCli(), path, StringComparison.OrdinalIgnoreCase));
    using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    Check("installed NetEase CLI signature and original filename", UuDeviceCatalog.IsTrustedBinary(path, "uuyc-cli.exe"));
}

Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
return failed == 0 ? 0 : 1;

sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
}
