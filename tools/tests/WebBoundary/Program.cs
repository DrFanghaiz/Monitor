using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Monitor.App.Api;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.Security;
using Monitor.App.Models;
using Monitor.App.Repositories;
using Monitor.App.Services;
using Monitor.App.Ui;
using WebBoundary;

var passed = 0;
var failed = 0;
var skipped = 0;
void Check(string name, bool ok)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
}

var csv = CsvExport.Build(["项目", "记录"], [["  =1+1", "a,\"b\""]]);
Check("CSV quotes delimiters and neutralizes spreadsheet formulas",
    csv == "\"项目\",\"记录\"\r\n\"'  =1+1\",\"a,\"\"b\"\"\"\r\n");
var monitorHook = new MonitorWebhook(new AppSettings(), () => new());
var csvFixture = Directory.CreateTempSubdirectory("sentinel-csv-authorization-");
try
{
    var path = Path.Combine(csvFixture.FullName, "export.csv");
    bool read = false;
    var saved = await CsvExport.WriteAuthorizedAsync(path, ["记录"], () => { read = true; return []; }, () => false);
    Check("CSV export skips reading and writing after the save dialog loses authorization", !saved && !read && !File.Exists(path));
    var authorized = true;
    saved = await CsvExport.WriteAuthorizedAsync(path, ["记录"], () => { authorized = false; return []; }, () => authorized);
    Check("CSV export skips a write if the administrator locks during data collection", !saved && !File.Exists(path));
    saved = await CsvExport.WriteAuthorizedAsync(path, ["记录"], () => [["Sentinel"]], () => true);
    Check("CSV export reports success only after writing the file",
        saved && File.ReadAllText(path) == "\"记录\"\r\n\"Sentinel\"\r\n");
}
finally { csvFixture.Delete(recursive: true); }
var observation = new AppStatus
{
    RemoteControl = new() { Status = "idle", SampledAtTick = 10 },
    Compute = new() { Status = "idle", SampledAtTick = 10 }
};
Check("notification URL requires an HTTPS hostname and no embedded credentials",
    MonitorWebhook.TryAddress("https://receiver.example.com/path?key=fixture", out _)
    && !MonitorWebhook.TryAddress("http://receiver.example.com/path", out _)
    && !MonitorWebhook.TryAddress("https://user:pass@receiver.example.com/path", out _)
    && !MonitorWebhook.TryAddress("https://127.0.0.1/path", out _)
    && !MonitorWebhook.TryAddress("https://localhost./path", out _));
var webhookTest = await MonitorWebhook.SendTestAsync(new Uri("http://127.0.0.1/webhook"));
Check("test notification rejects disallowed addresses before connecting",
    !webhookTest.Ok && webhookTest.Message == "请输入带完整域名的 HTTPS 接收地址。");
Check("notifications suppress initial idle and report a conflict once",
    monitorHook.Observe(observation) == null
    && monitorHook.Observe(new AppStatus { RemoteControl = new() { Status = "occupied", IsRemote = true, Conflict = true } }) == "remote_conflict"
    && monitorHook.Observe(new AppStatus { RemoteControl = new() { Status = "stale" } }) == null
    && monitorHook.Observe(new AppStatus { RemoteControl = new() { Status = "occupied", IsRemote = true, Conflict = true } }) == null);
var firstIdle = monitorHook.Observe(observation);
var repeatedIdle = monitorHook.Observe(observation);
observation.RemoteControl.SampledAtTick = 20;
var onlyRemoteNew = monitorHook.Observe(observation);
observation.Compute.SampledAtTick = 21;
Check("recovery notification requires new idle samples from both monitors",
    firstIdle == null && repeatedIdle == null && onlyRemoteNew == null
    && monitorHook.Observe(observation) == "available_again" && monitorHook.Observe(observation) == null);

var incident = IncidentTimeline.ReadSentinelLine("2026-12-04 20:50:00 | Warning | WebView2 console process failed (PRIVATE_PATH)");
Check("timeline exports the event category without raw log data",
    incident?.Detail == "桌面界面进程异常" && !new IncidentTimeline([incident!], []).ExportText().Contains("PRIVATE_PATH"));
var firstCheck = IncidentTimeline.ReadSentinelLine("2026-12-04 20:50:00 | Information | Public tunnel health verified: previousState=starting");
var outage = IncidentTimeline.ReadSentinelLine("2026-12-04 20:51:00 | Warning | Public tunnel health lost: previousState=connected");
var recoveryIncident = IncidentTimeline.ReadSentinelLine("2026-12-04 20:52:00 | Information | Public tunnel health recovered: previousState=error PRIVATE_VALUE");
Check("timeline distinguishes first verification and failure from recovery",
    firstCheck?.Detail == "公网隧道健康检查通过" && outage?.Detail == "公网隧道健康检查失败"
    && recoveryIncident?.Detail == IncidentTimeline.TunnelRecovered);
Check("recovery timeline never exports raw probe details", recoveryIncident != null
    && !new IncidentTimeline([recoveryIncident], []).ExportText().Contains("PRIVATE_VALUE"));
Check("invalid Windows event XML is skipped without stopping the timeline",
    IncidentTimeline.DescribeWindows(1000, "<Event><broken>") == null);
var bootIncident = IncidentTimeline.ReadSentinelLine("2026-12-04 20:50:00 | Warning | Unattended status retry (PRIVATE_VALUE)", boot: true);
Check("boot service events use fixed redacted summaries",
    bootIncident is { Source: "开机状态服务", Detail: "开机状态服务异常，等待重试" });
Check("shutdown transition never attributes the event to Sentinel",
    IncidentTimeline.DescribeWindows(109, "<Event/>")?.Contains("发起方未确认") == true);
Check("Windows event 1074 keeps the executable name without a private path or user",
    IncidentTimeline.DescribeWindows(1074, """
        <Event><EventData><Data Name="param1">C:\private\winlogon.exe (SERVER)</Data><Data Name="param7">PRIVATE_NAME</Data></EventData></Event>
        """) == "Windows 收到关机或重启请求，事件记录进程为 winlogon.exe");
Check("timeline excludes other applications' crash events",
    IncidentTimeline.DescribeWindows(1000, "<Event><Data>other.exe</Data></Event>") == null
    && IncidentTimeline.DescribeWindows(1000, "<Event><Data>Sentinel.App.exe</Data></Event>") != null);
var atomicFixture = Directory.CreateTempSubdirectory("sentinel-config-");
try
{
    var targetConfig = Path.Combine(atomicFixture.FullName, "config.json");
    var config = new AppSettings { MemberRoster = ["fixture"] };
    await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => config.SaveTo(targetConfig))));
    using var saved = JsonDocument.Parse(File.ReadAllText(targetConfig));
    Check("concurrent saves produce complete JSON and leave no temporary files",
        saved.RootElement.GetProperty("MemberRoster")[0].GetString() == "fixture" && atomicFixture.GetFiles().Length == 1);
    using var locked = new FileStream(targetConfig, FileMode.Open, FileAccess.Read, FileShare.Read);
    config.MemberRoster = ["changed"];
    try
    {
        config.SaveTo(targetConfig);
        Check("a failed replacement preserves the old configuration", false);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Check("a failed replacement preserves the old configuration",
            File.ReadAllText(targetConfig).Contains("fixture") && atomicFixture.GetFiles().Length == 1);
    }
}
finally
{
    atomicFixture.Delete(recursive: true);
}

static TunnelService MakeTunnel(AppSettings settings)
{
    var web = new WebServerInfo();
    web.MarkStarted(settings.WebServerPort);
    return new TunnelService(settings, web);
}

var password = "isolated-boundary-test-password";
var hash = PasswordManager.HashPassword(password);
var longRunning = PublicComputeProcessView.From(new JobProcessInfo
{
    Name = "python", StartTime = DateTime.Now.AddHours(-26).ToString("yyyy-MM-dd HH:mm:ss"), ElapsedSeconds = 90061
});
var unreadableStart = PublicComputeProcessView.From(new JobProcessInfo { Name = "python", StartTime = null });
var futureStart = PublicComputeProcessView.From(new JobProcessInfo
    { Name = "python", StartTime = DateTime.Now.AddMinutes(10).ToString("yyyy-MM-dd HH:mm:ss") });
Check("public process runtime retains hours beyond a day", longRunning.ElapsedSeconds == 90061
    && TimeFormat.FormatDuration(longRunning.ElapsedSeconds.Value) == "25:01:01");
Check("missing or future process start is not presented as zero runtime",
    unreadableStart.ElapsedSeconds == null && futureStart.ElapsedSeconds == null && futureStart.StartTime == null);
var candidateOwner = PublicComputeProcessView.From(new JobProcessInfo { Name = "python", OwnerName = "Bob", OwnerStatus = "candidate" }, true);
var addressOwner = PublicComputeProcessView.From(new JobProcessInfo { Name = "python", OwnerName = "192.0.2.1", OwnerStatus = "confirmed" }, true);
Check("public process candidate omits unconfirmed name", candidateOwner.OwnerName == null && candidateOwner.OwnerStatus == "unknown");
Check("public process owner does not expose a network address", addressOwner.OwnerName == null && addressOwner.OwnerStatus == "unknown");

Directory.CreateDirectory(AppPaths.DataDirectory);
const string oldCloudflareSecret = "legacy-cloudflare-fixture-secret";
const string oldNgrokSecret = "legacy-ngrok-fixture-secret";
File.WriteAllText(AppPaths.ConfigPath, JsonSerializer.Serialize(new
    { CloudflareTunnelToken = oldCloudflareSecret, TunnelNgrokAuthToken = oldNgrokSecret, WebServerPassword = "123456" }));
var migrated = AppSettings.Load();
var migratedJson = File.ReadAllText(AppPaths.ConfigPath);
Check("legacy tokens migrate to current-user encrypted storage and remain readable",
    !migratedJson.Contains(oldCloudflareSecret) && !migratedJson.Contains(oldNgrokSecret)
    && migrated.CloudflareTunnelToken == oldCloudflareSecret && migrated.TunnelNgrokAuthToken == oldNgrokSecret
    && migrated.StoredCloudflareToken.StartsWith("dpapi-user:") && migrated.StoredNgrokToken.StartsWith("dpapi-user:"));
Check("legacy configuration receives a persistent installation identity",
    !string.IsNullOrWhiteSpace(migrated.InstallationId) && AppSettings.Load().InstallationId == migrated.InstallationId);
Check("legacy default web password is removed and cannot authenticate",
    new AppSettings().WebServerPassword == "" && migrated.WebServerPassword == ""
    && migrated.WebServerPasswordHash == "" && !PasswordManager.CheckWebPassword(migrated, "123456")
    && !migratedJson.Contains("\"WebServerPassword\": \"123456\"")
    && new WebAccessService(migrated).Authenticate("123456", "127.0.0.1") == null);
const string legacyCustomWeb = "legacy-web-fixture-pass";
File.WriteAllText(AppPaths.ConfigPath, JsonSerializer.Serialize(new
    { migrated.InstallationId, WebServerPassword = legacyCustomWeb, AdminPasswordHash = hash }));
var customSettings = AppSettings.Load();
var customAuth = new WebAccessService(customSettings);
Check("legacy custom web password is migrated but administrator login still uses only the admin password",
    customSettings.WebServerPassword == "" && PasswordManager.CheckWebPassword(customSettings, legacyCustomWeb)
    && customAuth.Authenticate(legacyCustomWeb, "127.0.0.1") == null
    && customAuth.Authenticate(password, "127.0.0.1") != null);
File.Delete(AppPaths.ConfigPath);

var notStartedWeb = new WebServerInfo();
var waitingSettings = new AppSettings { TunnelEnabled = true, AdminPasswordHash = hash,
    TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location };
using (var waiting = new TunnelService(waitingSettings, notStartedWeb))
{
    var starts = ForbiddenProcess.Starts;
    await waiting.StartAsync(CancellationToken.None);
    Check("tunnel does not start before the local web host is ready", ForbiddenProcess.Starts == starts);
    ForbiddenProcess.NextOutput = "";
    notStartedWeb.MarkStarted(waitingSettings.WebServerPort);
    for (var i = 0; i < 100 && ForbiddenProcess.Starts == starts; i++) await Task.Delay(10);
    Check("tunnel starts after local web readiness", ForbiddenProcess.Starts == starts + 1);
    await waiting.StartAsync(CancellationToken.None);
    Check("restoring web readiness cannot start a second connector while one is active", ForbiddenProcess.Starts == starts + 1);
    await waiting.StopAsync(CancellationToken.None);
}
var failedWeb = new WebServerInfo();
failedWeb.MarkStopped("端口被占用");
using (var blocked = new TunnelService(waitingSettings, failedWeb))
{
    var starts = ForbiddenProcess.Starts;
    await blocked.StartAsync(CancellationToken.None);
    Check("failed local bind prevents tunnel process startup", ForbiddenProcess.Starts == starts
        && blocked.GetStatus().Error == "端口被占用");
    failedWeb.ResetForStartup();
    failedWeb.MarkStarted(waitingSettings.WebServerPort);
    await blocked.StartAsync(CancellationToken.None);
    for (var i = 0; i < 100 && ForbiddenProcess.Starts == starts; i++) await Task.Delay(10);
    Check("same-port web recovery can start the already configured publication", ForbiddenProcess.Starts == starts + 1);
    await blocked.StopAsync(CancellationToken.None);
}
var stoppingWeb = new WebServerInfo();
stoppingWeb.MarkStarted(waitingSettings.WebServerPort);
using (var running = new TunnelService(waitingSettings, stoppingWeb))
{
    ForbiddenProcess.NextOutput = "";
    ForbiddenProcess.KeepNextRunning = true;
    var kills = ForbiddenProcess.Kills;
    await running.StartAsync(CancellationToken.None);
    Check("fixture tunnel runs while local web service is available", running.IsRunning);
    stoppingWeb.MarkStopped("Web 服务已停止");
    for (var i = 0; i < 100 && running.IsRunning; i++) await Task.Delay(10);
    Check("stopping local web service terminates its owned tunnel process", ForbiddenProcess.Kills == kills + 1
        && !running.IsRunning && running.GetStatus().Error == "Web 服务已停止");
    await running.StopAsync(CancellationToken.None);
}
using (var retry = MakeTunnel(waitingSettings))
{
    ForbiddenProcess.Responses.Enqueue(("", 0));
    ForbiddenProcess.Responses.Enqueue(("", 0));
    var starts = ForbiddenProcess.Starts;
    await retry.StartAsync(CancellationToken.None);
    for (var i = 0; i < 350 && ForbiddenProcess.Starts < starts + 2; i++) await Task.Delay(10);
    Check("unexpected tunnel process exit triggers a bounded retry", ForbiddenProcess.Starts == starts + 2);
    await retry.StopAsync(CancellationToken.None);
}
using (var boundedRetry = MakeTunnel(waitingSettings))
{
    for (var i = 0; i < 4; i++) ForbiddenProcess.Responses.Enqueue(("", 0));
    var starts = ForbiddenProcess.Starts;
    await boundedRetry.StartAsync(CancellationToken.None);
    for (var i = 0; i < 1800 && ForbiddenProcess.Starts < starts + 4; i++) await Task.Delay(10);
    await Task.Delay(100);
    Check("repeated tunnel exits stop after four attempts and retain an error",
        ForbiddenProcess.Starts == starts + 4 && !boundedRetry.IsRunning && !string.IsNullOrEmpty(boundedRetry.GetStatus().Error));
    await boundedRetry.StopAsync(CancellationToken.None);
}

using (var one = MakeTunnel(new AppSettings { InstallationId = "fixture-one" }))
using (var two = MakeTunnel(new AppSettings { InstallationId = "fixture-two" }))
{
    var method = typeof(TunnelService).GetMethod("GetDeviceTunnelName", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
    var firstName = (string)method.Invoke(one, null)!;
    var secondName = (string)method.Invoke(two, null)!;
    Check("new installations derive separate stable tunnel names", firstName.StartsWith("sentinel-")
        && firstName != secondName && firstName == (string)method.Invoke(one, null)!);
}
using (var collision = MakeTunnel(new AppSettings { InstallationId = "collision-fixture", AdminPasswordHash = hash,
    TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    var method = typeof(TunnelService).GetMethod("GetDeviceTunnelName", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
    var name = (string)method.Invoke(collision, null)!;
    ForbiddenProcess.NextOutput = $"00000000-0000-0000-0000-000000000009 {name} 2026-01-01";
    var starts = ForbiddenProcess.Starts;
    var result = await collision.ConfigureCloudflareNamedTunnelAsync("fixture.example.com");
    Check("unowned same-name tunnel is not silently reused", !result.Success
        && result.Message.Contains("未自动复用") && ForbiddenProcess.Starts == starts + 1);
}
foreach (var mode in new[] { "cloudflared", "ngrok" })
{
    foreach (var (webEnabled, passwordSet) in new[] { (true, false), (false, true), (false, false) })
    {
        var settings = new AppSettings { TunnelEnabled = true, TunnelMode = mode,
            WebServerEnabled = webEnabled, AdminPasswordHash = passwordSet ? hash : "" };
        using var tunnel = MakeTunnel(settings);
        var enumerations = ForbiddenProcess.Enumerations;
        var starts = ForbiddenProcess.Starts;
        await tunnel.StartAsync(CancellationToken.None);
        Check($"{mode} startup rejects web={webEnabled}, password={passwordSet} before processes",
            !tunnel.IsRunning && !string.IsNullOrEmpty(tunnel.GetStatus().Error)
            && ForbiddenProcess.Enumerations == enumerations && ForbiddenProcess.Starts == starts);
        var result = await tunnel.ConfigureCloudflareNamedTunnelAsync("monitor.example.com");
        Check($"configuration rejects web={webEnabled}, password={passwordSet} before side effects ({mode})",
            !result.Success && result.Message.Contains(webEnabled ? "管理员密码" : "Web 服务")
            && ForbiddenProcess.Enumerations == enumerations && ForbiddenProcess.Starts == starts
            && settings.CloudflareTunnelId == "" && settings.CloudflareHostname == ""
            && !File.Exists(AppPaths.ConfigPath));
    }

    using var allowed = MakeTunnel(new AppSettings { TunnelEnabled = true, TunnelMode = mode,
        WebServerEnabled = true, AdminPasswordHash = hash,
        TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location,
        TunnelNgrokPath = typeof(ForbiddenProcess).Assembly.Location });
    var before = ForbiddenProcess.Enumerations;
    var startsBefore = ForbiddenProcess.Starts;
    await allowed.StartAsync(CancellationToken.None);
    Check($"{mode} configured startup reaches process boundary without enumerating foreign processes",
        ForbiddenProcess.Enumerations == before && ForbiddenProcess.Starts == startsBefore + 1);
    Check($"{mode} startup retains its origin arguments", ForbiddenProcess.LastStart!.Arguments == (mode == "cloudflared"
        ? "tunnel --url http://127.0.0.1:8080 --no-autoupdate"
        : "http 8080 --log=stdout --log-format=json"));
}
using (var ngrokWithToken = MakeTunnel(new AppSettings { TunnelEnabled = true, TunnelMode = "ngrok",
    AdminPasswordHash = hash, TunnelNgrokAuthToken = "fixture-ngrok-token",
    TunnelNgrokPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    ForbiddenProcess.NextOutput = "";
    await ngrokWithToken.StartAsync(CancellationToken.None);
    Check("ngrok credentials are supplied without appearing in process arguments",
        !ForbiddenProcess.LastStart!.Arguments.Contains("fixture-ngrok-token")
        && ForbiddenProcess.LastStart.Environment["NGROK_AUTHTOKEN"] == "fixture-ngrok-token");
    await ngrokWithToken.StopAsync(CancellationToken.None);
}
using (var changingNgrok = MakeTunnel(new AppSettings { TunnelEnabled = true, TunnelMode = "ngrok",
    AdminPasswordHash = hash, TunnelNgrokPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    ForbiddenProcess.NextOutput = "{\"url\":\"http://127.0.0.1:1\"}\n{\"url\":\"http://127.0.0.1:2\"}";
    await changingNgrok.StartAsync(CancellationToken.None);
    for (var i = 0; i < 100 && changingNgrok.IsRunning; i++) await Task.Delay(10);
    Check("ngrok address changes replace the previous health check",
        changingNgrok.GetStatus().ConfiguredUrl == "http://127.0.0.1:2");
    await changingNgrok.StopAsync(CancellationToken.None);
}

using (var loginTunnel = MakeTunnel(new AppSettings { TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    ForbiddenProcess.NextOutput = "You have an existing certificate at a private path which login would overwrite.";
    var result = await loginTunnel.StartCloudflareLoginAsync();
    Check("existing certificate is described as existing, not newly authorized", result.Success
        && result.Message.Contains("已有") && result.Message.Contains("未重新打开浏览器"));
}
using (var loginWithUrl = MakeTunnel(new AppSettings { TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    ForbiddenProcess.NextOutput = "Please visit:\nhttps://dash.cloudflare.com/argotunnel?callback=test\n";
    var captured = "";
    var result = await loginWithUrl.StartCloudflareLoginAsync(progress: new InlineProgress<string>(url => captured = url));
    Check("authorization URL is made available to the interface", result.Success
        && captured == "https://dash.cloudflare.com/argotunnel?callback=test");
}
using (var failedLookup = MakeTunnel(new AppSettings { AdminPasswordHash = hash,
    TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    ForbiddenProcess.NextOutput = "authorization failed";
    ForbiddenProcess.NextExitCode = 1;
    var starts = ForbiddenProcess.Starts;
    var result = await failedLookup.ConfigureCloudflareNamedTunnelAsync("monitor.example.com");
    Check("failed tunnel lookup reports the error and never attempts creation", !result.Success
        && result.Message.Contains("查询") && result.Message.Contains("authorization failed")
        && ForbiddenProcess.Starts == starts + 1);
    ForbiddenProcess.NextExitCode = 0;
}
using (var conflict = MakeTunnel(new AppSettings { AdminPasswordHash = hash,
    CloudflareTunnelName = "monitor", CloudflareTunnelId = "00000000-0000-0000-0000-000000000001",
    TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    var id = "00000000-0000-0000-0000-000000000001";
    var credential = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { a = "account", t = id, s = "secret" }));
    ForbiddenProcess.Responses.Enqueue(($"{id} monitor 2026-01-01", 0));
    ForbiddenProcess.Responses.Enqueue((credential, 0));
    ForbiddenProcess.Responses.Enqueue(("An A, AAAA or CNAME record already exists with that host", 1));
    var steps = new List<string>();
    var result = await conflict.ConfigureCloudflareNamedTunnelAsync("monitor.example.com", progress: new InlineProgress<string>(steps.Add));
    Check("existing unrelated DNS record is reported instead of claiming a successful binding", !result.Success
        && result.Message.Contains("绑定域名失败") && !File.Exists(AppPaths.ConfigPath));
    Check("fixed-domain setup reports the actual query, credential and DNS steps", steps.SequenceEqual(
        new[] { "正在查询 Cloudflare 隧道…", "正在获取隧道凭据…", "正在绑定域名…" }));
}
using (var quick = MakeTunnel(new AppSettings { AdminPasswordHash = hash,
    CloudflareHostname = "monitor.example.com", CloudflareTunnelName = "saved-name", CloudflareTunnelId = "saved-id",
    CloudflareTunnelToken = "saved-token", TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    var result = await quick.StartQuickTunnelAsync();
    var saved = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.ConfigPath))!;
    Check("quick tunnel persists its mode and retains fixed configuration", result.Success && saved.CloudflareUseQuickTunnel
        && saved.CloudflareHostname == "monitor.example.com" && saved.CloudflareTunnelName == "saved-name"
        && saved.CloudflareTunnelId == "saved-id" && saved.CloudflareTunnelToken == "saved-token");
    Check("quick tunnel uses random-address command despite saved fixed hostname",
        ForbiddenProcess.LastStart!.Arguments == "tunnel --url http://127.0.0.1:8080 --no-autoupdate");
    File.Delete(AppPaths.ConfigPath);
}
using (var exited = MakeTunnel(new AppSettings { TunnelEnabled = true, AdminPasswordHash = hash,
    TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    const string diagnostic = "ERR cloudflared authorization failed";
    ForbiddenProcess.NextOutput = diagnostic;
    await exited.StartAsync(CancellationToken.None);
    var stopped = exited.GetStatus();
    Check("unexpected cloudflared exit remains an error with the process diagnostic preserved", !exited.IsRunning
        && stopped is { HealthState: "error", FailureCategory: "process_exited", Error: { } exitError }
        && exitError.Contains("已退出") && exitError.Contains(diagnostic));
    Check("process-exit diagnostics retain actionable authorization guidance",
        TunnelDiagnostics.Describe(stopped, new AppSettings(), false).SuggestedAction == TunnelDiagnosticAction.Authorize);
}
using (var forbiddenQuick = MakeTunnel(new AppSettings { WebServerEnabled = false }))
{
    var starts = ForbiddenProcess.Starts;
    var result = await forbiddenQuick.StartQuickTunnelAsync();
    Check("quick tunnel enforces publication security gates before saving or starting", !result.Success
        && result.Message.Contains("Web 服务") && ForbiddenProcess.Starts == starts && !File.Exists(AppPaths.ConfigPath));
}

async Task FeedTunnelLog(TunnelService tunnel, string log)
{
    var readOutput = typeof(TunnelService).GetMethod("ReadCloudflaredOutputAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
    using var reader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(log + "\n")));
    await (Task)readOutput.Invoke(tunnel, [reader, new Regex("$^"), CancellationToken.None])!;
}

using (var tunnel = MakeTunnel(new AppSettings()))
{
    await FeedTunnelLog(tunnel, "2026-11-05 INF Initial protocol quic");
    Check("initial protocol is visible before edge registration", tunnel.GetStatus().ActiveProtocol == "quic");
    const string registration = "2026-11-05 INF Registered tunnel connection connIndex=0 protocol=http2";
    await FeedTunnelLog(tunnel, registration);
    await FeedTunnelLog(tunnel, registration);
    Check("duplicate registration counts one active HTTP/2 channel",
        tunnel.GetStatus().ActiveConnections == 1 && tunnel.GetStatus().ActiveProtocol == "http2");
    const string connectionError = "2026-11-05 ERR connIndex=2 error=connection_failed";
    await FeedTunnelLog(tunnel, connectionError);
    Check("a single channel error remains a warning while another channel is active",
        tunnel.GetStatus().ActiveConnections == 1 && tunnel.GetStatus().Warning == connectionError
        && tunnel.GetStatus().Error == null);
    await FeedTunnelLog(tunnel, "2026-11-05 INF Unregistered tunnel connection connIndex=0");
    Check("unregistration removes the active channel", tunnel.GetStatus().ActiveConnections == 0);
    await FeedTunnelLog(tunnel, connectionError);
    Check("a channel error with no registered edges remains diagnostic pending a health result",
        tunnel.GetStatus() is { ActiveConnections: 0, Error: null, Warning: connectionError });
    await tunnel.StopAsync(CancellationToken.None);
    Check("stop clears error, warning and active protocol",
        tunnel.GetStatus().Error == null && tunnel.GetStatus().Warning == null && tunnel.GetStatus().ActiveProtocol == null);

    const string warning = "2026-11-05T11:26:30Z WRN Connection terminated error=\"failed to dial to edge with quic: timeout\" connIndex=3";
    await FeedTunnelLog(tunnel, warning);
    Check("QUIC warning is retained separately without becoming a connection error",
        tunnel.GetStatus().Warning == warning && tunnel.GetStatus().Error == null);
    const string error = "2026-11-05T11:26:31Z ERR cloudflared connection failed";
    await FeedTunnelLog(tunnel, error);
    Check("an unscoped cloudflared error is retained as a diagnostic",
        tunnel.GetStatus() is { Error: null, Warning: error });
}

var tunnelConfigPath = Path.Combine(AppPaths.DataDirectory, "cloudflared", "config.yml");
var tunnelId = "00000000-0000-0000-0000-000000000001";
var validTunnelToken = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
    { a = new string('0', 32), t = tunnelId, s = Convert.ToBase64String(new byte[32]) }));
var extractToken = typeof(TunnelService).GetMethod("ExtractTunnelToken", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
string ExtractToken(string output, string id) => (string)extractToken.Invoke(null, [output, id])!;
foreach (var accountLength in new[] { 32, 33, 34 })
{
    var sample = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
        "{\"a\":\"" + new string('0', accountLength) + "\",\"t\":\"" + tunnelId + "\",\"s\":\"" + Convert.ToBase64String(new byte[32]) + "\"}"));
    var extracted = ExtractToken("2026-11-05 INF Token response follows\r\n" + sample + "\r\n", tunnelId);
    Check($"native-format token preserves all padding (accountLength={accountLength})", extracted == sample
        && System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(extracted)).Contains(tunnelId));
}
Check("token for a different tunnel is rejected", ExtractToken(validTunnelToken, Guid.NewGuid().ToString()) == "");
Check("truncated standard Base64 token is rejected", ExtractToken(validTunnelToken.TrimEnd('='), tunnelId) == "");
Check("JWT-shaped token is not accepted as a tunnel credential", ExtractToken(validTunnelToken + ".signature", tunnelId) == "");
Check("JSON without tunnel credentials is rejected", ExtractToken(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"t\":\"" + tunnelId + "\"}")), tunnelId) == "");
using (var invalid = MakeTunnel(new AppSettings { TunnelEnabled = true, WebServerEnabled = true,
    AdminPasswordHash = hash, CloudflareHostname = "monitor.example.com", CloudflareTunnelName = "boundary-test",
    CloudflareTunnelId = tunnelId, CloudflareTunnelToken = validTunnelToken.TrimEnd('='),
    TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    var starts = ForbiddenProcess.Starts;
    await invalid.StartAsync(CancellationToken.None);
    Check("invalid saved token fails before starting cloudflared", ForbiddenProcess.Starts == starts
        && invalid.GetStatus().Error!.Contains("凭据"));
}
using (var unavailable = MakeTunnel(new AppSettings { TunnelEnabled = true, WebServerEnabled = true,
    AdminPasswordHash = hash, CloudflareHostname = "fixture.example.com", CloudflareTunnelName = "boundary-test",
    CloudflareTunnelId = tunnelId, StoredCloudflareToken = "dpapi-user:AA==",
    TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location }))
{
    var starts = ForbiddenProcess.Starts;
    await unavailable.StartAsync(CancellationToken.None);
    Check("unreadable credentials fail with a clear error before process startup", ForbiddenProcess.Starts == starts
        && unavailable.GetStatus().Error!.Contains("无法解密"));
    ForbiddenProcess.NextOutput = "";
    var quickResult = await unavailable.StartQuickTunnelAsync();
    Check("unreadable saved fixed credentials do not prevent quick tunnel mode", quickResult.Success
        && ForbiddenProcess.Starts == starts + 1);
    await unavailable.StopAsync(CancellationToken.None);
    File.Delete(AppPaths.ConfigPath);
}
var localTunnelId = Guid.NewGuid().ToString();
var credentialsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    ".cloudflared", localTunnelId + ".json");
var credentialsDirectory = Path.GetDirectoryName(credentialsFile)!;
Directory.CreateDirectory(credentialsDirectory);
try
{
    using (File.Create(credentialsFile)) { }
    foreach (var tunnelToken in new[] { "", validTunnelToken })
    {
        if (File.Exists(tunnelConfigPath)) File.Delete(tunnelConfigPath);
        var configuredId = tunnelToken == "" ? localTunnelId : tunnelId;
        using var configured = MakeTunnel(new AppSettings { TunnelEnabled = true,
            WebServerEnabled = true, AdminPasswordHash = hash,
            TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location,
            CloudflareTunnelName = "boundary-test", CloudflareTunnelId = configuredId,
            CloudflareHostname = "127.0.0.1", WebServerPort = 18080,
            CloudflareTunnelToken = tunnelToken });
        ForbiddenProcess.NextOutput = "";
        ForbiddenProcess.KeepNextRunning = true;
        var before = ForbiddenProcess.Enumerations;
        var startsBefore = ForbiddenProcess.Starts;
        await configured.StartAsync(CancellationToken.None);
        var config = File.ReadAllText(tunnelConfigPath);
        Check($"existing named tunnel rebuilds private YAML before startup (token={tunnelToken != ""})",
            ForbiddenProcess.Enumerations == before && ForbiddenProcess.Starts == startsBefore + 1
            && config.Contains($"tunnel: {configuredId}") && config.Contains("hostname: 127.0.0.1")
            && config.Contains("service: http://127.0.0.1:18080") && config.Contains("service: http_status:404")
            && !config.Contains("protocol:"));
        Check($"named tunnel explicitly selects private YAML (token={tunnelToken != ""})",
            ForbiddenProcess.LastStart!.Arguments == $"tunnel --config \"{tunnelConfigPath}\" run"
            + (tunnelToken == "" ? " boundary-test" : "")
            && (tunnelToken == "" || ForbiddenProcess.LastStart.Environment["TUNNEL_TOKEN"] == tunnelToken));
        Check($"named tunnel retains credential or token mode (token={tunnelToken != ""})",
            tunnelToken == "" ? config.Contains("credentials-file: '" + credentialsFile.Replace("'", "''") + "'")
                : !config.Contains("credentials-file:") && !config.Contains(tunnelToken));
        await configured.StopAsync(CancellationToken.None);
    }
}
finally { File.Delete(credentialsFile); }

var restartSettings = new AppSettings
{
    AdminPasswordHash = hash, CloudflareHostname = "fixture.example.com", CloudflareTunnelName = "boundary-test",
    CloudflareTunnelId = tunnelId, CloudflareTunnelToken = validTunnelToken,
    TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location
};
var restartingWeb = new WebServerInfo();
restartingWeb.MarkStarted(restartSettings.WebServerPort);
using (var restart = new TunnelService(restartSettings, restartingWeb))
{
    var starts = ForbiddenProcess.Starts;
    var isolateResult = await restart.ConfigureCloudflareNamedTunnelAsync(" FIXTURE.example.com ", isolate: true);
    Check("isolating the existing hostname is blocked before making any Cloudflare calls",
        !isolateResult.Success && isolateResult.Message.Contains("新子域名") && ForbiddenProcess.Starts == starts);

    ForbiddenProcess.NextOutput = "";
    ForbiddenProcess.KeepNextRunning = true;
    var result = await restart.RestartTunnelAsync("http2");
    var config = File.ReadAllText(tunnelConfigPath);
    Check("reconnecting a saved named tunnel starts only the connector without list or DNS calls",
        result.Success && result.Message == "正在重新连接公网隧道。" && ForbiddenProcess.Starts == starts + 1
        && ForbiddenProcess.LastStart!.Arguments == $"tunnel --config \"{tunnelConfigPath}\" run");
    Check("HTTP/2 reconnect saves the setting and writes protocol directly under tunnel id",
        JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.ConfigPath))!.CloudflareProtocol == "http2"
        && config.Replace("\r\n", "\n").StartsWith($"tunnel: {tunnelId}\nprotocol: http2\n", StringComparison.Ordinal));
    await restart.StopAsync(CancellationToken.None);

    restartSettings.WebServerPort = 18081;
    restartingWeb.ResetForStartup();
    restartingWeb.MarkStarted(restartSettings.WebServerPort);
    ForbiddenProcess.NextOutput = "";
    ForbiddenProcess.KeepNextRunning = true;
    await restart.StartAsync(CancellationToken.None);
    Check("a changed local port rebuilds the enabled named tunnel's origin without DNS calls",
        restartSettings.TunnelEnabled && ForbiddenProcess.Starts == starts + 2
        && File.ReadAllText(tunnelConfigPath).Contains("service: http://127.0.0.1:18081"));
    await restart.StopAsync(CancellationToken.None);
    restartSettings.WebServerPort = 8080;
    restartingWeb.MarkStarted(restartSettings.WebServerPort);

    restartSettings.CloudflareTunnelId = localTunnelId;
    restartSettings.CloudflareTunnelToken = "";
    var missing = await restart.RestartTunnelAsync();
    Check("reconnect reports missing local credentials without starting or retrying a process",
        !missing.Success && missing.Message.Contains("未找到本机隧道凭据") && ForbiddenProcess.Starts == starts + 2);
    Check("manual health check rejects a stopped tunnel", !await restart.CheckPublicHealthNowAsync());

    ForbiddenProcess.NextOutput = "";
    ForbiddenProcess.KeepNextRunning = true;
    var quick = await restart.StartQuickTunnelAsync();
    Check("HTTP/2 quick tunnel uses IPv4 origin and explicit protocol",
        quick.Success && ForbiddenProcess.LastStart!.Arguments == "tunnel --url http://127.0.0.1:8080 --no-autoupdate --protocol http2");
    await restart.StopAsync(CancellationToken.None);
    File.Delete(AppPaths.ConfigPath);
}

var diagnosticSettings = new AppSettings();
TunnelDiagnosticView Describe(TunnelStatus status) => TunnelDiagnostics.Describe(status, diagnosticSettings, false);
var edgeFailure = new TunnelStatus { Error = "ERR dial to quic port 7844: i/o timeout" };
Check("unreachable edge recommends switching to HTTP/2 with plain-language advice",
    Describe(edgeFailure) is { SuggestedAction: TunnelDiagnosticAction.SwitchHttp2AndReconnect } edge
    && !edge.Advice!.Contains("7844") && edge.TechnicalDetails.Contains("7844"));
diagnosticSettings.CloudflareProtocol = "http2";
Check("unreachable edge already using HTTP/2 offers a reconnect",
    Describe(edgeFailure).SuggestedAction == TunnelDiagnosticAction.Reconnect);
Check("connected edge with failed local probe recommends a re-check",
    Describe(new TunnelStatus { ActiveConnections = 1, HealthState = "tunnel_up_probe_failed", ProbeError = "公网检查超时" })
    is { StateKind: "warn", SuggestedAction: TunnelDiagnosticAction.ProbeNow });
Check("credential issues direct the user to authorization",
    Describe(new TunnelStatus { Error = "无法解密当前用户的隧道凭据" }).SuggestedAction == TunnelDiagnosticAction.Authorize);
Check("DNS conflict guidance offers correcting the record or choosing a new subdomain",
    Describe(new TunnelStatus { Error = "绑定域名失败: An A record already exists" })
    is { SuggestedAction: TunnelDiagnosticAction.Reconfigure } dns
    && dns.Advice!.Contains("尚未绑定的子域名") && !dns.Advice.Contains("already exists"));
Check("HTTP routing failures remain errors even with active channels",
    Describe(new TunnelStatus { ActiveConnections = 2, HealthState = "error", Error = "公网访问返回 HTTP 502" })
    is { StateKind: "err", SuggestedAction: TunnelDiagnosticAction.Reconfigure });

using (var disabled = MakeTunnel(new AppSettings { TunnelEnabled = false, AdminPasswordHash = hash }))
{
    var before = ForbiddenProcess.Enumerations;
    await disabled.StartAsync(CancellationToken.None);
    Check("disabled tunnel stays disabled", ForbiddenProcess.Enumerations == before && !disabled.IsRunning);
    var result = await disabled.ConfigureCloudflareNamedTunnelAsync("invalid-hostname");
    Check("first-time explicit configuration passes security gate without TunnelEnabled",
        !result.Success && result.Message.Contains("完整子域名"));
}
{
    var pendingWeb = new WebServerInfo();
    var cancelSettings = new AppSettings { WebServerEnabled = true, AdminPasswordHash = hash,
        TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location };
    using var cancelling = new TunnelService(cancelSettings, pendingWeb);
    var starts = ForbiddenProcess.Starts;
    var quickTask = cancelling.StartQuickTunnelAsync();
    for (var i = 0; i < 50 && !cancelling.GetStatus().Configuring; i++) await Task.Delay(10);
    var stopResult = await cancelling.DisableTunnelAsync();
    var configResult = await quickTask;
    Check("disabling tunnel cancels in-flight configuration without enabling tunnel or starting process",
        stopResult.Success && !configResult.Success && !cancelSettings.TunnelEnabled
        && !cancelling.GetStatus().Configuring && ForbiddenProcess.Starts == starts);
}
{
    if (File.Exists(AppPaths.ConfigPath)) File.Delete(AppPaths.ConfigPath);
    var pendingWeb = new WebServerInfo();
    var resetSettings = new AppSettings { WebServerEnabled = true, AdminPasswordHash = hash,
        TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location };
    using var shuttingDown = new TunnelService(resetSettings, pendingWeb);
    var starts = ForbiddenProcess.Starts;
    var quickTask = shuttingDown.StartQuickTunnelAsync();
    for (var i = 0; i < 50 && !shuttingDown.GetStatus().Configuring; i++) await Task.Delay(10);
    await shuttingDown.ShutdownAsync();
    var configResult = await quickTask;
    Check("shutdown cancels and awaits in-flight configuration without enabling tunnel or saving config",
        !configResult.Success && !resetSettings.TunnelEnabled && !File.Exists(AppPaths.ConfigPath)
        && !shuttingDown.GetStatus().Configuring && ForbiddenProcess.Starts == starts);
    var postShutdownQuick = await shuttingDown.StartQuickTunnelAsync();
    var postShutdownNamed = await shuttingDown.ConfigureCloudflareNamedTunnelAsync("monitor.example.com");
    resetSettings.TunnelEnabled = true;
    await shuttingDown.StartAsync(CancellationToken.None);
    Check("shutdown rejects subsequent tunnel configuration and startup calls",
        !postShutdownQuick.Success && !postShutdownNamed.Success && !shuttingDown.IsRunning
        && ForbiddenProcess.Starts == starts);
}

var cfg = new AppSettings { AdminPasswordHash = hash, MemberRoster = ["Fixture Alice", "Roster Only"] };
var auth = new WebAccessService(cfg);
var fixture = new AppStatus { ComputerStatus = "remote_controlled", Timestamp = "2026-11-09 16:30:52",
    LocalUse = new() { CurrentUser = "PRIVATE_LOCAL" },
    RemoteControl = new() { IsRemote = true, Status = "occupied", OperatorName = "PRIVATE_OPERATOR",
        PeerDeviceId = "PRIVATE_DEVICE", PeerDeviceName = "PRIVATE_PEER", PeerPlatform = "PRIVATE_PLATFORM",
        UuAccountSuffix = "PRIVATE_SUFFIX", RemoteType = "PRIVATE_TOOL",
        MatchedSignals = ["PRIVATE_SIGNAL"], SunloginAgentStatus = "path_unavailable",
        RunningTools = ["PRIVATE_TOOL"], ActiveToolCount = 1 },
    Compute = new() { IsBusy = true, Status = "busy", ProcessCount = 2, Attribution = "remote",
        AttributedOperator = "Compute User <script>", LocalUserName = "PRIVATE_LOCAL_COMPUTE",
        Processes = [new() { Pid = 91234, Name = "PUBLIC_TASK<script>", ScriptName = "optimize.py", CondaEnvironment = "research&lab", Editor = "  PyCharm  ",
            Project = "PRIVATE_PROJECT", StartTime = "2026-11-09 15:29:51",
            ElapsedSeconds = 3661, CpuPercent = 4.2, WorkingSetMb = 345,
            OwnerName = "Owner <script>", OwnerStatus = "confirmed" },
            new() { Pid = 91235, Name = "worker", StartTime = null }] },
    TodayRecords = [new() { UserName = "PRIVATE_HISTORY" }] };
var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
builder.Services.AddSingleton(cfg);
builder.Services.AddSingleton(auth);
builder.Services.AddSingleton(new StatusService(fixture));
builder.Services.AddSingleton(new WebServerInfo());
builder.Services.AddSingleton<TunnelService>();
builder.Services.AddSingleton<RemoteMonitorService>();
builder.Services.AddSingleton<ComputeMonitorService>();
builder.Services.AddSingleton<BackupService>();
var recentSessions = new List<RemoteSession> {
    new() { StartTime = "2026-11-07 13:00:00", IsActive = true, OperatorName = "ONLY_ACTIVE_HISTORY" },
    new() { Id = 41, StartTime = "2026-11-07 12:00:00", EndTime = "2026-11-07 12:01:00", DurationSeconds = 60,
        OperatorName = "Alice <script>", PeerDeviceName = "PRIVATE_PEER", RemoteType = "PRIVATE_TOOL" },
    new() { StartTime = "2026-11-06 23:59:00", EndTime = "2026-11-07 00:01:00", DurationSeconds = 120 }
};
builder.Services.AddSingleton<IRemoteSessionRepository>(new TestRemoteSessionRepository(recentSessions));
await using var app = builder.Build();
app.UseWebSecurityHeaders();
app.MapStatusEndpoints();
app.MapAuthEndpoints();
app.MapRemoteEndpoints();
app.MapDeviceAdmin();
app.MapSettingsEndpoints();
app.MapWebStatusPages();
app.MapGet("/__fixture/address", (Microsoft.AspNetCore.Http.HttpRequest request) =>
    Results.Text(Monitor.App.Infrastructure.Networking.ClientAddress.From(request,
        request.Query["trusted"] == "1" ? Environment.ProcessId : null, request.Query["mode"].ToString()) ?? ""));
await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
using var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(5) };

string? previousNonce = null;
foreach (var (route, status) in new[] { ("/", HttpStatusCode.OK), ("/status", HttpStatusCode.OK),
    ("/admin/devices", HttpStatusCode.OK), ("/api/status/public", HttpStatusCode.OK),
    ("/api/remote/sessions/public", HttpStatusCode.OK), ("/api/admin/devices/maintenance", HttpStatusCode.Unauthorized) })
{
    using var response = await client.GetAsync(route);
    string Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.Single() : "";
    var csp = Header("Content-Security-Policy");
    Check($"{route} returns {(int)status} with the security headers",
        response.StatusCode == status && Header("X-Content-Type-Options") == "nosniff"
        && Header("Referrer-Policy") == "strict-origin-when-cross-origin" && Header("X-Frame-Options") == "DENY"
        && new[] { "default-src 'self'", "frame-ancestors 'none'", "base-uri 'self'", "form-action 'self'", "connect-src 'self'" }.All(csp.Contains));
    if (route.StartsWith("/api/")) continue;
    var nonce = Regex.Match(csp, @"script-src 'nonce-([A-Za-z0-9+/=]+)'").Groups[1].Value;
    var html = await response.Content.ReadAsStringAsync();
    Check($"{route} authorizes its inline script and style with a fresh nonce",
        nonce.Length > 0 && nonce != previousNonce && csp.Contains($"style-src 'nonce-{nonce}'")
        && html.Contains($"<script nonce=\"{nonce}\">") && html.Contains($"<style nonce=\"{nonce}\">")
        && !csp.Contains("unsafe-inline"));
    previousNonce = nonce;
}

var anonymousRoutes = new[] { "/", "/status", "/api/status", "/api/status/public", "/api/remote/sessions/public" };
var privateValues = new[] { "PRIVATE_OPERATOR", "Compute User", "optimize.py", "research&amp;lab", "research&lab", "Alice &lt;script&gt;", "2026-11-07" };
foreach (var route in anonymousRoutes)
{
    using var response = await client.GetAsync(route);
    var body = await response.Content.ReadAsStringAsync();
    Check($"{route} omits operator, script, environment and history by default",
        response.IsSuccessStatusCode && privateValues.All(value => !body.Contains(value)));
}
using (var response = await client.GetAsync("/api/status/public"))
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var compute = json.RootElement.GetProperty("compute");
    Check("hidden computation details do not remove the count or simultaneous occupancy",
        json.RootElement.GetProperty("connection_state").GetString() == "remote_and_compute"
        && compute.GetProperty("process_count").GetInt32() == 2
        && compute.GetProperty("processes").GetArrayLength() == 0
        && !compute.GetProperty("show_system_usage").GetBoolean());
}
cfg.PublishComputeDetails = true;
cfg.PublishRemoteHistory = true;
using (var response = await client.GetAsync("/status"))
{
    var body = await response.Content.ReadAsStringAsync();
    Check("computation details and remote history can be public without revealing names",
        body.Contains("optimize.py") && body.Contains("2026-11-07") && body.Contains("姓名未公开")
        && !body.Contains("PRIVATE_OPERATOR") && !body.Contains("Alice &lt;script&gt;") && !body.Contains("Owner &lt;script&gt;"));
}
var previousOperator = fixture.RemoteControl.OperatorName;
fixture.RemoteControl.OperatorName = null;
cfg.PublicCoordinationUrl = "https://team.example.org/coordinate?source=sentinel&kind=remote";
using (var response = await client.GetAsync("/status"))
{
    var body = await response.Content.ReadAsStringAsync();
    Check("anonymous visitors can coordinate an unidentified remote session through the configured HTTPS link",
        body.Contains("已检测到远控，使用人未识别") && body.Contains("前往团队协调")
        && body.Contains("https://team.example.org/coordinate?source=sentinel&amp;kind=remote"));
}
Check("public coordination link rejects scripts and credentials",
    AppSettings.NormalizeCoordinationUrl("javascript:alert(1)") is null
    && AppSettings.NormalizeCoordinationUrl("https://test:password@team.example.org") is null);
cfg.PublicCoordinationUrl = "";
fixture.RemoteControl.OperatorName = previousOperator;
cfg.PublishOperatorNames = true;
cfg.PublishSystemUsage = true;

using (var icon = await client.GetAsync("/icons/pycharm.png"))
using (var unrelatedAsset = await client.GetAsync("/icons/app.js"))
{
    Check("status page serves only packaged editor icons from its icon route",
        icon.IsSuccessStatusCode && icon.Content.Headers.ContentType?.MediaType == "image/png"
        && icon.Headers.CacheControl?.MaxAge == TimeSpan.FromHours(1)
        && unrelatedAsset.StatusCode == HttpStatusCode.NotFound);
}

async Task<string> Address(string mode, bool trusted, string header, string value)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, $"/__fixture/address?mode={mode}&trusted={(trusted ? 1 : 0)}");
    request.Headers.TryAddWithoutValidation(header, value);
    using var response = await client.SendAsync(request);
    return await response.Content.ReadAsStringAsync();
}
Check("untrusted loopback clients cannot spoof Cloudflare source addresses",
    await Address("cloudflared", false, "CF-Connecting-IP", "203.0.113.9") == "127.0.0.1");
var forwarded = new Microsoft.AspNetCore.Http.DefaultHttpContext();
forwarded.Connection.RemoteIpAddress = IPAddress.Loopback;
forwarded.Request.Headers["CF-Connecting-IP"] = "203.0.113.9";
forwarded.Request.Headers["X-Forwarded-For"] = "198.51.100.2, 203.0.113.9";
Check("verified Cloudflare header parses the client address",
    Monitor.App.Infrastructure.Networking.ClientAddress.FromVerifiedForwarder(forwarded.Request, "cloudflared") == "203.0.113.9");
Check("verified ngrok header uses the last forwarded client address",
    Monitor.App.Infrastructure.Networking.ClientAddress.FromVerifiedForwarder(forwarded.Request, "ngrok") == "203.0.113.9");
var row = new Monitor.App.Infrastructure.Networking.ClientAddress.TcpRow
{
    State = 5, ProcessId = 42, LocalAddress = 0x0100007f, RemoteAddress = 0x0100007f,
    LocalPort = (uint)(((50001 & 0xff) << 8) | (50001 >> 8)),
    RemotePort = (uint)(((8080 & 0xff) << 8) | (8080 >> 8))
};
Check("proxy ownership matches established loopback rows including high ports",
    System.Runtime.InteropServices.Marshal.SizeOf<Monitor.App.Infrastructure.Networking.ClientAddress.TcpRow>() == 24
    && Monitor.App.Infrastructure.Networking.ClientAddress.MatchesOwnedConnection(row, IPAddress.Loopback, IPAddress.Loopback, 50001, 8080, 42)
    && !Monitor.App.Infrastructure.Networking.ClientAddress.MatchesOwnedConnection(row, IPAddress.Loopback, IPAddress.Loopback, 50001, 8080, 43)
    && !Monitor.App.Infrastructure.Networking.ClientAddress.MatchesOwnedConnection(row, IPAddress.Loopback, IPAddress.Loopback, 50000, 8080, 42)
    && !Monitor.App.Infrastructure.Networking.ClientAddress.MatchesOwnedConnection(row, IPAddress.Parse("127.0.0.2"), IPAddress.Loopback, 50001, 8080, 42));
if (NativeTcpProbe.AccessStatus() == 5)
{
    skipped += 2;
    Console.WriteLine("SKIP live proxy ownership checks: Windows denied TCP table access (error 5)");
}
else
{
    Check("verified proxy process supplies Cloudflare source address",
        await Address("cloudflared", true, "CF-Connecting-IP", "203.0.113.9") == "203.0.113.9");
    Check("verified ngrok process uses the last forwarded client address",
        await Address("ngrok", true, "X-Forwarded-For", "198.51.100.2, 203.0.113.9") == "203.0.113.9");
}

var identity = app.Services.GetRequiredService<RemoteMonitorService>();
async Task<HttpStatusCode> Register(string name, string registrationKey)
{
    using var response = await client.PostAsJsonAsync("/api/remote/operator/register", new
        { operator_name = name, registration_key = registrationKey, remember_device = true });
    return response.StatusCode;
}
PasswordManager.SetOperatorRegistrationKey(cfg, "fixture-registration-key");
Check("legacy registration code cannot write operator or bind device",
    await Register("Fixture Alice", "fixture-registration-key") == HttpStatusCode.Forbidden && identity.Name == "");
using (var denied = await client.PostAsJsonAsync("/api/remote/operator/register/members", new { registration_key = "fixture-registration-key" }))
    Check("legacy code cannot disclose roster", denied.StatusCode == HttpStatusCode.Forbidden);
using (var page = await client.GetAsync("/status"))
{
    var html = await page.Content.ReadAsStringAsync();
    Check("public page links to admin sign-in without offering self-registration",
        html.Contains("href=\"/admin/devices\"") && !html.Contains("id=\"regForm\"") && !html.Contains("Roster Only"));
}
using (var page = await client.GetAsync("/admin/devices"))
{
    var html = await page.Content.ReadAsStringAsync();
    Check("admin login shell does not disclose device IDs or roster",
        page.IsSuccessStatusCode && page.Headers.CacheControl?.NoStore == true && html.Contains("管理员密码")
        && !html.Contains("DEVICE_ADMIN_ONLY") && !html.Contains("Roster Only"));
    Check("admin topbar links to the root and shares public theme and palette keys",
        html.Contains("href=\"/\">返回状态页") && html.Contains("id=\"modeBtn\"")
        && html.Contains("id=\"paletteBtn\"") && html.Contains("sentinel-theme")
        && html.Contains("sentinel-palette"));
    Check("admin retains strict nonce policy with no inline style attributes",
        !Regex.IsMatch(html, """<[^<>]+\sstyle\s*=""", RegexOptions.IgnoreCase)
        && !html.Contains("onclick=\""));
    Check("admin supports inline confirmations and preserves scroll during edits",
        html.Contains("确认移除") && html.Contains("focus({ preventScroll: true })")
        && !Regex.IsMatch(html, @"\bconfirm\s*\(")
        && new[] { "pendingSection", "boundSection", "rosterSection", "historySection", "computeSection" }
            .All(id => html.Contains($"href=\"#{id}\"") && html.Contains($"id=\"{id}\"")));
    Check("admin devices script allows reviewing legacy bindings to the same member",
        html.Contains("selection?.device.note !== '登记时记住此设备'")
        && html.Contains("b.note !== '登记时记住此设备'"));
}
using (var denied = await client.GetAsync("/api/admin/devices/"))
    Check("device inventory requires administrator authentication", denied.StatusCode == HttpStatusCode.Unauthorized);
using (var denied = await client.PostAsJsonAsync("/api/admin/devices/", new { tool = "uuremote", id = "DEVICE_ADMIN_ONLY", member = "Roster Only" }))
    Check("binding writes require administrator authentication", denied.StatusCode == HttpStatusCode.Unauthorized && identity.Name == "");

var webIdentity = app.Services.GetRequiredService<WebServerInfo>();
var healthMethod = typeof(TunnelService).GetMethod("MonitorPublicHealthAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
async Task<bool> Probe(WebServerInfo info, bool shouldMatch)
{
    using var tunnel = new TunnelService(cfg, info);
    using var cts = new CancellationTokenSource();
    var task = (Task)healthMethod.Invoke(tunnel, [address, cts.Token])!;
    Check("cloudflared health waits for edge registration before probing",
        !tunnel.GetStatus().Probing && tunnel.GetStatus().LastHealthCheckAt == null);
    await FeedTunnelLog(tunnel, "INF Registered tunnel connection connIndex=0 protocol=http2");
    for (var i = 0; i < 200 && tunnel.GetStatus().LastHealthCheckAt == null; i++) await Task.Delay(10);
    var status = tunnel.GetStatus();
    var result = shouldMatch ? status.PublicReady : !status.PublicReady
        && status.ProbeError?.Contains("不是当前设备") == true;
    cts.Cancel();
    try { await task; } catch (OperationCanceledException) { }
    return result;
}
Check("public health accepts this exact Sentinel instance", await Probe(webIdentity, true));
Check("public health rejects a different Sentinel instance", await Probe(new WebServerInfo(), false));

var healthFixtureBuilder = WebApplication.CreateBuilder();
healthFixtureBuilder.Logging.ClearProviders();
healthFixtureBuilder.WebHost.UseUrls("http://127.0.0.1:0");
await using (var healthFixture = healthFixtureBuilder.Build())
{
    var healthMode = 0;
    var healthIdentity = new WebServerInfo();
    healthIdentity.MarkStarted(8080);
    healthFixture.MapGet("/api/public/health", async (Microsoft.AspNetCore.Http.HttpContext ctx) =>
    {
        switch (Volatile.Read(ref healthMode))
        {
            case 0: ctx.Response.Redirect("/foreign"); return;
            case 1: await Task.Delay(TimeSpan.FromSeconds(7), ctx.RequestAborted); break;
            case 3: ctx.Abort(); return;
            case 4: ctx.Response.StatusCode = 502; return;
        }
        await ctx.Response.WriteAsJsonAsync(new { instance_id = healthIdentity.InstanceId });
    });
    healthFixture.MapGet("/foreign", () => Results.Ok(new { message = "unrelated" }));
    await healthFixture.StartAsync();
    var fixtureAddress = healthFixture.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    var healthSettings = new AppSettings { TunnelEnabled = true, AdminPasswordHash = hash, CloudflareUseQuickTunnel = true,
        TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location };

    using (var tunnel = new TunnelService(healthSettings, healthIdentity))
    using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
    {
        ForbiddenProcess.NextOutput = "INF Registered tunnel connection connIndex=0 protocol=http2";
        ForbiddenProcess.KeepNextRunning = true;
        await tunnel.StartAsync(CancellationToken.None);
        for (int i = 0; i < 200 && (!tunnel.GetStatus().Running || tunnel.GetStatus().ActiveConnections == 0); i++)
            await Task.Delay(10);
        async Task<TunnelStatus> AwaitProbe(DateTime? last)
        {
            for (var i = 0; i < 1000 && tunnel.GetStatus().LastHealthCheckAt == last; i++)
                await Task.Delay(10, cts.Token);
            return tunnel.GetStatus();
        }
        async Task<TunnelStatus> Recheck()
        {
            var last = tunnel.GetStatus().LastHealthCheckAt;
            if (!await tunnel.CheckPublicHealthNowAsync(cts.Token))
                throw new InvalidOperationException("Ready fixture rejected manual health check");
            return await AwaitProbe(last);
        }

        var task = (Task)healthMethod.Invoke(tunnel, [fixtureAddress, cts.Token])!;
        try
        {
            var redirected = await AwaitProbe(null);
            Check("public health does not follow a redirect to an unrelated success page",
                !redirected.PublicReady && redirected.ProbeError?.Contains("302") == true);

            Volatile.Write(ref healthMode, 1);
            var slow = await Recheck();
            Check("manual recheck accepts a healthy response taking seven seconds",
                slow.PublicReady && slow.LastHealthCheckAt > redirected.LastHealthCheckAt && slow.Error == null);

            Volatile.Write(ref healthMode, 3);
            var firstFailure = await Recheck();
            Check("first failed probe records details without a terminal error",
                !firstFailure.PublicReady && firstFailure.Error == null && firstFailure.ProbeError?.Contains("公网检查失败") == true);
            await Recheck();
            var networkFailure = await Recheck();
            Check("three network probe failures retain the active edge and a distinct warning state",
                networkFailure.ActiveConnections == 1 && networkFailure.HealthState == "tunnel_up_probe_failed"
                && networkFailure.Error == null && networkFailure.ProbeError != null && networkFailure.PublicUrl == null);

            Volatile.Write(ref healthMode, 4);
            var routingFailure = await Recheck();
            Check("HTTP routing failures are surfaced as errors when the edge is active",
                routingFailure.HealthState == "error" && routingFailure.Error?.Contains("HTTP 502") == true);

            await FeedTunnelLog(tunnel, "WRN Connection terminated connIndex=2");
            Volatile.Write(ref healthMode, 2);
            var recovered = await Recheck();
            Check("successful probe restores publishing and clears stale errors and warnings",
                recovered.PublicReady && recovered.HealthState == "connected" && recovered.Error == null
                && recovered.ProbeError == null && recovered.Warning == null);

            await FeedTunnelLog(tunnel, "INF Unregistered tunnel connection connIndex=0");
            Volatile.Write(ref healthMode, 3);
            await Recheck();
            await Recheck();
            var withoutEdge = await Recheck();
            Check("three network probe failures without active channels report an error",
                withoutEdge.ActiveConnections == 0 && withoutEdge.HealthState == "error" && withoutEdge.Error != null);
        }
        finally
        {
            cts.Cancel();
            try { await task; } catch (OperationCanceledException) { }
            await tunnel.StopAsync(CancellationToken.None);
        }
    }
    await healthFixture.StopAsync();
}

// Sentinel 4.56: Cloudflare public tunnel health state machine, failure classification, controlled recovery & log hygiene
{
    var capturedLogs = new System.Collections.Concurrent.ConcurrentQueue<Serilog.Events.LogEvent>();
    var previousLogger = Serilog.Log.Logger;
    Serilog.Log.Logger = new Serilog.LoggerConfiguration()
        .MinimumLevel.Debug()
        .WriteTo.Sink(new CaptureLogSink(capturedLogs))
        .CreateLogger();

    try
    {
        const string fakeSecretToken = "eyJhIjoiYWNjIiwiZCI6InNlY3JldCIsInMiOiJzdXBlcl9zZWNyZXRfdG9rZW4iLCJ0IjoiMTExMTExMTEtMTExMS0xMTExLTExMTEtMTExMTExMTExMTExIn0=";

        // Direct exception classifier checks (DNS / TLS / Timeout / Network)
        var dnsRes = TunnelService.ClassifyProbeException(new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known"));
        var dnsSock = TunnelService.ClassifyProbeException(new HttpRequestException("lookup failed", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound)));
        var tlsRes = TunnelService.ClassifyProbeException(new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS handshake failed"));
        var tlsAuth = TunnelService.ClassifyProbeException(new HttpRequestException("ssl", new System.Security.Authentication.AuthenticationException("bad cert")));
        var timeoutRes = TunnelService.ClassifyProbeException(new TaskCanceledException("timeout"));
        var netRes = TunnelService.ClassifyProbeException(new HttpRequestException("connection reset"));
        Check("4.56 tunnel: exception classifier separates dns_failed, tls_failed, probe_timeout and network_error",
            dnsRes.Category == "dns_failed" && dnsSock.Category == "dns_failed"
            && tlsRes.Category == "tls_failed" && tlsAuth.Category == "tls_failed"
            && timeoutRes.Category == "probe_timeout" && netRes.Category == "network_error");

        // TunnelDiagnostics renders rechecking, dns_failed, tls_failed, local_web_unavailable cleanly
        var diagCfg = new AppSettings { CloudflareProtocol = "http2" };
        var recheckDiag = TunnelDiagnostics.Describe(new TunnelStatus
        {
            Running = true, HealthState = "rechecking", PublicUrl = "https://lab.example.com",
            LastVerifiedUrl = "https://lab.example.com", ActiveConnections = 4, ConsecutiveFailures = 1, FailureCategory = "probe_timeout"
        }, diagCfg, true);
        var dnsDiag = TunnelDiagnostics.Describe(new TunnelStatus
        {
            Running = true, HealthState = "error", Error = "公网检查失败(DNS)", FailureCategory = "dns_failed", ConsecutiveFailures = 3
        }, diagCfg, true);
        var tlsDiag = TunnelDiagnostics.Describe(new TunnelStatus
        {
            Running = true, HealthState = "error", Error = "公网检查失败(TLS)", FailureCategory = "tls_failed", ConsecutiveFailures = 3
        }, diagCfg, true);
        var webDiag = TunnelDiagnostics.Describe(new TunnelStatus
        {
            Running = true, HealthState = "error", Error = "本机 Web 服务未运行或已停止", FailureCategory = "local_web_unavailable", ConsecutiveFailures = 1
        }, diagCfg, true);
        Check("4.56 tunnel: TunnelDiagnostics distinguishes rechecking, dns_failed, tls_failed and local_web_unavailable",
            recheckDiag.StateKind == "warn" && recheckDiag.BadgeText.Contains("复查")
            && dnsDiag.Headline?.Contains("DNS") == true
            && tlsDiag.Headline?.Contains("TLS") == true
            && webDiag.Advice?.Contains("本机 Web 服务") == true);

        // Stateful probe lifecycle tests using ProbeOverride seam
        var tWeb = new WebServerInfo();
        tWeb.MarkStarted(8080);
        var tCfg = new AppSettings
        {
            TunnelEnabled = true,
            AdminPasswordHash = hash,
            CloudflareUseQuickTunnel = false,
            CloudflareHostname = "lab.example.com",
            CloudflareTunnelId = "11111111-1111-1111-1111-111111111111",
            CloudflareTunnelName = "sentinel-lab",
            CloudflareTunnelToken = fakeSecretToken,
            TunnelCloudflaredPath = typeof(ForbiddenProcess).Assembly.Location
        };

        using var tunnel = new TunnelService(tCfg, tWeb)
        {
            HealthyProbeInterval = TimeSpan.FromSeconds(30),
            RecheckProbeInterval = TimeSpan.FromSeconds(30),
            UnhealthyProbeInterval = TimeSpan.FromSeconds(30),
            ReconnectOutageThreshold = TimeSpan.FromMilliseconds(40),
            ReconnectBaseCooldown = TimeSpan.FromSeconds(30),
            MaxAutoReconnectsPerHour = 3
        };
        int reconnectCount = 0;
        tunnel.AutoReconnectHook = () => Interlocked.Increment(ref reconnectCount);

        var currentProbe = TunnelProbeResult.Ok(200);
        tunnel.ProbeOverride = (_, _) => Task.FromResult(currentProbe);

        ForbiddenProcess.NextOutput = "INF Registered tunnel connection connIndex=0 protocol=http2";
        ForbiddenProcess.KeepNextRunning = true;
        await tunnel.StartAsync(CancellationToken.None);
        for (int i = 0; i < 200 && (!tunnel.GetStatus().Running || tunnel.GetStatus().ActiveConnections == 0); i++)
            await Task.Delay(10);

        async Task<TunnelStatus> WaitNextProbe(DateTime? prevCheck, CancellationToken ct)
        {
            for (int i = 0; i < 400 && tunnel.GetStatus().LastHealthCheckAt == prevCheck; i++)
                await Task.Delay(10, ct);
            return tunnel.GetStatus();
        }
        async Task<TunnelStatus> TriggerProbe(TunnelProbeResult next, CancellationToken ct)
        {
            var prev = tunnel.GetStatus().LastHealthCheckAt;
            currentProbe = next;
            await tunnel.CheckPublicHealthNowAsync(ct);
            return await WaitNextProbe(prev, ct);
        }

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await Task.Delay(25, testCts.Token); // Ensure distinct DateTime.Now tick from RunCloudflared's initial probe
        var beforeMonitor = tunnel.GetStatus().LastHealthCheckAt;
        var monitorTask = (Task)healthMethod.Invoke(tunnel, ["https://lab.example.com", testCts.Token])!;
        try
        {
            // Initial healthy verification
            var initialOk = await WaitNextProbe(beforeMonitor, testCts.Token);
            Check("4.56 tunnel: initial probe reaches connected and records LastVerifiedUrl",
                initialOk.HealthState == "connected" && initialOk.PublicReady
                && initialOk.PublicUrl == "https://lab.example.com" && initialOk.LastVerifiedUrl == "https://lab.example.com");

            // [1] Single timeout -> rechecking, preserves verified URL, NO "Public tunnel health lost" warning, then recovers cleanly
            await Task.Delay(25, testCts.Token);
            while (capturedLogs.TryDequeue(out _)) { }
            var oneTimeout = await TriggerProbe(TunnelProbeResult.Fail("probe_timeout", "公网检查超时", isTransientNetwork: true), testCts.Token);
            var logsAfterOne = capturedLogs.Select(e => e.RenderMessage()).ToList();
            Check("4.56 tunnel [1a]: single timeout enters rechecking, preserves verified URL and avoids false health-lost log",
                oneTimeout.HealthState == "rechecking" && !oneTimeout.PublicReady && oneTimeout.Error == null
                && oneTimeout.PublicUrl == "https://lab.example.com" && oneTimeout.LastVerifiedUrl == "https://lab.example.com"
                && oneTimeout.ConsecutiveFailures == 1 && oneTimeout.FailureCategory == "probe_timeout"
                && logsAfterOne.Any(m => m.Contains("Public tunnel health rechecking"))
                && !logsAfterOne.Any(m => m.Contains("Public tunnel health lost")));

            var backOk = await TriggerProbe(TunnelProbeResult.Ok(200), testCts.Token);
            var logsAfterRecheckOk = capturedLogs.Select(e => e.RenderMessage()).ToList();
            Check("4.56 tunnel [1b]: recovery after single timeout restores connected and logs recheck succeeded",
                backOk.HealthState == "connected" && backOk.PublicReady && backOk.ConsecutiveFailures == 0
                && backOk.FailureCategory == null && logsAfterRecheckOk.Any(m => m.Contains("Public tunnel health recheck succeeded")));

            // Replay unscoped stream diagnostics interleaved with successful public verification.
            const string streamError = "ERR stream context canceled";
            while (capturedLogs.TryDequeue(out _)) { }
            bool remainedConnected = true;
            for (int i = 0; i < 2; i++)
            {
                await FeedTunnelLog(tunnel, streamError);
                var betweenProbes = tunnel.GetStatus();
                remainedConnected &= betweenProbes is { HealthState: "connected", PublicReady: true,
                    PublicUrl: "https://lab.example.com", Error: null, Warning: streamError }
                    && TunnelDiagnostics.Describe(betweenProbes, tCfg, true).StateKind == "ok";
                await TriggerProbe(TunnelProbeResult.Ok(200), testCts.Token);
            }
            var messages = capturedLogs.Select(e => e.RenderMessage()).ToArray();
            Check("repeated unscoped stream errors preserve verified public health and the diagnostic log",
                remainedConnected && messages.Count(m => m.Contains("cloudflared:")) == 2
                && !messages.Any(m => m.Contains("Public tunnel health verified")));

            // [2 & 6] Consecutive timeouts (>=3 and even >=6) with active edge > 0 -> tunnel_up_probe_failed, logged once, NO auto-restart
            while (capturedLogs.TryDequeue(out _)) { }
            await TriggerProbe(TunnelProbeResult.Fail("probe_timeout", "公网检查超时", isTransientNetwork: true), testCts.Token);
            await FeedTunnelLog(tunnel, streamError);
            Check("an unscoped stream error preserves rechecking and its verified link",
                tunnel.GetStatus() is { HealthState: "rechecking", PublicReady: false, ConsecutiveFailures: 1,
                    FailureCategory: "probe_timeout", PublicUrl: "https://lab.example.com", Error: null, Warning: streamError });
            var twoFail = await TriggerProbe(TunnelProbeResult.Fail("probe_timeout", "公网检查超时", isTransientNetwork: true), testCts.Token);
            Check("4.56 tunnel [2a]: second timeout remains in rechecking with preserved URL",
                twoFail.HealthState == "rechecking" && twoFail.PublicUrl == "https://lab.example.com" && twoFail.ConsecutiveFailures == 2);
            var threeFail = await TriggerProbe(TunnelProbeResult.Fail("probe_timeout", "公网检查超时", isTransientNetwork: true), testCts.Token);
            await Task.Delay(50, testCts.Token);
            var fourFail = await TriggerProbe(TunnelProbeResult.Fail("probe_timeout", "公网检查超时", isTransientNetwork: true), testCts.Token);
            var fiveFail = await TriggerProbe(TunnelProbeResult.Fail("probe_timeout", "公网检查超时", isTransientNetwork: true), testCts.Token);
            var lostLogs = capturedLogs.Select(e => e.RenderMessage()).Where(m => m.Contains("Public tunnel health lost")).ToList();
            Check("4.56 tunnel [2b/6]: >=3 timeouts with active edge enter tunnel_up_probe_failed, log health lost once, and never auto-restart",
                threeFail.HealthState == "tunnel_up_probe_failed" && threeFail.PublicUrl == null
                && threeFail.LastVerifiedUrl == "https://lab.example.com" && threeFail.ActiveConnections == 1
                && fiveFail.ConsecutiveFailures == 5 && lostLogs.Count == 1 && reconnectCount == 0);

            // [9] Prolonged outage recovery clears all stale error/failure fields and logs recovery duration
            while (capturedLogs.TryDequeue(out _)) { }
            var recovered = await TriggerProbe(TunnelProbeResult.Ok(200), testCts.Token);
            var recoverLogs = capturedLogs.Select(e => e.RenderMessage()).ToList();
            Check("4.56 tunnel [9]: recovery after confirmed outage clears errors and logs Public tunnel health recovered",
                recovered.HealthState == "connected" && recovered.PublicReady && recovered.Error == null
                && recovered.ProbeError == null && recovered.FailureCategory == null && recovered.ConsecutiveFailures == 0
                && recovered.FirstFailureAt == null && recoverLogs.Any(m => m.Contains("Public tunnel health recovered")));

            // [3 & 4] DNS and TLS failures keep distinct failure categories
            var dnsFail = await TriggerProbe(TunnelProbeResult.Fail("dns_failed", "公网检查失败(DNS): lookup failed", isTransientNetwork: true), testCts.Token);
            var tlsFail = await TriggerProbe(TunnelProbeResult.Fail("tls_failed", "公网检查失败(TLS): handshake failed", isTransientNetwork: true), testCts.Token);
            Check("4.56 tunnel [3/4]: DNS and TLS probe errors expose exact FailureCategory",
                dnsFail.FailureCategory == "dns_failed" && tlsFail.FailureCategory == "tls_failed");
            await TriggerProbe(TunnelProbeResult.Ok(200), testCts.Token);

            // [8] Wrong Sentinel instance_id -> deterministic immediate error (no 3-strike grace), clears LastVerifiedUrl
            var mismatch = await TriggerProbe(TunnelProbeResult.Fail("instance_mismatch", "公网返回的不是当前设备的 Sentinel",
                isTransientNetwork: false, isDeterministicImmediate: true, httpStatus: 200), testCts.Token);
            Check("4.56 tunnel [8]: wrong instance_id fails immediately without grace delay and clears verified URL",
                mismatch.HealthState == "error" && mismatch.FailureCategory == "instance_mismatch"
                && !mismatch.PublicReady && mismatch.PublicUrl == null && mismatch.LastVerifiedUrl == null
                && mismatch.ConsecutiveFailures == 1);
            await FeedTunnelLog(tunnel, streamError);
            Check("a stream diagnostic preserves a confirmed failure and its reason",
                tunnel.GetStatus() is { HealthState: "error", PublicReady: false, PublicUrl: null,
                    FailureCategory: "instance_mismatch", Warning: streamError } failedStatus
                && failedStatus.Error == mismatch.Error);
            await TriggerProbe(TunnelProbeResult.Ok(200), testCts.Token);

            // Probe failures while a channel is still live must not count toward a restart.
            var edgeTimeout = TunnelProbeResult.Fail("probe_timeout", "公网检查超时", isTransientNetwork: true);
            for (int i = 0; i < 5; i++) await TriggerProbe(edgeTimeout, testCts.Token);
            await Task.Delay(60, testCts.Token);
            await FeedTunnelLog(tunnel, "INF Unregistered tunnel connection connIndex=0");
            var firstZero = await TriggerProbe(edgeTimeout, testCts.Token);
            Check("4.58 tunnel: the first zero-edge failure cannot inherit five earlier failures",
                firstZero.ConsecutiveFailures == 6 && firstZero.ActiveConnections == 0 && reconnectCount == 0);
            await TriggerProbe(TunnelProbeResult.Ok(200), testCts.Token);

            // [7] A brief registration between probes also interrupts the zero-edge streak.
            await TriggerProbe(edgeTimeout, testCts.Token);
            await TriggerProbe(edgeTimeout, testCts.Token);
            var edgesLost3 = await TriggerProbe(edgeTimeout, testCts.Token);
            Check("4.56 tunnel [7a]: edges lost + 3 probe timeouts classify as edges_lost error",
                edgesLost3.ActiveConnections == 0 && edgesLost3.HealthState == "error" && edgesLost3.FailureCategory == "edges_lost");
            await Task.Delay(60, testCts.Token);
            await FeedTunnelLog(tunnel, "INF Registered tunnel connection connIndex=1 protocol=http2");
            await FeedTunnelLog(tunnel, "INF Unregistered tunnel connection connIndex=1");
            for (int i = 0; i < 5; i++) await TriggerProbe(edgeTimeout, testCts.Token);
            Check("4.58 tunnel: brief registration resets the zero-edge failure count", reconnectCount == 0);
            tunnel.ReconnectOutageThreshold = TimeSpan.FromSeconds(90);
            await TriggerProbe(edgeTimeout, testCts.Token);
            Check("4.58 tunnel: six zero-edge failures alone cannot bypass the outage duration", reconnectCount == 0);
            tunnel.ReconnectOutageThreshold = TimeSpan.FromMilliseconds(40);
            await Task.Delay(60, testCts.Token);
            await TriggerProbe(edgeTimeout, testCts.Token);
            for (int i = 0; i < 100 && reconnectCount == 0; i++) await Task.Delay(10, testCts.Token);
            Check("4.56 tunnel [7b]: sustained edges_lost outage with healthy local Web triggers controlled auto-reconnect",
                reconnectCount == 1);
        }
        finally
        {
            testCts.Cancel();
            try { await monitorTask; } catch (OperationCanceledException) { }
            await tunnel.StopAsync(CancellationToken.None);
        }

        // [5] Local Web unavailable -> deterministic immediate error, never blames Cloudflare or restarts
        using (var localWebTunnel = new TunnelService(tCfg, tWeb) { ProbeOverride = (_, _) => Task.FromResult(TunnelProbeResult.Ok(200)) })
        using (var localWebCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            int localWebReconnects = 0;
            localWebTunnel.AutoReconnectHook = () => Interlocked.Increment(ref localWebReconnects);
            tWeb.MarkStopped("web down");
            await FeedTunnelLog(localWebTunnel, "INF Registered tunnel connection connIndex=0 protocol=http2");
            var localWebTask = (Task)healthMethod.Invoke(localWebTunnel, ["https://lab.example.com", localWebCts.Token])!;
            for (int i = 0; i < 200 && localWebTunnel.GetStatus().LastHealthCheckAt == null; i++) await Task.Delay(10, localWebCts.Token);
            var localDown = localWebTunnel.GetStatus();
            Check("4.56 tunnel [5]: local Web stopped fails immediately as local_web_unavailable without restarting cloudflared",
                localDown.HealthState == "error" && localDown.FailureCategory == "local_web_unavailable"
                && localDown.PublicUrl == null && localWebReconnects == 0);
            localWebCts.Cancel();
            try { await localWebTask; } catch (OperationCanceledException) { }
            tWeb.ResetForStartup();
            tWeb.MarkStarted(8080);
        }

        // [10] StopAsync clears PublicUrl and LastVerifiedUrl; stale health task cannot overwrite newer session; no tokens in logs
        var stoppedStatus = tunnel.GetStatus();
        Check("4.56 tunnel [10a]: StopAsync clears PublicUrl and LastVerifiedUrl so expired URLs never linger",
            stoppedStatus.HealthState == "idle" && stoppedStatus.PublicUrl == null && stoppedStatus.LastVerifiedUrl == null);

        // Verify stale generation guard: launch a probe that stalls until after StopAsync resets generation
        var staleGate = new TaskCompletionSource<TunnelProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var raceTunnel = new TunnelService(tCfg, tWeb) { ProbeOverride = (_, _) => staleGate.Task })
        using (var raceCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            await FeedTunnelLog(raceTunnel, "INF Registered tunnel connection connIndex=0 protocol=http2");
            var staleTask = (Task)healthMethod.Invoke(raceTunnel, ["https://stale.trycloudflare.com", raceCts.Token])!;
            for (int i = 0; i < 100 && !raceTunnel.GetStatus().Probing; i++) await Task.Delay(10, raceCts.Token);
            // Simulate ResetHealth/StopAsync bumping _healthGeneration before stale probe resolves
            typeof(TunnelService).GetMethod("ResetHealth", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(raceTunnel, [null]);
            staleGate.TrySetResult(TunnelProbeResult.Ok(200));
            await staleTask.WaitAsync(TimeSpan.FromSeconds(3));
            var afterStale = raceTunnel.GetStatus();
            Check("4.56 tunnel [10b]: stale health probe from previous generation cannot overwrite reset state",
                !afterStale.PublicReady && afterStale.PublicUrl == null && afterStale.LastVerifiedUrl == null);
        }

        var allRendered = capturedLogs.Select(e => e.RenderMessage()).ToList();
        Check("4.56 tunnel [10c]: structured tunnel diagnostic logs never leak tunnel tokens or secrets",
            !allRendered.Any(m => m.Contains(fakeSecretToken, StringComparison.OrdinalIgnoreCase)));

        // Sentinel 4.61: Multi-IP Happy Eyeballs fallback, distinct failure categories, HTTP 502/503/504,
        // fast capped-backoff recovery, duplicate monitor supersede, and rich structured log fields.
        var v4a = System.Net.IPAddress.Parse("104.21.1.1");
        var v4b = System.Net.IPAddress.Parse("172.67.2.2");
        var v6a = System.Net.IPAddress.Parse("2606:4700:3030::1");
        var orderedDefault = TunnelService.OrderCandidateAddresses([v6a, v4a, v4b], null, null);
        var orderedGoodFirst = TunnelService.OrderCandidateAddresses([v4a, v4b, v6a], v4b, null);
        var orderedFailedLast = TunnelService.OrderCandidateAddresses([v4a, v4b, v6a], v4a, v4a);
        Check("4.61 tunnel: OrderCandidateAddresses interleaves IPv4/IPv6, promotes lastGood and demotes lastFailed",
            orderedDefault[0].Equals(v4a) && orderedDefault[1].Equals(v6a) && orderedDefault[2].Equals(v4b)
            && orderedGoodFirst[0].Equals(v4b)
            && orderedFailedLast[^1].Equals(v4a) && orderedFailedLast[0].Equals(v6a));

        // Happy Eyeballs fallback: first IP hangs indefinitely, second IP connects in 5ms -> succeeds fast instead of 8s timeout!
        using (var heTunnel = new TunnelService(tCfg, tWeb)
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            ConnectStaggerDelay = TimeSpan.FromMilliseconds(40),
            DnsResolverOverride = (_, _) => Task.FromResult(new[] { v4a, v4b }),
            SocketConnectOverride = async (ip, _, token) =>
            {
                if (ip.Equals(v4a))
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                    throw new TimeoutException("blackholed");
                }
                await Task.Delay(5, token);
                return new MemoryStream();
            }
        })
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var metrics = new ProbeAttemptMetrics();
            using var stream = await heTunnel.ConnectHostWithFallbackAsync("lab.example.com", 443, metrics, CancellationToken.None);
            sw.Stop();
            Check("4.61 tunnel: staggered multi-IP connect bypasses blackholed primary IP rapidly without 8s stall",
                stream != null && sw.ElapsedMilliseconds < 1000 && metrics.DnsElapsedMs.HasValue && metrics.ConnectElapsedMs.HasValue && !metrics.ConnectionReused);
        }

        // All IPs hanging -> ConnectTimeout fires cleanly as SocketError.TimedOut -> connect_timeout (distinct from probe_timeout & dns_failed)
        using (var ctTunnel = new TunnelService(tCfg, tWeb)
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(120),
            ConnectStaggerDelay = TimeSpan.FromMilliseconds(30),
            DnsResolverOverride = (_, _) => Task.FromResult(new[] { v4a, v4b }),
            SocketConnectOverride = async (_, _, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return new MemoryStream();
            }
        })
        {
            var connTimedOut = false;
            var metrics = new ProbeAttemptMetrics();
            try
            {
                await ctTunnel.ConnectHostWithFallbackAsync("lab.example.com", 443, metrics, CancellationToken.None);
            }
            catch (System.Net.Sockets.SocketException sock) when (sock.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut)
            {
                var classified = TunnelService.ClassifyProbeException(sock);
                connTimedOut = metrics.ConnectTimedOut && metrics.CancellationSource == "connect_timeout"
                    && classified.Category == "connect_timeout" && classified.CancellationSource == "connect_timeout";
            }
            Check("4.61 tunnel: connect timeout classifies as connect_timeout distinct from response probe_timeout and dns_failed", connTimedOut);
        }

        // HTTP 502 / 503 / 504 -> http_proxy_error classification & diagnostics
        foreach (int proxyCode in new[] { 502, 503, 504 })
        {
            var proxyDiag = TunnelDiagnostics.Describe(new TunnelStatus
            {
                Running = true, HealthState = "error", Error = $"公网访问返回 HTTP {proxyCode}",
                FailureCategory = "http_proxy_error", ActiveConnections = 4, ConsecutiveFailures = 3
            }, diagCfg, true);
            Check($"4.61 tunnel: HTTP {proxyCode} surfaces distinct proxy error guidance with Reconfigure action",
                proxyDiag.StateKind == "err" && proxyDiag.Headline?.Contains("代理链路") == true
                && proxyDiag.SuggestedAction == TunnelDiagnosticAction.Reconfigure);
        }

        // Duplicate concurrent MonitorPublicHealthAsync supersedes earlier generation so late failed probe cannot overwrite recovery
        using (var dupTunnel = new TunnelService(tCfg, tWeb)
        {
            HealthyProbeInterval = TimeSpan.FromSeconds(30),
            RecheckProbeInterval = TimeSpan.FromSeconds(30),
            UnhealthyProbeInterval = TimeSpan.FromSeconds(30)
        })
        using (var dupCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            var oldGate = new TaskCompletionSource<TunnelProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            dupTunnel.ProbeOverride = (_, _) => Interlocked.Increment(ref calls) == 1
                ? oldGate.Task
                : Task.FromResult(TunnelProbeResult.Ok(200));
            await FeedTunnelLog(dupTunnel, "INF Registered tunnel connection connIndex=0 protocol=http2");
            var oldTask = (Task)healthMethod.Invoke(dupTunnel, ["https://lab.example.com", dupCts.Token])!;
            for (int i = 0; i < 100 && calls < 1; i++) await Task.Delay(10, dupCts.Token);
            var newTask = (Task)healthMethod.Invoke(dupTunnel, ["https://lab.example.com", dupCts.Token])!;
            for (int i = 0; i < 200 && !dupTunnel.GetStatus().PublicReady; i++) await Task.Delay(10, dupCts.Token);
            // Release old failing probe AFTER new generation already verified healthy
            oldGate.TrySetResult(TunnelProbeResult.Fail("probe_timeout", "stale failure", isTransientNetwork: true));
            await oldTask.WaitAsync(TimeSpan.FromSeconds(3));
            var afterDup = dupTunnel.GetStatus();
            Check("4.61 tunnel: superseded old health probe failure cannot overwrite recovered newer generation",
                afterDup.HealthState == "connected" && afterDup.PublicReady && afterDup.ConsecutiveFailures == 0 && afterDup.LastSuccessfulAt != null);
            dupCts.Cancel();
            try { await newTask; } catch (OperationCanceledException) { }
        }

        // Verify 4.61 structured log fields (previousState, currentState, probeSequence, timeoutMs, cancellationSource, recoveryElapsedMs)
        var rendered461 = capturedLogs.Select(e => e.RenderMessage()).ToList();
        Check("4.61 tunnel: structured logs include state transition, sequence, timeout, cancellationSource and recovery timing",
            rendered461.Any(m => m.Contains("previousState=") && m.Contains("currentState=") && m.Contains("probeSequence=")
                && m.Contains("timeoutMs=") && m.Contains("cancellationSource="))
            && rendered461.Any(m => m.Contains("Public tunnel health recovered:") && m.Contains("recoveryElapsedMs=")));

        // 4.61 Codex #4 regression: real SocketsHttpHandler path (no ProbeOverride) classifies ConnectTimeout as connect_timeout (NOT shutdown_or_stop / probe_timeout)
        while (capturedLogs.TryDequeue(out _)) { }
        using (var realHandlerTunnel = new TunnelService(tCfg, tWeb)
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(160),
            ProbeTimeout = TimeSpan.FromMilliseconds(1500),
            ConnectStaggerDelay = TimeSpan.FromMilliseconds(30),
            HealthyProbeInterval = TimeSpan.FromSeconds(30),
            RecheckProbeInterval = TimeSpan.FromMilliseconds(20),
            UnhealthyProbeInterval = TimeSpan.FromSeconds(30),
            DnsResolverOverride = async (_, token) => { await Task.Delay(40, token); return [v4a]; },
            SocketConnectOverride = async (_, _, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return new MemoryStream();
            }
        })
        using (var realHandlerCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            await FeedTunnelLog(realHandlerTunnel, "INF Registered tunnel connection connIndex=0 protocol=http2");
            var realTask = (Task)healthMethod.Invoke(realHandlerTunnel, ["https://lab.example.com", realHandlerCts.Token])!;
            for (int i = 0; i < 400 && realHandlerTunnel.GetStatus().ConsecutiveFailures < 3; i++)
                await Task.Delay(10, realHandlerCts.Token);
            var stReal = realHandlerTunnel.GetStatus();
            var realLogs = capturedLogs.Select(e => e.RenderMessage()).ToList();
            Check("4.61 #4: real SocketsHttpHandler path reports connect_timeout and logs cancellationSource=connect_timeout",
                stReal.FailureCategory == "connect_timeout" && stReal.ProbeError == "公网建连超时"
                && realLogs.Any(m => m.Contains("category=\"connect_timeout\"") && m.Contains("cancellationSource=\"connect_timeout\""))
                && !realLogs.Any(m => m.Contains("shutdown_or_stop")));
            realHandlerCts.Cancel();
            try { await realTask; } catch (OperationCanceledException) { }
        }

        // 4.61 Codex #7 regression: raw cloudflared warnings/errors & exception messages redact tokens, URLs and local paths
        while (capturedLogs.TryDequeue(out _)) { }
        using (var redactTunnel = new TunnelService(tCfg, tWeb))
        {
            const string fakeJwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3OCJ9.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
            await FeedTunnelLog(redactTunnel, "INF Registered tunnel connection connIndex=0 protocol=http2");
            await FeedTunnelLog(redactTunnel,
                $"WRN Retry connIndex=0 port=7844 token={fakeSecretToken} jwt={fakeJwt} url=https://secret.example.com/p?k=1 path=C:\\Users\\alice\\.cloudflared\\cred.json");
            await FeedTunnelLog(redactTunnel,
                $"ERR Fatal Bearer super-secret-bearer path=\\\\fileserver\\share\\secret.yml url=http://10.0.0.5/internal");
            var redactSt = redactTunnel.GetStatus();
            var redactEx = TunnelService.ClassifyProbeException(new HttpRequestException(
                $"dial failed for https://priv.example.com/a?token=abc C:\\secret\\cfg.yml {fakeJwt}"));
            var redactLogs = string.Join("\n", capturedLogs.Select(e => e.RenderMessage()));
            var combined = $"{redactSt.Warning}\n{redactSt.Error}\n{redactEx.ErrorMessage}\n{redactLogs}";
            Check("4.61 #7: cloudflared diagnostics and probe exceptions redact JWT/tokens/URLs/paths while keeping connIndex/port",
                !combined.Contains(fakeSecretToken, StringComparison.OrdinalIgnoreCase)
                && !combined.Contains(fakeJwt, StringComparison.OrdinalIgnoreCase)
                && !combined.Contains("eyJzdWI", StringComparison.OrdinalIgnoreCase)
                && !combined.Contains("super-secret-bearer", StringComparison.OrdinalIgnoreCase)
                && !combined.Contains("secret.example.com", StringComparison.OrdinalIgnoreCase)
                && !combined.Contains("priv.example.com", StringComparison.OrdinalIgnoreCase)
                && !combined.Contains("cred.json", StringComparison.OrdinalIgnoreCase)
                && !combined.Contains("fileserver", StringComparison.OrdinalIgnoreCase)
                && redactLogs.Contains("connIndex=0") && redactLogs.Contains("7844"));
        }

        // 4.61 Codex #8 regression: confirmed outage (local_web_unavailable, failures=1) followed by transient failure #2
        // MUST NOT fall back to rechecking or re-publish stale PublicUrl without a new healthy probe.
        using (var noRepublishTunnel = new TunnelService(tCfg, tWeb)
        {
            HealthyProbeInterval = TimeSpan.FromSeconds(30),
            RecheckProbeInterval = TimeSpan.FromSeconds(30),
            UnhealthyProbeInterval = TimeSpan.FromSeconds(30)
        })
        using (var noRepublishCts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            var nextRes = TunnelProbeResult.Ok(200);
            noRepublishTunnel.ProbeOverride = (_, _) => Task.FromResult(nextRes);
            ForbiddenProcess.NextOutput = "INF Registered tunnel connection connIndex=0 protocol=http2";
            ForbiddenProcess.KeepNextRunning = true;
            await noRepublishTunnel.StartAsync(CancellationToken.None);
            for (int i = 0; i < 200 && (!noRepublishTunnel.GetStatus().Running || noRepublishTunnel.GetStatus().ActiveConnections == 0); i++)
                await Task.Delay(10, noRepublishCts.Token);
            for (int i = 0; i < 200 && !noRepublishTunnel.GetStatus().PublicReady; i++)
                await Task.Delay(10, noRepublishCts.Token);
            async Task<TunnelStatus> NrStep(TunnelProbeResult res)
            {
                var prev = noRepublishTunnel.GetStatus().LastHealthCheckAt;
                nextRes = res;
                await Task.Delay(25, noRepublishCts.Token);
                if (!await noRepublishTunnel.CheckPublicHealthNowAsync(noRepublishCts.Token))
                    throw new InvalidOperationException("noRepublishTunnel rejected manual check");
                for (int i = 0; i < 300 && noRepublishTunnel.GetStatus().LastHealthCheckAt == prev; i++)
                    await Task.Delay(10, noRepublishCts.Token);
                return noRepublishTunnel.GetStatus();
            }
            try
            {
                var afterLocalDown = await NrStep(TunnelProbeResult.Fail("local_web_unavailable", "本机 Web 服务未运行", false, isDeterministicImmediate: true));
                var afterFollowupDns = await NrStep(TunnelProbeResult.Fail("dns_failed", "公网检查失败(DNS)", isTransientNetwork: true));
                var afterRecovery = await NrStep(TunnelProbeResult.Ok(200));
                Check("4.61 #8: confirmed outage never drops back to rechecking or re-publishes stale PublicUrl on failure #2",
                    afterLocalDown.HealthState == "error" && afterLocalDown.PublicUrl == null
                    && afterFollowupDns.HealthState == "tunnel_up_probe_failed" && afterFollowupDns.PublicUrl == null
                    && afterFollowupDns.LastVerifiedUrl == "https://lab.example.com"
                    && afterRecovery.HealthState == "connected" && afterRecovery.PublicUrl == "https://lab.example.com");
            }
            finally
            {
                await noRepublishTunnel.StopAsync(CancellationToken.None);
            }
        }

        // 4.61 Codex #10 regression: tunnel_up_probe_failed distinguishes DNS / TLS / timeout categories in UI copy
        var probeFailDns = TunnelDiagnostics.Describe(new TunnelStatus
        {
            Running = true, HealthState = "tunnel_up_probe_failed", ActiveConnections = 4, FailureCategory = "dns_failed", ConsecutiveFailures = 3
        }, diagCfg, true);
        var probeFailTls = TunnelDiagnostics.Describe(new TunnelStatus
        {
            Running = true, HealthState = "tunnel_up_probe_failed", ActiveConnections = 4, FailureCategory = "tls_failed", ConsecutiveFailures = 3
        }, diagCfg, true);
        var probeFailTimeout = TunnelDiagnostics.Describe(new TunnelStatus
        {
            Running = true, HealthState = "tunnel_up_probe_failed", ActiveConnections = 4, FailureCategory = "connect_timeout", ConsecutiveFailures = 3
        }, diagCfg, true);
        Check("4.61 #10: tunnel_up_probe_failed UI text matches exact FailureCategory instead of hardcoding timeout",
            probeFailDns.BadgeText.Contains("DNS") && !probeFailDns.BadgeText.Contains("超时")
            && probeFailTls.BadgeText.Contains("TLS") && !probeFailTls.BadgeText.Contains("超时")
            && probeFailTimeout.BadgeText.Contains("超时"));

        // 4.61 Codex #11 regression: cancelling during initial _firstEdgeConnected wait clears _healthMonitorCts
        using (var earlyCancelTunnel = new TunnelService(tCfg, tWeb))
        using (var earlyCts = new CancellationTokenSource())
        {
            var ctsField = typeof(TunnelService).GetField("_healthMonitorCts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var earlyTask = (Task)healthMethod.Invoke(earlyCancelTunnel, ["https://lab.example.com", earlyCts.Token])!;
            for (int i = 0; i < 100 && ctsField.GetValue(earlyCancelTunnel) == null; i++) await Task.Delay(5);
            earlyCts.Cancel();
            await earlyTask.WaitAsync(TimeSpan.FromSeconds(3));
            Check("4.61 #11: cancelling during initial edge wait cleans up _healthMonitorCts reference",
                ctsField.GetValue(earlyCancelTunnel) == null);
        }

        // 4.61 Codex #12 regression: uncooperative connect returning a late stream after ConnectTimeout is rejected and disposed
        using (var lateWinnerTunnel = new TunnelService(tCfg, tWeb)
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(100),
            ConnectStaggerDelay = TimeSpan.FromMilliseconds(30),
            DnsResolverOverride = (_, _) => Task.FromResult(new[] { v4a })
        })
        {
            var releaseLate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lateStream = new TrackedDisposeStream();
            lateWinnerTunnel.SocketConnectOverride = async (_, _, _) =>
            {
                await releaseLate.Task.ConfigureAwait(false);
                return lateStream;
            };
            bool timedOut = false;
            try
            {
                await lateWinnerTunnel.ConnectHostWithFallbackAsync("lab.example.com", 443, new ProbeAttemptMetrics(), CancellationToken.None);
            }
            catch (System.Net.Sockets.SocketException sock) when (sock.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut)
            {
                timedOut = true;
            }
            releaseLate.TrySetResult(true);
            for (int i = 0; i < 200 && !lateStream.Disposed; i++) await Task.Delay(10);
            Check("4.61 #12: late stream arriving after ConnectTimeout is never adopted and is cleanly disposed",
                timedOut && lateStream.Disposed);
        }
    }
    finally
    {
        Serilog.Log.Logger = previousLogger;
    }
}

using var login = await client.PostAsJsonAsync("/api/auth", new { password });
var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
Check("real administrator login issues usable token", login.IsSuccessStatusCode && auth.ValidateToken(token));
async Task<HttpStatusCode> ChangeAdminPassword(string adminToken, string oldPassword, string newPassword)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/settings/password/admin");
    request.Headers.Authorization = new("Bearer", adminToken);
    request.Content = JsonContent.Create(new { old_password = oldPassword, new_password = newPassword });
    using var response = await client.SendAsync(request);
    return response.StatusCode;
}

var exactMaxPassword = " " + new string('测', 23) + "x ";
var unlockSession = new AdminUnlockSession();
var lockNotices = 0;
unlockSession.Changed += () => lockNotices++;
unlockSession.Unlock(cfg);
Check("administrator password change rejects 73 UTF-8 bytes without changing the old password",
    await ChangeAdminPassword(token, password, exactMaxPassword + "y") == HttpStatusCode.BadRequest
    && PasswordManager.CheckAdminPassword(cfg, password) && unlockSession.IsUnlocked(cfg));
Check("administrator password change accepts 72 UTF-8 bytes and preserves surrounding spaces",
    await ChangeAdminPassword(token, password, exactMaxPassword) == HttpStatusCode.OK
    && PasswordManager.CheckAdminPassword(cfg, exactMaxPassword)
    && !PasswordManager.CheckAdminPassword(cfg, exactMaxPassword.Trim())
    && !unlockSession.IsUnlocked(cfg) && lockNotices >= 1);
var newPasswordToken = auth.Authenticate(exactMaxPassword, "password-change-fixture");
Check("administrator password can be changed again using the original spaces",
    newPasswordToken != null && await ChangeAdminPassword(newPasswordToken, exactMaxPassword, password) == HttpStatusCode.OK);
token = auth.Authenticate(password, "password-change-fixture") ?? throw new InvalidOperationException("Fixture password was not restored.");

using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/admin/devices/"))
{
    request.Headers.Authorization = new("Bearer", token);
    using var response = await client.SendAsync(request);
    var body = await response.Content.ReadAsStringAsync();
    Check("authorized device list contains roster and confirmed IDs and forbids caching",
        response.IsSuccessStatusCode && response.Headers.CacheControl?.NoStore == true
        && body.Contains("DEVICE_ADMIN_ONLY") && body.Contains("Roster Only"));
}
using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/devices/"))
{
    request.Headers.Authorization = new("Bearer", token);
    request.Content = JsonContent.Create(new { tool = "uuremote", id = "DEVICE_ADMIN_ONLY", member = "Roster Only" });
    using var response = await client.SendAsync(request);
    Check("administrator can save device binding", response.IsSuccessStatusCode && identity.Name == "Roster Only");
}
fixture.Compute.Processes[0].StartTimeUtcTicks = 638993482200000001;
foreach (var (path, body) in new (string Path, object Body)[]
{
    ("members", new { name = "Test Member", add = true }),
    ("history/operator", new { id = 41, member = "Roster Only" }),
    ("compute/owner", new { pid = 91234, start = "638993482200000001", member = "Roster Only" })
})
{
    var url = "/api/admin/devices/" + path;
    using var denied = await client.PostAsJsonAsync(url, body);
    using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
    request.Headers.Authorization = new("Bearer", token);
    using var allowed = await client.SendAsync(request);
    Check($"only the authenticated admin can write {path}",
        denied.StatusCode == HttpStatusCode.Unauthorized && allowed.IsSuccessStatusCode);
}
Check("maintenance endpoints dispatch the exact history ID and process start ticks",
    identity.LastMemberChange == ("Test Member", true) && identity.LastHistoryCorrection == (41, "Roster Only")
    && app.Services.GetRequiredService<ComputeMonitorService>().LastOwnerChange == (91234, 638993482200000001L, "Roster Only"));
using (var activity = new HttpRequestMessage(HttpMethod.Post, "/api/admin/devices/history/operator"))
{
    activity.Headers.Authorization = new("Bearer", token);
    activity.Content = JsonContent.Create(new { id = 42, member = "Roster Only" });
    using var response = await client.SendAsync(activity);
    Check("web history correction rejects active sessions even for administrators",
        response.StatusCode == HttpStatusCode.BadRequest && identity.LastHistoryCorrection == (41, "Roster Only"));
}
using (var denied = await client.GetAsync("/api/admin/devices/maintenance"))
using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/admin/devices/maintenance"))
{
    request.Headers.Authorization = new("Bearer", token);
    using var allowed = await client.SendAsync(request);
    var body = await allowed.Content.ReadAsStringAsync();
    Check("maintenance data is private, marks no-store, and uses exact process keys as strings",
        denied.StatusCode == HttpStatusCode.Unauthorized && allowed.IsSuccessStatusCode && allowed.Headers.CacheControl?.NoStore == true
        && body.Contains("\"start\":\"638993482200000001\"") && !body.Contains("ONLY_ACTIVE_HISTORY")
        && !body.Contains("PRIVATE_PEER") && !body.Contains("PRIVATE_PROJECT"));
}
using (var request = new HttpRequestMessage(HttpMethod.Delete, "/api/admin/devices/session"))
{
    var disposableToken = auth.Authenticate(password, "logout-fixture")!;
    request.Headers.Authorization = new("Bearer", disposableToken);
    using var response = await client.SendAsync(request);
    Check("administrator sign-out revokes the token", response.IsSuccessStatusCode && !auth.ValidateToken(disposableToken));
}

async Task<HttpStatusCode> ChangeRegistrationKey(string key, bool authenticated)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/settings/operator-registration-key");
    if (authenticated) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
    request.Content = JsonContent.Create(new { registration_key = key });
    using var response = await client.SendAsync(request);
    return response.StatusCode;
}
Check("registration key configuration requires administrator authentication",
    await ChangeRegistrationKey("next-fixture-key", false) == HttpStatusCode.Unauthorized);
Check("registration key configuration rejects values exceeding the supported byte length",
    await ChangeRegistrationKey(new string('测', 25), true) == HttpStatusCode.BadRequest);
Check("administrator can change the registration key through the settings endpoint",
    await ChangeRegistrationKey("next-fixture-key", true) == HttpStatusCode.OK
    && PasswordManager.VerifyOperatorRegistrationKey(cfg, "next-fixture-key"));

foreach (var (name, authorization, edgeHeader) in new[] {
    ("anonymous direct", "", ""), ("anonymous Cloudflare", "", "CF-Connecting-IP"),
    ("anonymous ngrok", "", "X-Forwarded-For"), ("anonymous CDN-Loop", "", "CDN-Loop"),
    ("invalid token", "Bearer invalid-token", ""), ("empty token", "Bearer ", ""),
    ("wrong auth scheme", "Basic " + token, ""), ("raw token", token, "") })
{
    using var request = new HttpRequestMessage(HttpMethod.Get, "/api/status");
    if (authorization != "") request.Headers.TryAddWithoutValidation("Authorization", authorization);
    if (edgeHeader != "") request.Headers.TryAddWithoutValidation(edgeHeader, edgeHeader == "CDN-Loop" ? "cloudflare" : "203.0.113.9");
    using var response = await client.SendAsync(request);
    var body = await response.Content.ReadAsStringAsync();
    using var json = JsonDocument.Parse(body);
    Check($"{name} receives public whitelist including operator name", response.IsSuccessStatusCode
        && !body.Contains("PRIVATE_LOCAL") && !body.Contains("PRIVATE_DEVICE") && !body.Contains("PRIVATE_PROCESS")
        && !body.Contains("PRIVATE_HISTORY") && !body.Contains("PRIVATE_PEER") && !body.Contains("PRIVATE_TOOL")
        && !body.Contains("PRIVATE_SUFFIX") && !body.Contains("PRIVATE_PLATFORM")
        && !body.Contains("PRIVATE_PROJECT") && !body.Contains("91234")
        && json.RootElement.GetProperty("connection_state").GetString() == "remote_and_compute"
        && json.RootElement.GetProperty("remote_control").GetProperty("operator_name").GetString() == "PRIVATE_OPERATOR"
        && !json.RootElement.GetProperty("remote_control").TryGetProperty("sunlogin_agent_status", out _)
        && json.RootElement.GetProperty("compute").GetProperty("operator_name").GetString() == "Compute User <script>"
        && json.RootElement.GetProperty("compute").GetProperty("processes")[0].GetProperty("conda_environment").GetString() == "research&lab"
        && json.RootElement.GetProperty("compute").GetProperty("processes")[0].GetProperty("name").GetString() == "PUBLIC_TASK<script>"
        && json.RootElement.GetProperty("compute").GetProperty("processes")[0].GetProperty("editor").GetString() == "PyCharm"
        && json.RootElement.GetProperty("compute").GetProperty("processes")[0].GetProperty("editor_icon").GetString() == "/icons/pycharm.png"
        && json.RootElement.GetProperty("compute").GetProperty("processes")[0].GetProperty("script_name").GetString() == "optimize.py"
        && json.RootElement.GetProperty("compute").GetProperty("processes")[1].GetProperty("editor").ValueKind == JsonValueKind.Null
        && json.RootElement.GetProperty("compute").GetProperty("processes")[1].GetProperty("script_name").ValueKind == JsonValueKind.Null
        && json.RootElement.GetProperty("compute").GetProperty("processes")[0].GetProperty("owner_name").GetString() == "Owner <script>"
        && json.RootElement.GetProperty("compute").GetProperty("processes")[0].GetProperty("owner_status").GetString() == "confirmed"
        && json.RootElement.GetProperty("compute").GetProperty("processes")[1].GetProperty("owner_status").GetString() == "unknown"
        && json.RootElement.GetProperty("compute").GetProperty("processes")[0].GetProperty("elapsed_seconds").GetInt32() == 3661
        && json.RootElement.GetProperty("compute").GetProperty("processes")[1].GetProperty("elapsed_seconds").ValueKind == JsonValueKind.Null
        && !json.RootElement.GetProperty("compute").GetProperty("processes")[0].TryGetProperty("pid", out _)
        && response.Headers.Vary.Contains("Authorization"));
}

foreach (var cloudflare in new[] { false, true })
{
    using var request = new HttpRequestMessage(HttpMethod.Get, "/api/status");
    request.Headers.TryAddWithoutValidation("Authorization", "bEaReR " + token);
    if (cloudflare) request.Headers.Add("CF-Connecting-IP", "203.0.113.9");
    using var response = await client.SendAsync(request);
    var body = await response.Content.ReadAsStringAsync();
    using var json = JsonDocument.Parse(body);
    Check($"authenticated diagnostics retained (Cloudflare={cloudflare})", response.IsSuccessStatusCode
        && json.RootElement.GetProperty("local_use").GetProperty("current_user").GetString() == "PRIVATE_LOCAL"
        && json.RootElement.GetProperty("remote_control").GetProperty("sunlogin_agent_status").GetString() == "path_unavailable"
        && body.Contains("PRIVATE_OPERATOR") && body.Contains("PRIVATE_DEVICE") && body.Contains("PUBLIC_TASK")
        && !body.Contains("PRIVATE_SUFFIX")
        && body.Contains("PRIVATE_HISTORY") && response.Headers.CacheControl?.NoStore == true
        && response.Headers.Vary.Contains("Authorization"));
}
using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/status/public"))
{
    request.Headers.Add("Authorization", "Bearer " + token);
    using var response = await client.SendAsync(request);
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Check("explicit public endpoint returns only the permitted name with valid token",
        json.RootElement.GetProperty("remote_control").GetProperty("operator_name").GetString() == "PRIVATE_OPERATOR"
        && !json.RootElement.GetProperty("remote_control").TryGetProperty("peer_device_name", out _));
}
auth.RevokeToken(token);
using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/status"))
{
    request.Headers.Add("Authorization", "Bearer " + token);
    using var response = await client.SendAsync(request);
    var body = await response.Content.ReadAsStringAsync();
    Check("revoked token cannot read diagnostics", !body.Contains("PRIVATE_DEVICE") && !body.Contains("PRIVATE_LOCAL"));
}
for (var i = 0; i < 5; i++)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth");
    request.Headers.TryAddWithoutValidation("CF-Connecting-IP", $"203.0.113.{i + 1}");
    request.Content = JsonContent.Create(new { password = "wrong" });
    using var response = await client.SendAsync(request);
}
using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth"))
{
    request.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.99");
    request.Content = JsonContent.Create(new { password });
    using var response = await client.SendAsync(request);
    Check("spoofed local headers do not bypass the login failure limit", response.StatusCode == HttpStatusCode.TooManyRequests);
}
fixture.RemoteControl.Status = "occupied";
fixture.RemoteControl.OperatorName = "Alice <script>";
fixture.Compute.IsBusy = false;
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    Check("initial page highlights confirmed operator safely",
        html.Contains("id=\"label\">Alice &lt;script&gt;正在远控</span>") && !html.Contains("Alice <script>")
        && response.Headers.CacheControl?.NoStore == true);
    Check("initial history keeps completed sessions and renders dates and times separately",
        html.Contains("<tr><td>Alice &lt;script&gt;</td>") && html.Contains("<tr><td>使用人未识别</td>")
        && html.Contains("<time datetime=\"2026-11-07T12:00:00\">"
            + "<span class=\"history-date\">2026-11-07</span><span class=\"history-clock\">12:00:00</span></time>")
        && html.Contains("<time datetime=\"2026-11-07T12:01:00\"><span class=\"history-date history-date-repeat\">")
        && html.Contains("<time datetime=\"2026-11-07T00:01:00\"><span class=\"history-date\">")
        && !html.Contains("ONLY_ACTIVE_HISTORY"));
}
fixture.Compute.IsBusy = true;
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    Check("initial page shows the editor and icon first, then script and Conda in their own columns",
        html.Contains("<th scope=\"col\">进程</th>")
        && html.Contains("<th scope=\"col\">编辑器</th>")
        && html.IndexOf("<th scope=\"col\">编辑器</th>", StringComparison.Ordinal)
            < html.IndexOf("<th scope=\"col\">进程</th>", StringComparison.Ordinal)
        && html.Contains("<th scope=\"col\">Conda 环境</th>")
        && html.Contains("<th scope=\"col\">启动时间</th>")
        && html.IndexOf("<th scope=\"col\">启动时间</th>", StringComparison.Ordinal)
            < html.IndexOf("<th scope=\"col\">已运行</th>", StringComparison.Ordinal)
        && html.Contains("<img src=\"/icons/pycharm.png\" alt=\"\"><span>PyCharm</span>")
        && html.Contains("<strong class=\"process-script\">optimize.py</strong></td>")
        && html.Contains("<td>research&amp;lab</td><td>Owner &lt;script&gt;</td><td class=\"process-start\">"
            + "<time datetime=\"2026-11-09T15:29:51\" title=\"2026-11-09 15:29:51\">15:29</time></td><td>01:01:01</td></tr>")
        && html.Contains("<span class=\"process-missing\">未识别</span></span></td><td>worker</td>")
        && html.Contains("<td class=\"process-missing\" aria-label=\"未获取 Conda 环境\">—</td>"
            + "<td class=\"process-missing\">未知</td><td class=\"process-start\">—</td><td class=\"process-missing\">未获取</td></tr>")
        && !html.Contains("PUBLIC_TASK") && !html.Contains("PRIVATE_PROJECT"));
    Check("initial page shows remote and compute at the same time",
        html.Contains("id=\"label\">远程占用 · 有计算任务</span>")
        && html.Contains("请先联系 Alice &lt;script&gt; 再连接，保留正在运行的进程。")
        && html.Contains("id=\"processCount\">2</strong>")
        && html.Contains("</strong><span class=\"metric-unit\">%</span>")
        && html.Contains("最近刷新 · 11-09 16:30:52"));
}
fixture.Compute.Processes[1].OwnerName = "Bob";
fixture.Compute.Processes[1].OwnerStatus = "candidate";
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    var mainRows = Regex.Match(html, "id=\"computeRows\"[^>]*>(.*?)</tbody>", RegexOptions.Singleline).Groups[1].Value;
    Check("public page has a single process list with only confirmed owners",
        !html.Contains("Bob") && !html.Contains("id=\"resourceDetails\"")
        && mainRows.Contains("Owner &lt;script&gt;") && mainRows.Contains("<td class=\"process-missing\">未知</td>"));
}
using (var response = await client.GetAsync("/api/status/public"))
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var process = json.RootElement.GetProperty("compute").GetProperty("processes")[1];
    Check("public process JSON omits candidate and individual resource details",
        process.GetProperty("owner_name").ValueKind == JsonValueKind.Null
        && !process.TryGetProperty("cpu_percent", out _) && !process.TryGetProperty("memory_mb", out _));
}
fixture.RemoteControl.Conflict = true;
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    Check("remote conflicts remain prominent while compute is busy",
        html.Contains("id=\"label\">可能有多人远控 · 有计算任务</span>") && html.Contains("保留正在运行的进程。"));
}
fixture.RemoteControl.Conflict = false;
fixture.Compute.Processes[1].OwnerName = null;
fixture.Compute.Processes[1].OwnerStatus = "unknown";
using (var response = await client.GetAsync("/api/remote/sessions/public"))
{
    var body = await response.Content.ReadAsStringAsync();
    using var json = JsonDocument.Parse(body);
    Check("public history contains operator without device or tool details and is not cached",
        json.RootElement.GetProperty("sessions")[0].GetProperty("operator_name").GetString() == "Alice <script>"
        && !body.Contains("PRIVATE_") && !body.Contains("ONLY_ACTIVE_HISTORY") && response.Headers.CacheControl?.NoStore == true);
}
fixture.RemoteControl.OperatorName = null;
fixture.Compute.IsBusy = false;
fixture.RemoteControl.IdentityPending = true;
using (var response = await client.GetAsync("/api/status/public"))
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var remote = json.RootElement.GetProperty("remote_control");
    Check("anonymous polling exposes pending identification without identity details",
        remote.GetProperty("identity_pending").GetBoolean() && !remote.GetProperty("operator_registered").GetBoolean()
        && remote.GetProperty("operator_name").ValueKind == JsonValueKind.Null && !remote.TryGetProperty("peer_device_id", out _));
}
using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/status"))
{
    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
    using var response = await client.SendAsync(request);
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Check("authenticated diagnostics expose the same pending flag",
        json.RootElement.GetProperty("remote_control").GetProperty("identity_pending").GetBoolean());
}
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    Check("public page renders pending wording on initial load and during refresh",
        html.Contains("id=\"remoteState\">已检测到远控，正在识别使用人</strong>")
        && html.Contains("if (!rc.operator_registered && !rc.conflict && rc.identity_pending) return '已检测到远控，正在识别使用人';")
        && html.Contains("text('remoteState', remoteSummary(rc));"));
}
fixture.RemoteControl.IdentityPending = false;
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    Check("unbound session reports remote occupancy", html.Contains("id=\"label\">正在被控</span>"));
    Check("public page shows unidentified wording after pending ends",
        html.Contains("id=\"remoteState\">已检测到远控，使用人未识别</strong>"));
}
fixture.RemoteControl.IsRemote = false;
fixture.RemoteControl.Status = "idle";
fixture.RemoteControl.OperatorName = "stale name";
fixture.Compute.IsBusy = true;
using (var response = await client.GetAsync("/api/status/public"))
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var remote = json.RootElement.GetProperty("remote_control");
    Check("inactive session does not expose stale current operator", remote.GetProperty("operator_name").ValueKind == JsonValueKind.Null
        && !remote.GetProperty("operator_registered").GetBoolean() && response.Headers.CacheControl?.NoStore == true);
    Check("compute owner remains tied to the original session after remote disconnect",
        json.RootElement.GetProperty("compute").GetProperty("operator_name").GetString() == "Compute User <script>");
}
fixture.Compute.Gpus = [new("GPU Test <tag>", 20, 52, 70, 8192, 12288), new("GPU Bare", null, null, null, null, null)];
using (var response = await client.GetAsync("/api/status/public"))
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Check("GPU telemetry is private by default", !json.RootElement.GetProperty("compute").TryGetProperty("gpus", out _));
}
cfg.PublishGpuMemory = true;
using (var response = await client.GetAsync("/api/status/public"))
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var gpu = json.RootElement.GetProperty("compute").GetProperty("gpus")[0];
    Check("GPU opt-in exposes only the name and the free and total memory",
        gpu.EnumerateObject().Count() == 3 && gpu.GetProperty("free_mb").GetDouble() == 4096);
}
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    Check("GPU entries escape device names and preserve missing telemetry",
        html.Contains("GPU Test &lt;tag&gt;") && html.Contains("可用 4.0 / 12.0 GB") && html.Contains("显存未获取"));
}
fixture.Compute.Status = "stale";
using (var response = await client.GetAsync("/api/status/public"))
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Check("stale GPU samples are omitted even when publicly enabled", !json.RootElement.GetProperty("compute").TryGetProperty("gpus", out _));
}
fixture.Compute.Status = "busy";
cfg.PublishGpuMemory = false;
fixture.Compute.Attribution = "local";
var firstProcess = fixture.Compute.Processes[0];
var originalElapsedSeconds = firstProcess.ElapsedSeconds;
firstProcess.ElapsedSeconds = 135 * 3600 + 49 * 60 + 54;
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    Check("session-wide local attribution does not override process owner", html.Contains("<td>Owner &lt;script&gt;</td>")
        && !html.Contains("PRIVATE_LOCAL_COMPUTE"));
    Check("background processes without remote control advise coordination",
        html.Contains("id=\"label\">连接前请确认</span>") && html.Contains("未检测到远控会话")
        && html.Contains("id=\"tip\">有计算进程在运行。请先联系设备管理员，保留正在运行的进程。</p>")
        && html.Contains("id=\"computeState\">运行中 · 2 个进程</strong>") && html.Contains("id=\"processCount\">2</strong>")
        && html.Contains("id=\"remoteDetails\" class=\"remote-timing numbers\" hidden"));
    Check("initial process display abbreviates a long duration and keeps its exact value",
        html.Contains("<td title=\"135:49:54\">5 天 15 小时</td>"));
}
firstProcess.ElapsedSeconds = originalElapsedSeconds;
cfg.ComputeMonitorEnabled = false;
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    Check("disabled compute monitoring cannot advertise availability or show an old process",
        html.Contains("id=\"label\">当前状态无法确认</span>") && html.Contains("计算监测已关闭")
        && !html.Contains("optimize.py"));
}
using (var response = await client.GetAsync("/api/status/public"))
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var compute = json.RootElement.GetProperty("compute");
    Check("refresh API reports disabled compute monitoring without stale processes",
        compute.GetProperty("status").GetString() == "disabled"
        && !compute.GetProperty("is_busy").GetBoolean() && compute.GetProperty("processes").GetArrayLength() == 0);
}
cfg.ComputeMonitorEnabled = true;
fixture.Compute.Attribution = "remote";
fixture.Compute.AttributedOperator = "192.0.2.1";
using (var response = await client.GetAsync("/api/status/public"))
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Check("a network address is not exposed as an operator name",
        json.RootElement.GetProperty("compute").GetProperty("operator_name").ValueKind == JsonValueKind.Null);
}
fixture.Compute.Processes.Clear();
fixture.Compute.ProcessCount = 0;
fixture.Compute.Status = "idle";
fixture.Compute.IsBusy = false;
fixture.Compute.CpuUsagePercent = 95;
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    Check("high CPU with no compute processes stays available",
        html.Contains("id=\"label\">可尝试连接</span>") && html.Contains("未检测到计算进程")
        && !html.Contains("optimize.py"));
}
fixture.Compute.Status = "stale";
fixture.Compute.CpuUsagePercent = 95;
fixture.Compute.MemoryUsagePercent = 73;
using (var response = await client.GetAsync("/status"))
{
    var html = await response.Content.ReadAsStringAsync();
    Check("initial page reports expired compute samples despite a reachable interface",
        html.Contains("id=\"label\">状态待确认</span>") && html.Contains("计算监测数据已过期"));
}
using (var response = await client.GetAsync("/api/status/public"))
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Check("the public refresh uses the same decision for an expired sample",
        json.RootElement.GetProperty("connection_state").GetString() == "unknown"
        && json.RootElement.GetProperty("compute").GetProperty("cpu_usage_percent").GetDouble() == 0
        && json.RootElement.GetProperty("compute").GetProperty("memory_usage_percent").GetDouble() == 0);
}
fixture.Compute.Status = "idle";
fixture.Compute.Processes.Add(new JobProcessInfo { Name = "STALE_TASK" });
using (var response = await client.GetAsync("/api/status/public"))
{
    var body = await response.Content.ReadAsStringAsync();
    Check("idle compute does not expose stale processes or owner", !body.Contains("STALE_TASK") && !body.Contains("192.0.2.1"));
}
await app.StopAsync();
if (File.Exists(AppPaths.ConfigPath)) File.Delete(AppPaths.ConfigPath);

foreach (var page in new[] { "Shared/OnboardingDialog.razor", "Pages/Settings.razor" })
{
    var razor = File.ReadAllText(Path.Combine(args.Single(), "src", "Monitor.App", "Components", page));
    var configure = Regex.Match(razor, @"(?s)private async Task ConfigureCloudflare\(\).*?(?=\n    private |\n\})").Value;
    Check($"{page} configuration result does not claim a connected public site",
        configure.Contains("= result.Message;") && !configure.Contains("已连接") && !configure.Contains("result.PublicUrl"));
}
var appXamlCs = File.ReadAllText(Path.Combine(args.Single(), "src", "Monitor.App", "App.xaml.cs"));
var factoryStopMethod = Regex.Match(appXamlCs, @"(?s)private async Task StopForDataChangeAsync\(string reason\).*?\n    \}").Value;
var exitShutdownMethod = Regex.Match(appXamlCs, @"(?s)private async Task ShutdownBackgroundServicesForExitAsync\(\).*?\n    \}").Value;
Check("factory reset and app exit await unified tunnel shutdown",
    factoryStopMethod.Contains("_tunnelService!.ShutdownAsync(")
    && !factoryStopMethod.Contains("_tunnelService!.StopAsync(")
    && exitShutdownMethod.Contains("_tunnelService.ShutdownAsync("));
var desktopStart = appXamlCs.Split("private void StartWebHost(", StringSplitOptions.None)[1]
    .Split("private async Task<(CancellationTokenSource Cts, Task RunTask)>", StringSplitOptions.None)[0];
Check("desktop starts the tunnel only after the web origin successfully takes over",
    desktopStart.IndexOf("webServerInfo.MarkStarted", StringComparison.Ordinal) is int mark && mark >= 0
    && desktopStart.IndexOf("_tunnelService!.StartAsync", StringComparison.Ordinal) > mark
    && !appXamlCs.Contains("_ = tunnelService.StartAsync(CancellationToken.None);"));
var rebind = appXamlCs.Split("private async Task<string?> UpdateWebServerConfigAsync", StringSplitOptions.None)[1];
Check("desktop port rebind stops the old tunnel and restarts enabled publishing once the new origin is ready",
    rebind.IndexOf("_tunnelService.StopAsync(", StringComparison.Ordinal) is int stopTunnel && stopTunnel >= 0
    && rebind.IndexOf("_webServerInfo.MarkStarted(port)", StringComparison.Ordinal) is int newOrigin && newOrigin > stopTunnel
    && rebind.IndexOf("_tunnelService!.StartAsync(", StringComparison.Ordinal) > newOrigin
    && rebind.LastIndexOf("_tunnelService!.DisableTunnelAsync(", StringComparison.Ordinal) < stopTunnel);
var desktopStop = Regex.Match(appXamlCs, @"(?s)private async Task StopWebHostPermanentlyAsync\(\).*?\n    \}").Value;
Check("desktop stop drains the web origin before releasing its lease",
    desktopStop.IndexOf("await task", StringComparison.Ordinal) is int drain && drain >= 0
    && desktopStop.IndexOf("ReleaseBootOrigin();", StringComparison.Ordinal) > drain);
// 不运行生产安装器，此处核对升级的退出、备份与改写顺序。
var nsi = File.ReadAllText(Path.Combine(args.Single(), "installer", "Monitor.nsi")).Replace("\r\n", "\n");
var installSection = Regex.Match(nsi, @"(?ms)^Section ""-Sentinel"" SEC_MAIN\n(.*?)^SectionEnd$").Groups[1].Value;
var uninstallSection = Regex.Match(nsi, @"(?ms)^Section ""Uninstall""\n(.*?)^SectionEnd$").Groups[1].Value;
var entry = File.ReadAllText(Path.Combine(args.Single(), "src", "Monitor.App", "EntryPoint.cs"));
var installerExit = File.ReadAllText(Path.Combine(args.Single(), "src", "Monitor.App", "Infrastructure", "System", "InstallerDesktopExit.cs"));
Check("upgrade requests a normal exit for the installed executable before taking the backup",
    Regex.IsMatch(installSection, @"(?s)--prepare-upgrade ""\$INSTDIR\\\$\{APP_EXE\}"".*?== ""2"".*?退出 Sentinel.*?Abort.*?\$\{ElseIf\} \$0 != ""0"".*?Abort.*?-File ""\$PLUGINSDIR\\SentinelInstallPayload.ps1""")
    && entry.Contains("!InstallerDesktopExit.TryClose(installedExecutable)")
    && installerExit.Contains("process.SessionId != installer.SessionId")
    && installerExit.Contains("process.MainModule?.FileName, installedPath")
    && installerExit.Contains("EventWaitHandle.TryOpenExisting")
    && appXamlCs.Contains("window.Dispatcher.BeginInvoke(new Action(ExitApplication))")
    && installerExit.Contains("RmShutdown(session, 0, IntPtr.Zero)")
    && !installSection.Contains("taskkill") && !nsi.Contains("/IM cloudflared.exe"));
Check("the NSIS backup failure message uses literal NSIS escapes on one line",
    installSection.Contains(@"已中止安装。$\r$\n$1"" /SD IDOK"));
var bootService = File.ReadAllText(Path.Combine(args.Single(), "src", "Monitor.App", "Services", "BootStatusService.cs"));
var acquireGuard = installSection.IndexOf("Call AcquireDesktopGuard", StringComparison.Ordinal);
var swapPayload = installSection.IndexOf("-InstallDirectory", StringComparison.Ordinal);
var deleteData = installSection.IndexOf("RMDir /r \"${DATA_DIR}\"", StringComparison.Ordinal);
var closeGuard = installSection.LastIndexOf("Call ReleaseInstallDesktopGuard", StringComparison.Ordinal);
Check("a default-path data reset keeps the boot publisher idle until the old credentials and data are cleared",
    acquireGuard >= 0 && acquireGuard < swapPayload && swapPayload < deleteData && deleteData < closeGuard
    && installSection.Contains("Call AcquireDesktopGuard\n  StrCpy $InstallDesktopGuard $0")
    && Regex.IsMatch(installSection, @"(?s)\$\{If\} \$DeleteData == ""1""\s+\$\{AndIf\} \$INSTDIR == ""\$PROGRAMFILES64\\Sentinel""[^\$]*StrCpy \$ClearBootPublicationArg ""-ClearBootPublication""")
    && installSection.Contains("-BootAction \"$InstallBootAction\" $ClearBootPublicationArg")
    && nsi.Contains("CloseHandle(p $InstallDesktopGuard)")
    && bootService.Contains("!BootPublication.DesktopRunning() && BootPublication.Read()"));
Check("the service switch is part of the installer transaction before writing upgrade registration",
    Regex.IsMatch(installSection, @"(?s)-BootAction ""\$InstallBootAction"".*?\$\{If\} \$0 != ""0"".*?Abort.*?WriteUninstaller")
    && !nsi.Contains(@"!insertmacro ApplyBootStatus Register"));
Check("uninstaller holds the desktop guard before clearing boot publication and reports remaining files",
    Regex.IsMatch(uninstallSection, @"(?s)Call un.AcquireDesktopGuard.*?ApplyBootStatus Remove.*?ClearErrors\s+RMDir /r ""\$INSTDIR""\s+\$\{If\} \$\{Errors\}.*?Abort")
    && !uninstallSection.Contains("taskkill") && nsi.Contains(@"Global\Sentinel.App.SingleInstance"));
Check("finish-page launch runs the Web and monitoring checks for upgrades",
    nsi.Contains("!define MUI_FINISHPAGE_RUN_FUNCTION LaunchSentinel")
    && Regex.IsMatch(nsi, @"(?ms)^Function LaunchSentinel\n.*?\$UpgradeInstall == ""1"".*?--verify-upgrade.*?^FunctionEnd$"));
string Function(string name) => Regex.Match(nsi, $@"(?ms)^Function {Regex.Escape(name)}\n(.*?)^FunctionEnd$").Groups[1].Value;
Check("the options page presents and saves the two startup choices independently",
    nsi.Contains("Page custom InstallOptionsCreate SaveInstallOptions")
    && Function("InstallOptionsCreate").Contains("InstallSectionOption ${SEC_STARTUP} $StartupChoice")
    && Function("InstallOptionsCreate").Contains("${NSD_SetState} $BootChoice $EnableBootService")
    && Function("OnInstallOptionClick").Contains("Call SaveInstallOptions")
    && !Function("SaveInstallOptions").Contains("Pop $0")
    && Function("SaveInstallOptions").Contains("SaveInstallOption $StartupChoice ${SEC_STARTUP}")
    && Function("SaveInstallOptions").Contains("${NSD_GetState} $BootChoice $EnableBootService")
    && Regex.IsMatch(Function("SelectBootAction"), @"(?s)\$EnableBootService == \$\{BST_CHECKED\}.*?\$InstallBootAction ""Register"".*?\$InstallBootAction ""Remove""")
    && !nsi.Contains("${SEC_BOOT}")
    && installSection.Contains("\"BootServiceRequested\" $EnableBootService"));
Check("install and uninstall initialize data retention", Function(".onInit").Contains("StrCpy $DeleteData \"0\"")
    && Function("un.onInit").Contains("StrCpy $DeleteData \"0\""));
Check("both data deletion sites require explicit selection",
    Regex.Matches(nsi, @"\$\{If\} \$DeleteData == ""1""\n    ClearErrors\n    RMDir /r ""\$\{DATA_DIR\}""").Count == 2
    && Regex.Matches(nsi, @"RMDir /r ""\$\{DATA_DIR\}""").Count == 2);
Check("data page creates both choices and defaults to keep", Function("DataPageCreate").Contains("${NSD_CreateRadioButton}")
    && Function("DataPageCreate").Contains("${Else}\n    ${NSD_Check} $DataRadioKeep"));
Check("installer deletion requires confirmation", Function("DataPageLeave").Contains("${NSD_GetState} $DataRadioRemove")
    && Regex.IsMatch(Function("DataPageLeave"), @"IDYES \+2\n    Abort\n    StrCpy \$DeleteData ""1"""));
Check("silent uninstall skips deletion prompt", Regex.IsMatch(Function("un.onInit"),
    @"(?s)StrCpy \$DeleteData ""0""\n  \$\{IfNot\} \$\{Silent\}\n    MessageBox .*IDNO \+2\n    StrCpy \$DeleteData ""1""\n  \$\{EndIf\}"));
Check("overlapping directory guard precedes uninstall choices", Function("un.onInit").Contains(
    "!insertmacro RejectDirectoryAncestor \"$INSTDIR\" \"${DATA_DIR}\"\n  !insertmacro RejectDirectoryAncestor \"${DATA_DIR}\" \"$INSTDIR\"\n  StrCpy $DeleteData"));
Check("overlapping directory guard precedes install side effects", nsi.Contains(
    "Section \"-Sentinel\" SEC_MAIN\n  !insertmacro RejectDirectoryAncestor \"$INSTDIR\" \"${DATA_DIR}\"\n  !insertmacro RejectDirectoryAncestor \"${DATA_DIR}\" \"$INSTDIR\""));
Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped={skipped}");
Environment.ExitCode = failed == 0 ? 0 : 1;

sealed class CaptureLogSink(System.Collections.Concurrent.ConcurrentQueue<Serilog.Events.LogEvent> events) : Serilog.Core.ILogEventSink
{
    public void Emit(Serilog.Events.LogEvent logEvent) => events.Enqueue(logEvent);
}

sealed class TrackedDisposeStream : MemoryStream
{
    private int _disposed;
    public bool Disposed => Volatile.Read(ref _disposed) != 0;
    protected override void Dispose(bool disposing)
    {
        Interlocked.Exchange(ref _disposed, 1);
        base.Dispose(disposing);
    }
}
