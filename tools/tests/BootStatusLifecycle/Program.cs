using System.Net;
using System.Net.Http;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Monitor.App;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Services;

var assembly = typeof(App).Assembly;
const BindingFlags internalStatic = BindingFlags.NonPublic | BindingFlags.Static;
int passed = 0, failed = 0;
void Check(string name, bool ok)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
}

var publicationType = assembly.GetType("Monitor.App.Services.BootPublication", true)!;
var serviceType = assembly.GetType("Monitor.App.Services.BootStatusService", true)!;
var createOrigin = serviceType.GetMethod("CreateOrigin", internalStatic)!;
var acquire = publicationType.GetMethod("TryAcquireOrigin", internalStatic)!;
var directory = Directory.CreateTempSubdirectory("sentinel-boot-fixture-");
try
{
    var lease = (FileStream?)acquire.Invoke(null, [directory.FullName]);
    using (lease)
        Check("the boot and desktop origins cannot hold the same lease", lease != null && acquire.Invoke(null, [directory.FullName]) == null);
    using var next = (FileStream?)acquire.Invoke(null, [directory.FullName]);
    Check("the next origin takes the lease after release", next != null);
}
finally { directory.Delete(recursive: true); }

var tokenMethod = typeof(TunnelService).GetMethod("BootTokenFromCredentials", internalStatic)!;
var snapshotMethod = typeof(TunnelService).GetMethod("GetBootPublication", internalStatic)!;
const string tunnelId = "00000000-1111-2222-3333-444444444444";
using var sample = JsonDocument.Parse("""
    { "AccountTag": "fixture-account", "TunnelSecret": "Zml4dHVyZQ==", "TunnelID": "00000000-1111-2222-3333-444444444444" }
    """);
var token = (string)tokenMethod.Invoke(null, [sample.RootElement, tunnelId])!;
using var decoded = JsonDocument.Parse(Convert.FromBase64String(token));
Check("named-tunnel boot credentials retain the account, tunnel ID and secret",
    decoded.RootElement.GetProperty("a").GetString() == "fixture-account"
    && decoded.RootElement.GetProperty("t").GetString() == tunnelId
    && decoded.RootElement.GetProperty("s").GetString() == "Zml4dHVyZQ==");
Check("a credential for a different tunnel is rejected",
    (string?)tokenMethod.Invoke(null, [sample.RootElement, Guid.NewGuid().ToString()]) == "");
var settings = new AppSettings
{
    TunnelEnabled = true, WebServerEnabled = true, AdminPasswordHash = "fixture-hash",
    CloudflareHostname = "fixture.example.com", CloudflareTunnelId = tunnelId, CloudflareTunnelToken = token
};
var snapshot = snapshotMethod.Invoke(null, [settings])!;
Check("a matching, already authorized fixed hostname can seed the boot publication", snapshot != null);
var gateType = publicationType.GetNestedType("PublicationGate", BindingFlags.NonPublic)!;
bool Allows()
{
    var gate = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings), gateType);
    return (bool)gateType.GetMethod("Allows")!.Invoke(gate, [snapshot])!;
}
Check("runtime startup accepts the matching enabled settings", Allows());
var savedPublication = JsonSerializer.Serialize(snapshot, publicationType);
var protocolProperty = publicationType.GetProperty("Protocol")!;
var legacy = System.Text.Json.Nodes.JsonNode.Parse(savedPublication)!.AsObject();
legacy.Remove("Protocol");
var legacySnapshot = JsonSerializer.Deserialize(legacy.ToJsonString(), publicationType);
Check("legacy boot snapshots default to automatic protocol", (string?)protocolProperty.GetValue(legacySnapshot) == "auto");
settings.CloudflareProtocol = "http2";
var http2Snapshot = snapshotMethod.Invoke(null, [settings]);
var roundTrip = JsonSerializer.Deserialize(JsonSerializer.Serialize(http2Snapshot, publicationType), publicationType);
Check("HTTP/2 survives the unattended boot snapshot JSON round trip",
    (string?)protocolProperty.GetValue(roundTrip) == "http2");
Check("changing the configured protocol invalidates an older boot snapshot", !Allows());
settings.CloudflareProtocol = "auto";
bool KeepsSaved()
{
    var gate = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings), gateType);
    return (bool)gateType.GetMethod("RetainsSavedPublication")!.Invoke(gate, [savedPublication])!;
}
settings.CloudflareTunnelToken = "";
Check("an account without its own credentials can preserve an existing matching boot publication", KeepsSaved());
settings.StoredCloudflareToken = "dpapi-user:AA==";
Check("unreadable DPAPI ciphertext still permits the matching saved boot publication",
    snapshotMethod.Invoke(null, [settings]) == null && KeepsSaved());
settings.WebServerPort = 8099;
Check("unreadable DPAPI ciphertext never preserves an outdated boot publication",
    snapshotMethod.Invoke(null, [settings]) == null && !KeepsSaved());
settings.WebServerPort = 8080;
settings.CloudflareTunnelToken = "";
var pending = publicationType.GetMethod("IsPendingDeletion", internalStatic)!;
Check("boot service discovery rejects a registry entry marked for deletion",
    (bool)pending.Invoke(null, [1])! && !(bool)pending.Invoke(null, [0])! && !(bool)pending.Invoke(null, [null])!);
Check("boot entry discovery is inert with an old assembly or incompatible reflected types",
    Monitor.BootHost.BootEntryPoint.Find(() => typeof(string).Assembly) == null
    && Monitor.BootHost.BootEntryPoint.Find(() => throw new TypeLoadException()) == null
    && Monitor.BootHost.BootEntryPoint.Find(() => throw new ReflectionTypeLoadException([], [])) == null
    && Monitor.BootHost.BootEntryPoint.Find(() => assembly) != null);
var localSnapshot = Activator.CreateInstance(publicationType,
    [8080, "fixture.example.com", tunnelId, "", settings.InstallationId, sample.RootElement.GetRawText()])!;
var valid = publicationType.GetProperty("IsValid", BindingFlags.NonPublic | BindingFlags.Instance)!;
Check("locally managed credential JSON can be stored without replacing it with a token",
    (bool)valid.GetValue(localSnapshot)! &&
    (string?)publicationType.GetProperty("Token")!.GetValue(localSnapshot) == "");
settings.WebServerPort = 8099;
Check("an outdated snapshot cannot bind a former web port", !Allows() && !KeepsSaved());
settings.WebServerPort = 8080;
settings.CloudflareUseQuickTunnel = true;
Check("random-address mode cannot silently start the old named tunnel",
    !Allows() && snapshotMethod.Invoke(null, [settings]) == null);
settings.CloudflareUseQuickTunnel = false;
settings.TunnelEnabled = false;
Check("an old protected credential cannot reopen disabled public publishing", !Allows() && !KeepsSaved());

var info = new WebServerInfo();
int port;
await using (var origin = (WebApplication)createOrigin.Invoke(null, [0, info])!)
{
    await origin.StartAsync();
    var address = origin.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    port = new Uri(address).Port;
    using var client = new HttpClient { BaseAddress = new Uri(address) };
    Check("the boot origin listens only on loopback", new Uri(address).IsLoopback);
    using var favicon = await client.GetAsync("/favicon.ico");
    var iconBytes = await favicon.Content.ReadAsByteArrayAsync();
    Check("the boot origin serves the packaged PNG favicon", favicon.StatusCode == HttpStatusCode.OK
        && favicon.Content.Headers.ContentType?.MediaType == "image/png"
        && iconBytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
        && iconBytes.SequenceEqual(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "wwwroot", "icons", "sentinel.png"))));
    using var font = await client.GetAsync("/fonts/geist-mono-latin.woff2");
    using var unknownFont = await client.GetAsync("/fonts/unknown.woff2");
    Check("the boot origin serves the packaged font and rejects names outside the allowlist",
        font.StatusCode == HttpStatusCode.OK && font.Content.Headers.ContentType?.MediaType == "font/woff2"
        && unknownFont.StatusCode == HttpStatusCode.NotFound);
    using var page = await client.GetAsync("/status");
    var html = await page.Content.ReadAsStringAsync();
    var csp = page.Headers.GetValues("Content-Security-Policy").Single();
    var nonce = Regex.Match(csp, @"script-src 'nonce-([A-Za-z0-9+/=]+)'").Groups[1].Value;
    Check("the boot status page authorizes its inline script and style with the response nonce",
        page.StatusCode == HttpStatusCode.OK && nonce.Length > 0 && csp.Contains($"style-src 'nonce-{nonce}'")
        && html.Contains($"<script nonce=\"{nonce}\">") && html.Contains($"<style nonce=\"{nonce}\">"));
    foreach (var route in new[] { "/status", "/api/status/public", "/api/remote/sessions/public" })
    {
        using var secured = await client.GetAsync(route);
        string Header(string name) => secured.Headers.TryGetValues(name, out var values) ? values.Single() : "";
        Check($"the boot origin serves {route} with the security headers",
            secured.StatusCode == HttpStatusCode.OK && Header("X-Content-Type-Options") == "nosniff"
            && Header("Referrer-Policy") == "strict-origin-when-cross-origin" && Header("X-Frame-Options") == "DENY"
            && Header("Content-Security-Policy").Contains("frame-ancestors 'none'"));
    }
    Check("the boot origin renders online with availability explicitly unknown",
        page.Headers.CacheControl?.NoStore == true && html.Contains("id=\"label\">设备在线 · 状态待确认</span>")
        && html.Contains("id=\"adminEntry\" hidden"));
    using var payload = JsonDocument.Parse(await client.GetStringAsync("/api/status/public"));
    Check("polling cannot turn an unobserved machine into available",
        payload.RootElement.GetProperty("computer_status").GetString() == "unknown"
        && payload.RootElement.GetProperty("connection_state").GetString() == "unknown"
        && payload.RootElement.GetProperty("remote_control").GetProperty("status").GetString() == "awaiting_desktop");
    using var health = JsonDocument.Parse(await client.GetStringAsync("/api/public/health"));
    Check("Cloudflare health checks can distinguish this exact boot origin",
        health.RootElement.GetProperty("instance_id").GetString() == info.InstanceId);
    using var auth = await client.PostAsync("/api/auth", null);
    using var maintenance = await client.GetAsync("/api/admin/devices/maintenance");
    using var history = JsonDocument.Parse(await client.GetStringAsync("/api/remote/sessions/public"));
    Check("the boot origin has no auth or admin surface and serves no recorded history",
        auth.StatusCode == HttpStatusCode.NotFound && maintenance.StatusCode == HttpStatusCode.NotFound
        && history.RootElement.GetProperty("sessions").GetArrayLength() == 0);
    await origin.StopAsync();
}
await using (var successor = (WebApplication)createOrigin.Invoke(null, [port, new WebServerInfo()])!)
{
    await successor.StartAsync();
    using var client = new HttpClient();
    Check("once the boot origin stops, a second host can take the same port",
        (await client.GetAsync($"http://127.0.0.1:{port}/status")).IsSuccessStatusCode);
    await successor.StopAsync();
}

var releaseType = assembly.GetType("Monitor.App.Services.ReleaseCheck", true)!;
var releaseMethod = releaseType.GetMethod("CheckAsync", internalStatic, [typeof(HttpClient), typeof(Version)])!;
async Task<(bool Newer, string Message)> CheckRelease(HttpStatusCode http, string json, Version installed)
{
    using var client = new HttpClient(new ReleaseFixture(http, json));
    var task = (Task)releaseMethod.Invoke(null, [client, installed])!;
    await task;
    var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
    return ((bool)result.GetType().GetProperty("Newer")!.GetValue(result)!,
        (string)result.GetType().GetProperty("Text")!.GetValue(result)!);
}

Check("a missing public release is shown as unavailable rather than up to date",
    (await CheckRelease(HttpStatusCode.NotFound, "", new Version(4, 38))).Message == "目前没有可读取的公开正式版。");
const string stable = """{"draft":false,"prerelease":false,"tag_name":"v4.39","assets":[{"name":"Sentinel-Setup-4.39-x64.exe"}]}""";
Check("the read-only update check accepts a newer stable x64 release",
    (await CheckRelease(HttpStatusCode.OK, stable, new Version(4, 38, 0, 0))).Newer);
Check("release versions with different trailing zeros compare numerically",
    !(await CheckRelease(HttpStatusCode.OK, stable, new Version(4, 39, 0, 0))).Newer);
Check("prereleases and releases without the expected installer are excluded",
    !(await CheckRelease(HttpStatusCode.OK, stable.Replace("\"prerelease\":false", "\"prerelease\":true"), new(4, 38))).Newer
    && !(await CheckRelease(HttpStatusCode.OK, stable.Replace("-x64.exe", "-arm64.exe"), new(4, 38))).Newer);

Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
return failed == 0 ? 0 : 1;

sealed class ReleaseFixture(HttpStatusCode status, string json) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri?.Host != "api.github.com")
            throw new InvalidOperationException("The update check made an unexpected request.");
        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json) });
    }
}
