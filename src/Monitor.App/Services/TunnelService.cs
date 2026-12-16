using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.RegularExpressions;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.Security;
using Serilog;

namespace Monitor.App.Services;

public class TunnelService : IDisposable
{
    private readonly AppSettings _settings;
    private readonly WebServerInfo _webInfo;
    private readonly BootPublication? _boot;
    private readonly object _healthLock = new();
    private readonly object _opLock = new();
    private Process? _process;
    private volatile string? _publicUrl;
    private volatile string? _configuredUrl;
    private volatile bool _publicReady;
    private volatile bool _running;
    private volatile bool _configuring;
    private string? _error;
    private string? _warning;
    private readonly HashSet<int> _activeConnIndices = [];
    private string? _activeProtocol;
    private string? _probeError;
    private string? _failureCategory;
    private string? _lastVerifiedUrl;
    private int _consecutiveFailures;
    private DateTime? _firstFailureAt;
    private DateTime? _lastSuccessfulAt;
    private readonly Stopwatch _edgeOutage = new();
    private int _edgeFailures;
    private DateTime? _lastHealthCheckAt;
    private DateTime? _lastHealthySinceUtc;
    private DateTime? _lastAutoReconnectUtc;
    private readonly Queue<DateTime> _recentAutoReconnectsUtc = new();
    private int _autoReconnectAttempts;
    private bool _autoReconnectRequested;
    private bool _probing;
    private bool _edgeUpProbeFailed;
    private bool _everVerified;
    private bool _outageConfirmed;
    private long _healthGeneration;
    private CancellationTokenSource? _healthMonitorCts;
    private long _probeSequence;
    private IPAddress? _lastGoodProbeAddress;
    private IPAddress? _lastFailedProbeAddress;
    private TaskCompletionSource _firstEdgeConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _probeNowSignal = new(0, 1);
    private CancellationTokenSource? _cts;
    private readonly CancellationTokenSource _shutdownCts = new();
    private CancellationTokenSource? _configCts;
    private Task? _configTask;
    private long _opGeneration;
    private volatile bool _shuttingDown;
    private Task? _runTask;
    private Task? _quickHealthTask;

    // Test seams (production uses defaults)
    internal Func<string, CancellationToken, Task<TunnelProbeResult>>? ProbeOverride { get; set; }
    internal Func<string, CancellationToken, Task<IPAddress[]>>? DnsResolverOverride { get; set; }
    internal Func<IPAddress, int, CancellationToken, Task<Stream>>? SocketConnectOverride { get; set; }
    internal Action? AutoReconnectHook { get; set; }
    internal TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(12);
    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(8);
    internal TimeSpan ConnectStaggerDelay { get; set; } = TimeSpan.FromMilliseconds(300);
    internal TimeSpan HealthyProbeInterval { get; set; } = TimeSpan.FromSeconds(10);
    internal TimeSpan RecheckProbeInterval { get; set; } = TimeSpan.FromSeconds(3);
    internal TimeSpan UnhealthyProbeInterval { get; set; } = TimeSpan.FromSeconds(5);
    internal TimeSpan MaxUnhealthyProbeInterval { get; set; } = TimeSpan.FromSeconds(15);
    internal TimeSpan ReconnectOutageThreshold { get; set; } = TimeSpan.FromSeconds(90);
    internal int ReconnectFailureThreshold { get; set; } = 6;
    internal TimeSpan ReconnectBaseCooldown { get; set; } = TimeSpan.FromMinutes(3);
    internal TimeSpan ReconnectHealthyResetDuration { get; set; } = TimeSpan.FromMinutes(10);
    internal int MaxAutoReconnectsPerHour { get; set; } = 3;

    private static readonly HttpRequestOptionsKey<ProbeAttemptMetrics> ProbeMetricsKey = new("Sentinel.ProbeMetrics");

    public string? PublicUrl => _publicUrl;
    public bool IsRunning => _running;
    public int? ProxyProcessId
    {
        get
        {
            try { return _running ? _process?.Id : null; }
            catch (InvalidOperationException) { return null; }
        }
    }
    public string Mode => _settings.TunnelMode;

    public TunnelService(AppSettings settings, WebServerInfo webInfo)
    {
        _settings = settings;
        _webInfo = webInfo;
    }

    internal TunnelService(AppSettings settings, WebServerInfo webInfo, BootPublication boot)
        : this(settings, webInfo) => _boot = boot;

    internal bool BootConnectorStopped => _runTask?.IsCompleted != false;

    internal static BootPublication? GetBootPublication(AppSettings settings)
    {
        if (!BootPublication.PublicationGate.From(settings).HasFixedPublication)
            return null;

        string token;
        try { token = settings.CloudflareTunnelToken; }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException)
        {
            return null;
        }
        var credentialsPath = GetCredentialsFile(settings.CloudflareTunnelId);
        var localCredentials = string.IsNullOrEmpty(token) && File.Exists(credentialsPath)
            ? File.ReadAllText(credentialsPath) : null;

        var publication = new BootPublication(settings.WebServerPort, settings.CloudflareHostname,
            settings.CloudflareTunnelId, token, settings.InstallationId, localCredentials)
        {
            Protocol = settings.CloudflareProtocol
        };
        return publication.IsValid ? publication : null;
    }

    internal static string BootTokenFromCredentials(JsonElement credentials, string tunnelId)
    {
        if (!credentials.TryGetProperty("AccountTag", out var account) || account.ValueKind != JsonValueKind.String
            || !credentials.TryGetProperty("TunnelSecret", out var secret) || secret.ValueKind != JsonValueKind.String
            || !credentials.TryGetProperty("TunnelID", out var id) || id.ValueKind != JsonValueKind.String
            || !string.Equals(id.GetString(), tunnelId, StringComparison.OrdinalIgnoreCase))
            return "";
        var values = new Dictionary<string, string?> { ["a"] = account.GetString(), ["s"] = secret.GetString(), ["t"] = tunnelId };
        if (credentials.TryGetProperty("Endpoint", out var endpoint) && endpoint.ValueKind == JsonValueKind.String)
            values["e"] = endpoint.GetString();
        return Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(values));
    }

    internal static bool IsLocallyManagedCredentials(string json, string tunnelId)
    {
        using var credentials = JsonDocument.Parse(json);
        return credentials.RootElement.ValueKind == JsonValueKind.Object
            && IsNamedTunnelToken(BootTokenFromCredentials(credentials.RootElement, tunnelId), tunnelId);
    }

    internal static bool IsNamedTunnelToken(string token, string tunnelId) =>
        !string.IsNullOrWhiteSpace(token) && ExtractTunnelToken(token, tunnelId) == token;

    public string? GetPublicUrl()
    {
        var url = _publicUrl;
        if (url != null && !url.StartsWith("https://"))
            url = "https://" + url;
        return url;
    }

    public TunnelStatus GetStatus()
    {
        lock (_healthLock)
        {
            return new TunnelStatus
            {
                Running = _running,
                Configuring = _configuring,
                PublicUrl = _publicUrl,
                ConfiguredUrl = _configuredUrl,
                PublicReady = _publicReady,
                Mode = _settings.TunnelMode,
                Error = _error,
                Warning = _warning,
                ActiveConnections = _activeConnIndices.Count,
                ActiveProtocol = _activeProtocol,
                HealthState = ComputeHealthStateLocked(),
                ProbeError = _probeError,
                FailureCategory = _failureCategory,
                LastVerifiedUrl = _lastVerifiedUrl,
                ConsecutiveFailures = _consecutiveFailures,
                FirstFailureAt = _firstFailureAt,
                LastSuccessfulAt = _lastSuccessfulAt,
                LastHealthCheckAt = _lastHealthCheckAt,
                Probing = _probing
            };
        }
    }

    private string ComputeHealthStateLocked() =>
        _error != null ? "error"
        : _publicReady ? "connected"
        : _everVerified && !_outageConfirmed && _consecutiveFailures > 0 && _running ? "rechecking"
        : _edgeUpProbeFailed && _activeConnIndices.Count > 0 ? "tunnel_up_probe_failed"
        : _configuring || _running || _runTask is { IsCompleted: false } ? "starting"
        : "idle";

    public static string GetOriginCertPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cloudflared", "cert.pem");

    public static bool HasCloudflareOriginCert() => File.Exists(GetOriginCertPath());

    public bool HasSavedFixedTunnelConfig() =>
        !string.IsNullOrWhiteSpace(_settings.CloudflareHostname)
        && !string.IsNullOrWhiteSpace(_settings.CloudflareTunnelId)
        && !string.IsNullOrWhiteSpace(_settings.CloudflareTunnelName);

    public Task<bool> CheckPublicHealthNowAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_healthLock)
        {
            if (!_running) return Task.FromResult(false);
            if (_probeNowSignal.CurrentCount == 0) _probeNowSignal.Release();
            return Task.FromResult(true);
        }
    }

    private (long Gen, CancellationTokenSource Cts, TaskCompletionSource Done)? BeginConfigOperation(CancellationToken externalCt)
    {
        lock (_opLock)
        {
            if (_shuttingDown)
                return null;
            _opGeneration++;
            try { _configCts?.Cancel(); } catch { }
            var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt, _shutdownCts.Token);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _configCts = cts;
            _configTask = done.Task;
            _configuring = true;
            return (_opGeneration, cts, done);
        }
    }

    private void EndConfigOperation(long gen, CancellationTokenSource cts, TaskCompletionSource done)
    {
        lock (_opLock)
        {
            if (_opGeneration == gen)
            {
                _configCts = null;
                _configTask = null;
                _configuring = false;
            }
        }
        done.TrySetResult();
        cts.Dispose();
    }

    private bool IsOperationCurrent(long gen, CancellationTokenSource cts)
    {
        lock (_opLock)
            return !_shuttingDown && _opGeneration == gen && !cts.IsCancellationRequested;
    }

    public async Task<TunnelSetupResult> StartCloudflareLoginAsync(CancellationToken ct = default, IProgress<string>? progress = null)
    {
        CancellationTokenSource loginCts;
        lock (_opLock)
        {
            if (_shuttingDown)
                return TunnelSetupResult.Fail("程序正在关闭或重置，公网发布配置已取消。");
            loginCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        }

        using (loginCts)
        {
            var path = ResolveCloudflaredPath();
            if (path == null)
                return TunnelSetupResult.Fail("没有找到 cloudflared.exe，请先把它放到软件目录或加入 PATH。");

            var result = await RunCloudflaredCommandAsync(path, "tunnel login", TimeSpan.FromMinutes(5), loginCts.Token, progress).ConfigureAwait(false);
            if (result.Output.Contains("existing certificate", StringComparison.OrdinalIgnoreCase))
                return TunnelSetupResult.Ok("本机已有 Cloudflare 授权证书，未重新打开浏览器。可直接配置；若授权失效，请更换证书后重新授权。");
            return result.Success
                ? TunnelSetupResult.Ok("Cloudflare 授权已完成，可以继续配置固定域名。")
                : TunnelSetupResult.Fail("Cloudflare 授权失败：" + result.Output);
        }
    }

    public async Task<TunnelSetupResult> ConfigureCloudflareNamedTunnelAsync(string hostname, CancellationToken ct = default, IProgress<string>? progress = null, bool isolate = false)
    {
        var publicationError = GetPublicationError();
        if (publicationError != null)
            return TunnelSetupResult.Fail(publicationError);

        var op = BeginConfigOperation(ct);
        if (op == null)
            return TunnelSetupResult.Fail("程序正在关闭或重置，公网发布配置已取消。");
        var (opGen, opCts, opDone) = op.Value;
        try
        {
            var webError = await WaitForWebAsync(opCts.Token).ConfigureAwait(false);
            if (webError != null) return TunnelSetupResult.Fail(webError);
            if (!IsOperationCurrent(opGen, opCts)) return TunnelSetupResult.Fail("公网发布配置已取消。");

            hostname = hostname.Trim().ToLowerInvariant();
            if (Uri.CheckHostName(hostname) != UriHostNameType.Dns || !hostname.Contains('.'))
                return TunnelSetupResult.Fail("请输入完整子域名，例如 monitor.fanghaiz.top。");

            if (isolate && !string.IsNullOrWhiteSpace(_settings.CloudflareHostname)
                && string.Equals(hostname, _settings.CloudflareHostname.Trim(), StringComparison.OrdinalIgnoreCase))
                return TunnelSetupResult.Fail("创建独立隧道时请填写尚未绑定的新子域名，或先在 Cloudflare 删除原域名的旧解析记录。");

            var path = ResolveCloudflaredPath();
            if (path == null)
                return TunnelSetupResult.Fail("没有找到 cloudflared.exe，请先把它放到软件目录或加入 PATH。");

            var reuseSaved = !isolate && !string.IsNullOrWhiteSpace(_settings.CloudflareTunnelId);
            var tunnelName = reuseSaved ? _settings.CloudflareTunnelName.Trim() : GetDeviceTunnelName();

            progress?.Report("正在查询 Cloudflare 隧道…");
            var list = await RunCloudflaredCommandAsync(path, "tunnel list", TimeSpan.FromMinutes(1), opCts.Token).ConfigureAwait(false);
            if (!IsOperationCurrent(opGen, opCts)) return TunnelSetupResult.Fail("公网发布配置已取消。");
            if (!list.Success)
                return TunnelSetupResult.Fail("查询 Cloudflare 隧道失败，请检查授权和网络：" + list.Output);
            var pattern = @"(?im)^([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\s+"
                + Regex.Escape(tunnelName) + @"\s+";
            var tunnelId = Regex.Match(list.Output, pattern).Groups[1].Value;
            if (!string.IsNullOrWhiteSpace(tunnelId) && reuseSaved
                && !string.Equals(tunnelId, _settings.CloudflareTunnelId, StringComparison.OrdinalIgnoreCase))
                return TunnelSetupResult.Fail("同名隧道与本机记录不一致，请检查 Cloudflare 授权，或选择为本机创建独立隧道。");
            if (!string.IsNullOrWhiteSpace(tunnelId) && !reuseSaved && !File.Exists(GetCredentialsFile(tunnelId)))
                return TunnelSetupResult.Fail("独立隧道名称已存在但本机没有对应凭据，未自动复用。请联系管理员检查 Cloudflare 隧道。");
            if (string.IsNullOrWhiteSpace(tunnelId))
            {
                if (reuseSaved)
                    return TunnelSetupResult.Fail("当前账号中未找到本机保存的隧道，请检查授权，或选择为本机创建独立隧道。");
                progress?.Report("正在创建隧道…");
                var create = await RunCloudflaredCommandAsync(path, $"tunnel create {tunnelName}", TimeSpan.FromMinutes(2), opCts.Token).ConfigureAwait(false);
                if (!IsOperationCurrent(opGen, opCts)) return TunnelSetupResult.Fail("公网发布配置已取消。");
                if (!create.Success)
                    return TunnelSetupResult.Fail("创建 Cloudflare 隧道失败：" + create.Output);

                tunnelId = ExtractTunnelId(create.Output);
                if (string.IsNullOrWhiteSpace(tunnelId))
                    return TunnelSetupResult.Fail("创建成功，但没有读到 tunnel id。请检查 cloudflared 输出。");
            }

            var credentialsFile = GetCredentialsFile(tunnelId);
            var token = string.Empty;
            if (!File.Exists(credentialsFile))
            {
                progress?.Report("正在获取隧道凭据…");
                var tokenResult = await RunCloudflaredCommandAsync(path, $"tunnel token {tunnelName}", TimeSpan.FromMinutes(1), opCts.Token).ConfigureAwait(false);
                if (!IsOperationCurrent(opGen, opCts)) return TunnelSetupResult.Fail("公网发布配置已取消。");
                if (!tokenResult.Success)
                    return TunnelSetupResult.Fail("读取隧道凭据失败：" +
                        Regex.Replace(tokenResult.Output, @"eyJ[A-Za-z0-9+/_=.\-]+", "[隧道凭据已隐藏]"));
                token = ExtractTunnelToken(tokenResult.Output, tunnelId);
                if (string.IsNullOrWhiteSpace(token))
                    return TunnelSetupResult.Fail("未取得与当前隧道匹配的有效凭据。请重新授权后再配置，不要手工截取或补齐 token。");
            }

            progress?.Report("正在绑定域名…");
            var route = await RunCloudflaredCommandAsync(path, $"tunnel route dns {tunnelName} {hostname}", TimeSpan.FromMinutes(2), opCts.Token).ConfigureAwait(false);
            if (!IsOperationCurrent(opGen, opCts)) return TunnelSetupResult.Fail("公网发布配置已取消。");
            if (!route.Success)
                return TunnelSetupResult.Fail("绑定域名失败：" + route.Output);

            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            if (!IsOperationCurrent(opGen, opCts)) return TunnelSetupResult.Fail("公网发布配置已取消。");

            WriteCloudflaredConfig(tunnelId, hostname, File.Exists(credentialsFile) ? credentialsFile : null);

            _settings.TunnelEnabled = true;
            _settings.TunnelMode = "cloudflared";
            _settings.TunnelCloudflaredPath = path;
            _settings.CloudflareTunnelName = tunnelName;
            _settings.CloudflareTunnelId = tunnelId;
            _settings.CloudflareHostname = hostname;
            _settings.CloudflareUseQuickTunnel = false;
            _settings.CloudflareTunnelToken = token ?? "";
            _settings.Save();

            if (!StartConfiguredTunnel(opGen, opCts))
                return TunnelSetupResult.Fail("公网发布配置已取消。");

            return TunnelSetupResult.Ok("固定域名已配置，正在启动公网发布。", "https://" + hostname);
        }
        catch (OperationCanceledException) when (opCts.IsCancellationRequested)
        {
            return TunnelSetupResult.Fail("公网发布配置已取消。");
        }
        finally
        {
            EndConfigOperation(opGen, opCts, opDone);
        }
    }

    private string GetDeviceTunnelName()
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            _settings.InstallationId + "|" + Environment.MachineName));
        return "sentinel-" + Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    public async Task<TunnelSetupResult> StartQuickTunnelAsync()
    {
        var error = GetPublicationError();
        if (error != null) return TunnelSetupResult.Fail(error);

        var op = BeginConfigOperation(CancellationToken.None);
        if (op == null)
            return TunnelSetupResult.Fail("程序正在关闭或重置，公网发布配置已取消。");
        var (opGen, opCts, opDone) = op.Value;
        try
        {
            var webError = await WaitForWebAsync(opCts.Token).ConfigureAwait(false);
            if (webError != null) return TunnelSetupResult.Fail(webError);
            if (!IsOperationCurrent(opGen, opCts)) return TunnelSetupResult.Fail("公网发布配置已取消。");
            var path = ResolveCloudflaredPath();
            if (path == null) return TunnelSetupResult.Fail("没有找到 cloudflared.exe，请检查安装。");
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            if (!IsOperationCurrent(opGen, opCts)) return TunnelSetupResult.Fail("公网发布配置已取消。");
            _settings.TunnelEnabled = true;
            _settings.TunnelMode = "cloudflared";
            _settings.TunnelCloudflaredPath = path;
            _settings.CloudflareUseQuickTunnel = true;
            _settings.Save();
            if (!StartConfiguredTunnel(opGen, opCts))
                return TunnelSetupResult.Fail("公网发布配置已取消。");
            return TunnelSetupResult.Ok("正在申请随机地址并检查连接。");
        }
        catch (OperationCanceledException) when (opCts.IsCancellationRequested)
        {
            return TunnelSetupResult.Fail("公网发布配置已取消。");
        }
        finally
        {
            EndConfigOperation(opGen, opCts, opDone);
        }
    }

    public async Task<TunnelSetupResult> RestartTunnelAsync(string? protocolOverride = null)
    {
        var publicationError = GetPublicationError();
        if (publicationError != null) return TunnelSetupResult.Fail(publicationError);
        if (!_settings.CloudflareUseQuickTunnel && !HasSavedFixedTunnelConfig())
            return TunnelSetupResult.Fail("尚未配置固定域名，请先填写域名并配置。");

        var op = BeginConfigOperation(CancellationToken.None);
        if (op == null)
            return TunnelSetupResult.Fail("程序正在关闭或重置，公网发布配置已取消。");
        var (opGen, opCts, opDone) = op.Value;
        try
        {
            var webError = await WaitForWebAsync(opCts.Token).ConfigureAwait(false);
            if (webError != null) return TunnelSetupResult.Fail(webError);
            if (!IsOperationCurrent(opGen, opCts)) return TunnelSetupResult.Fail("公网发布配置已取消。");
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            if (!IsOperationCurrent(opGen, opCts)) return TunnelSetupResult.Fail("公网发布配置已取消。");

            var protocol = protocolOverride is "auto" or "http2" ? protocolOverride : _settings.CloudflareProtocol;
            if (_settings.CloudflareProtocol != protocol || !_settings.TunnelEnabled || _settings.TunnelMode != "cloudflared")
            {
                var previous = (_settings.CloudflareProtocol, _settings.TunnelEnabled, _settings.TunnelMode);
                _settings.CloudflareProtocol = protocol;
                _settings.TunnelEnabled = true;
                _settings.TunnelMode = "cloudflared";
                try
                {
                    _settings.Save();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    (_settings.CloudflareProtocol, _settings.TunnelEnabled, _settings.TunnelMode) = previous;
                    Log.Warning(ex, "Could not save tunnel settings before reconnecting");
                    return TunnelSetupResult.Fail("无法保存公网发布设置，请检查配置目录的写入权限。");
                }
            }

            if (!StartConfiguredTunnel(opGen, opCts))
                return TunnelSetupResult.Fail("公网发布配置已取消。");
            lock (_healthLock)
            {
                if (_runTask is { IsCompletedSuccessfully: true } && _error != null)
                    return TunnelSetupResult.Fail(_error);
            }
            return TunnelSetupResult.Ok("正在重新连接公网隧道。");
        }
        catch (OperationCanceledException) when (opCts.IsCancellationRequested)
        {
            return TunnelSetupResult.Fail("公网发布配置已取消。");
        }
        finally
        {
            EndConfigOperation(opGen, opCts, opDone);
        }
    }

    private bool StartConfiguredTunnel(long generation, CancellationTokenSource operation)
    {
        lock (_opLock)
        {
            if (!IsOperationCurrent(generation, operation)) return false;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            _runTask = RunWithRecoveryAsync(_cts.Token);
            return true;
        }
    }

    public Task StartAsync(CancellationToken ct)
    {
        lock (_opLock)
        {
            if (_shuttingDown || _configuring || !_settings.TunnelEnabled || _runTask is { IsCompleted: false })
                return Task.CompletedTask;

            var publicationError = GetPublicationError();
            if (publicationError != null)
            {
                lock (_healthLock) _error = publicationError;
                Log.Warning("Public tunnel not started: {Reason}", publicationError);
                return Task.CompletedTask;
            }

            Log.Information("TunnelService starting with mode: {Mode}", _settings.TunnelMode);
            _cts?.Dispose();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _runTask = RunWithRecoveryAsync(_cts.Token);
        }
        return Task.CompletedTask;
    }

    private string? GetPublicationError()
    {
        if (!_settings.WebServerEnabled)
            return "请先开启 Web 服务，再配置或启动公网发布。";
        if (_boot == null && !PasswordManager.IsPasswordSet(_settings))
            return "请先设置管理员密码，再配置或启动公网发布。";
        return null;
    }

    private async Task<string?> WaitForWebAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            if (!await _webInfo.WaitForStartupAsync(timeout.Token).ConfigureAwait(false) || !_webInfo.Enabled || _webInfo.Port != _settings.WebServerPort)
                return _webInfo.Error ?? "本机 Web 服务未启动，无法开启公网发布。";
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "等待本机 Web 服务启动超时，请检查端口和日志。";
        }
    }

    private async Task RunWithRecoveryAsync(CancellationToken ct)
    {
        try
        {
            var webError = await WaitForWebAsync(ct);
            if (webError != null) { lock (_healthLock) _error = webError; return; }
            for (var attempt = 0; attempt < 4 && !ct.IsCancellationRequested; attempt++)
            {
                webError = await WaitForWebAsync(ct);
                if (webError != null) { lock (_healthLock) _error = webError; return; }
                var startedAt = DateTime.UtcNow;
                var started = _settings.TunnelMode == "cloudflared"
                    ? await RunCloudflared(ct) : await RunNgrok(ct);
                if (!started || ct.IsCancellationRequested) return;
                if (!_webInfo.Enabled)
                {
                    lock (_healthLock)
                    {
                        _error = _webInfo.Error ?? "本机 Web 服务已停止，公网发布已关闭。";
                        _failureCategory = "local_web_unavailable";
                    }
                    return;
                }
                bool controlledReconnect;
                lock (_healthLock)
                {
                    controlledReconnect = _autoReconnectRequested;
                    _autoReconnectRequested = false;
                }
                if (controlledReconnect)
                {
                    attempt = 0;
                    lock (_healthLock) _warning = "公网隧道正在自动重连…";
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }
                if (DateTime.UtcNow - startedAt > TimeSpan.FromMinutes(1)) attempt = 0;
                if (attempt == 3) return;
                var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
                lock (_healthLock) _warning = $"公网进程意外退出，将在 {delay.TotalSeconds:0} 秒后重试。";
                await Task.Delay(delay, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task CancelInFlightConfigAsync(bool permanentShutdown)
    {
        CancellationTokenSource? cts;
        Task? inflight;
        lock (_opLock)
        {
            if (permanentShutdown)
                _shuttingDown = true;
            _opGeneration++;
            cts = _configCts;
            inflight = _configTask;
            _configuring = false;
        }
        if (permanentShutdown)
        {
            try { _shutdownCts.Cancel(); } catch { }
        }
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (inflight != null)
        {
            try { await inflight.ConfigureAwait(false); } catch { }
        }
    }

    public async Task ShutdownAsync(CancellationToken ct = default)
    {
        await CancelInFlightConfigAsync(permanentShutdown: true).ConfigureAwait(false);
        await StopAsync(ct).ConfigureAwait(false);
    }

    public async Task<TunnelSetupResult> DisableTunnelAsync()
    {
        await CancelInFlightConfigAsync(permanentShutdown: false).ConfigureAwait(false);
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        if (_shuttingDown)
            return TunnelSetupResult.Ok("已停止公网发布，隧道进程已关闭。");

        var previous = _settings.TunnelEnabled;
        _settings.TunnelEnabled = false;
        try
        {
            _settings.Save();
            return TunnelSetupResult.Ok("已停止公网发布，隧道进程已关闭。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _settings.TunnelEnabled = previous;
            Log.Error(ex, "Failed to persist disabled tunnel state");
            return TunnelSetupResult.Fail("已停止当前公网隧道，但保存配置失败，请检查设置目录写入权限。");
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Task? run;
        lock (_opLock)
        {
            _cts?.Cancel();
            run = _runTask;
        }
        if (run != null) await run.ConfigureAwait(false);
        lock (_opLock)
        {
            if (_runTask != run) return;
            _runTask = null;
            ResetHealth();
        }
    }

    private void ResetEdgeOutage()
    {
        _edgeOutage.Reset();
        _edgeFailures = 0;
    }

    private void ResetHealth(string? configuredUrl = null)
    {
        CancellationTokenSource? oldMonitorCts;
        lock (_healthLock)
        {
            _healthGeneration++;
            oldMonitorCts = _healthMonitorCts;
            _healthMonitorCts = null;
            _running = false;
            _publicReady = false;
            _publicUrl = null;
            _lastVerifiedUrl = null;
            _configuredUrl = configuredUrl;
            _error = null;
            _warning = null;
            _probeError = null;
            _failureCategory = null;
            _consecutiveFailures = 0;
            _firstFailureAt = null;
            _lastSuccessfulAt = null;
            _probeSequence = 0;
            _lastGoodProbeAddress = null;
            _lastFailedProbeAddress = null;
            ResetEdgeOutage();
            _lastHealthCheckAt = null;
            _lastHealthySinceUtc = null;
            _probing = false;
            _edgeUpProbeFailed = false;
            _everVerified = false;
            _outageConfirmed = false;
            _activeConnIndices.Clear();
            _activeProtocol = null;
            _firstEdgeConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _probeNowSignal.Wait(0);
        }
        try { oldMonitorCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task<bool> RunCloudflared(CancellationToken ct)
    {
        var hasFixedHostname = !_settings.CloudflareUseQuickTunnel && HasSavedFixedTunnelConfig();
        var configuredUrl = hasFixedHostname ? "https://" + _settings.CloudflareHostname : null;
        ResetHealth(configuredUrl);
        var path = _boot != null ? Path.Combine(BootPublication.InstallDirectory, "cloudflared.exe") : ResolveCloudflaredPath();
        if (path == null || !File.Exists(path))
        {
            lock (_healthLock) _error = $"cloudflared 未找到: {_settings.TunnelCloudflaredPath}";
            Log.Warning("cloudflared not found at {Path}", _settings.TunnelCloudflaredPath);
            return false;
        }

        string tunnelToken;
        try { tunnelToken = _boot?.Token ?? (hasFixedHostname ? _settings.CloudflareTunnelToken : ""); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException)
        {
            lock (_healthLock) _error = "无法解密当前用户的隧道凭据，请重新授权并配置。";
            Log.Warning(ex, "Cannot decrypt Cloudflare tunnel credentials");
            return false;
        }
        if (hasFixedHostname && !string.IsNullOrWhiteSpace(tunnelToken)
            && ExtractTunnelToken(tunnelToken, _settings.CloudflareTunnelId) != tunnelToken)
        {
            lock (_healthLock) _error = "保存的隧道凭据格式无效或与隧道不匹配，请重新点击“配置并启动”获取完整凭据。";
            Log.Warning("Cloudflare tunnel credentials are invalid; reconfigure public publishing");
            return false;
        }
        var localCredentials = _boot?.LocallyManagedCredentials;
        string? credentialsFile = null;
        if (hasFixedHostname && string.IsNullOrWhiteSpace(tunnelToken) && localCredentials is null)
        {
            credentialsFile = GetCredentialsFile(_settings.CloudflareTunnelId);
            if (!File.Exists(credentialsFile))
            {
                lock (_healthLock) _error = "未找到本机隧道凭据文件，请重新授权并点击“保存并启动”重新获取凭据。";
                return false;
            }
        }
        var protocol = AppSettings.NormalizeCloudflareProtocol(_boot?.Protocol ?? _settings.CloudflareProtocol);
        var arguments = hasFixedHostname
            ? (string.IsNullOrWhiteSpace(tunnelToken)
                ? $"tunnel --config \"{GetConfigFile()}\" run {_boot?.TunnelId ?? _settings.CloudflareTunnelName}"
                : $"tunnel --config \"{GetConfigFile()}\" run")
            : $"tunnel --url http://127.0.0.1:{_settings.WebServerPort} --no-autoupdate"
                + (protocol == "http2" ? " --protocol http2" : "");

        var psi = new ProcessStartInfo
        {
            FileName = path,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.Environment.Remove("TUNNEL_TOKEN");
        psi.Environment.Remove("TUNNEL_TOKEN_FILE");
        psi.Environment.Remove("TUNNEL_CRED_CONTENTS");
        psi.Environment.Remove("TUNNEL_CRED_FILE");
        if (hasFixedHostname && !string.IsNullOrWhiteSpace(tunnelToken))
            psi.Environment["TUNNEL_TOKEN"] = tunnelToken;
        if (hasFixedHostname && localCredentials is not null)
            psi.Environment["TUNNEL_CRED_CONTENTS"] = localCredentials;

        var started = false;
        try
        {
            if (hasFixedHostname)
                WriteCloudflaredConfig(_settings.CloudflareTunnelId, _settings.CloudflareHostname, credentialsFile);

            _process = Process.Start(psi)!;
            started = true;
            using var stopWhenCancelled = ct.Register(() => StopOwnedProcess(_process));
            using var stopWhenWebStops = _webInfo.Stopped.Register(() => StopOwnedProcess(_process));
            lock (_healthLock) _running = true;

            var regex = new Regex(@"https://[a-zA-Z0-9\-]+\.trycloudflare\.com");
            using var processCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var processToken = processCts.Token;

            var stdoutTask = ReadCloudflaredOutputAsync(_process.StandardOutput, regex, processToken);
            var stderrTask = ReadCloudflaredOutputAsync(_process.StandardError, regex, processToken);
            Task? healthTask = null;
            long sessionGen;
            lock (_healthLock) sessionGen = _healthGeneration;
            if (configuredUrl != null)
                healthTask = MonitorPublicHealthCoreAsync(configuredUrl, processToken, sessionGen);

            await _process.WaitForExitAsync(CancellationToken.None);
            await processCts.CancelAsync();
            try { await Task.WhenAll(stdoutTask, stderrTask); }
            catch (OperationCanceledException) { }
            if (healthTask != null)
            {
                try { await healthTask; }
                catch (OperationCanceledException) when (processToken.IsCancellationRequested) { }
            }
            Task? quickTask;
            lock (_healthLock)
            {
                quickTask = _quickHealthTask;
                _quickHealthTask = null;
            }
            if (quickTask != null)
            {
                try { await quickTask; }
                catch (OperationCanceledException) when (processToken.IsCancellationRequested) { }
            }
            lock (_healthLock)
            {
                if (!ct.IsCancellationRequested && !_autoReconnectRequested)
                {
                    var exitSummary = $"cloudflared 已退出（退出代码 {_process.ExitCode}），请检查网络和授权。";
                    _error ??= _warning is { } diagnostic ? $"{exitSummary} {diagnostic}" : exitSummary;
                    _failureCategory ??= "process_exited";
                }
            }
        }
        catch (Exception ex)
        {
            StopOwnedProcess(_process);
            Log.Error(ex, "Failed to start cloudflared");
            lock (_healthLock)
            {
                _error = $"cloudflared 启动失败: {ex.Message}";
                _failureCategory = "process_exited";
            }
        }
        lock (_healthLock)
        {
            _healthGeneration++;
            _running = false;
            _publicReady = false;
            _publicUrl = null;
            _lastVerifiedUrl = null;
            _everVerified = false;
            _outageConfirmed = false;
            _activeConnIndices.Clear();
            _activeProtocol = null;
        }
        Interlocked.Exchange(ref _process, null)?.Dispose();
        return started;
    }

    private async Task ReadCloudflaredOutputAsync(StreamReader reader, Regex urlRegex, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null)
                break;

            var match = urlRegex.Match(line);
            var connection = Regex.Match(line, @"\bconnIndex=(\d+)\b");
            var warning = Regex.IsMatch(line, @"(?:^|\s)WRN(?:\s|$)", RegexOptions.IgnoreCase);
            var error = Regex.IsMatch(line, @"(?:^|\s)ERR(?:\s|$)", RegexOptions.IgnoreCase)
                || line.Contains("error=", StringComparison.OrdinalIgnoreCase)
                || line.Contains("failed", StringComparison.OrdinalIgnoreCase);
            var startQuickHealth = false;
            long quickGen = 0;
            lock (_healthLock)
            {
                if (ct.IsCancellationRequested) return;

                if (int.TryParse(connection.Groups[1].Value, out var index))
                {
                    if (line.Contains("Unregistered tunnel connection", StringComparison.OrdinalIgnoreCase))
                        _activeConnIndices.Remove(index);
                    else if (line.Contains("Registered tunnel connection", StringComparison.OrdinalIgnoreCase))
                    {
                        bool wasZeroEdges = _activeConnIndices.Count == 0;
                        _activeConnIndices.Add(index);
                        // 两次公网探测之间短暂恢复的通道也会中断全断计时；从全断恢复且距上次探测已过防抖间隔时立即复核。
                        ResetEdgeOutage();
                        var protocol = Regex.Match(line, @"\bprotocol=(quic|http2)\b");
                        if (protocol.Success) _activeProtocol = protocol.Groups[1].Value;
                        _firstEdgeConnected.TrySetResult();
                        if (wasZeroEdges && !_probing && (_consecutiveFailures > 0 || _outageConfirmed)
                            && (_lastHealthCheckAt == null || DateTime.Now - _lastHealthCheckAt.Value >= TimeSpan.FromSeconds(2))
                            && _probeNowSignal.CurrentCount == 0)
                            _probeNowSignal.Release();
                    }
                }
                if (_activeProtocol == null)
                {
                    var initial = Regex.Match(line, @"\bInitial protocol (quic|http2)\b");
                    if (initial.Success) _activeProtocol = initial.Groups[1].Value;
                }
                if (match.Success && _configuredUrl == null && _quickHealthTask == null)
                {
                    _configuredUrl = match.Value;
                    quickGen = _healthGeneration;
                    _quickHealthTask = MonitorPublicHealthCoreAsync(match.Value, ct, quickGen);
                    startQuickHealth = true;
                }
                // 单次请求的日志也可能包含 ERR，例如对端取消了响应流。
                // 公网健康状态由探测结果和进程生命周期更新。
                if (warning || error)
                    _warning = SanitizeDiagnosticText(line, 220);
            }
            if (warning || error)
                Log.Warning("cloudflared: {Line}", SanitizeDiagnosticText(line, 300));
            if (startQuickHealth)
                Log.Information("Tunnel URL: {Url}", match.Value);
        }
    }

    private Task MonitorPublicHealthAsync(string publicUrl, CancellationToken ct)
    {
        long gen;
        CancellationTokenSource? oldMonitorCts;
        lock (_healthLock)
        {
            gen = ++_healthGeneration;
            oldMonitorCts = _healthMonitorCts;
            _healthMonitorCts = null;
        }
        try { oldMonitorCts?.Cancel(); } catch (ObjectDisposedException) { }
        return MonitorPublicHealthCoreAsync(publicUrl, ct, gen);
    }

    private async Task MonitorPublicHealthCoreAsync(string publicUrl, CancellationToken ct, long generation)
    {
        if (!Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            lock (_healthLock)
            {
                if (_healthGeneration == generation)
                {
                    _error = "隧道返回了无效的公网地址。";
                    _failureCategory = "http_error";
                }
            }
            return;
        }

        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationTokenSource? previousCts = null;
        lock (_healthLock)
        {
            if (_healthGeneration != generation) return;
            previousCts = _healthMonitorCts;
            _healthMonitorCts = monitorCts;
        }
        try { previousCts?.Cancel(); } catch (ObjectDisposedException) { }
        var monitorToken = monitorCts.Token;

        HttpClient CreateProbeClient()
        {
            // 建连超时完全由 ConnectHostWithFallbackAsync 统一计时与归因，避免外层提前取消导致误判为 shutdown_or_stop。
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
                ConnectTimeout = Timeout.InfiniteTimeSpan,
                ConnectCallback = ConnectWithFallbackAsync
            };
            return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        }

        HttpClient? client = null;
        try
        {
            if (_settings.TunnelMode == "cloudflared")
            {
                try { await _firstEdgeConnected.Task.WaitAsync(TimeSpan.FromSeconds(8), monitorToken); }
                catch (TimeoutException) { } // Continue probing when the connector emits no registration log.
                catch (OperationCanceledException) when (monitorToken.IsCancellationRequested) { return; }
            }

            client = CreateProbeClient();
            var target = publicUrl.TrimEnd('/') + "/api/public/health";

            while (!monitorToken.IsCancellationRequested)
            {
                long seq;
                lock (_healthLock)
                {
                    if (_healthGeneration != generation) return;
                    _probing = true;
                    seq = ++_probeSequence;
                }

                var probeSw = Stopwatch.StartNew();
                var metrics = new ProbeAttemptMetrics();
                TunnelProbeResult probe;
                try
                {
                    if (IsLocalWebUnavailable())
                    {
                        probe = TunnelProbeResult.Fail("local_web_unavailable", "本机 Web 服务未运行或已停止",
                            isTransientNetwork: false, isDeterministicImmediate: true);
                    }
                    else if (ProbeOverride is { } customProbe)
                    {
                        probe = await customProbe(target, monitorToken);
                    }
                    else
                    {
                        probe = await ExecuteHttpHealthProbeAsync(client, target, metrics, monitorToken);
                    }
                }
                catch (OperationCanceledException) when (monitorToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    probe = ClassifyProbeException(ex, metrics);
                }
                finally
                {
                    probeSw.Stop();
                    lock (_healthLock)
                    {
                        if (_healthGeneration == generation) _probing = false;
                    }
                }

                TimeSpan nextDelay;
                bool refreshClient = false;

                lock (_healthLock)
                {
                    if (monitorToken.IsCancellationRequested || _healthGeneration != generation) return;
                    var previousState = ComputeHealthStateLocked();
                    var nowLocal = DateTime.Now;
                    var nowUtc = DateTime.UtcNow;
                    _lastHealthCheckAt = nowLocal;
                    var activeEdges = _activeConnIndices.Count;
                    var localWebOk = !IsLocalWebUnavailable();
                    var elapsedMs = probeSw.ElapsedMilliseconds;
                    var timeoutMs = (long)ProbeTimeout.TotalMilliseconds;

                    // 公网失败总数供状态页使用，自动重连只累计通道全断期间的连续网络失败。
                    if (_settings.TunnelMode == "cloudflared" && _running && localWebOk && activeEdges == 0
                        && probe.IsTransientNetwork && !probe.IsSuccess)
                    {
                        _edgeOutage.Start();
                        _edgeFailures++;
                    }
                    else
                    {
                        ResetEdgeOutage();
                    }

                    if (probe.IsSuccess)
                    {
                        var prevFailures = _consecutiveFailures;
                        var wasConfirmedOutage = _outageConfirmed;
                        var firstFailureAt = _firstFailureAt;
                        var outageSeconds = firstFailureAt.HasValue ? Math.Max(0, (nowLocal - firstFailureAt.Value).TotalSeconds) : 0;
                        long? recoveryElapsedMs = firstFailureAt.HasValue ? (long)Math.Max(0, (nowLocal - firstFailureAt.Value).TotalMilliseconds) : null;

                        if (metrics.ConnectedAddress != null)
                        {
                            _lastGoodProbeAddress = metrics.ConnectedAddress;
                            if (Equals(_lastFailedProbeAddress, metrics.ConnectedAddress))
                                _lastFailedProbeAddress = null;
                        }

                        _publicUrl = publicUrl;
                        _lastVerifiedUrl = publicUrl;
                        _publicReady = true;
                        _everVerified = true;
                        _outageConfirmed = false;
                        _error = null;
                        _warning = null;
                        _probeError = null;
                        _failureCategory = null;
                        _edgeUpProbeFailed = false;
                        _consecutiveFailures = 0;
                        _firstFailureAt = null;
                        _lastSuccessfulAt = nowLocal;
                        _lastHealthySinceUtc ??= nowUtc;
                        if (nowUtc - _lastHealthySinceUtc.Value >= ReconnectHealthyResetDuration && _autoReconnectAttempts > 0)
                            _autoReconnectAttempts = 0;

                        nextDelay = HealthyProbeInterval;
                        var currentState = ComputeHealthStateLocked();
                        var nextProbeAt = nowLocal + nextDelay;

                        if (wasConfirmedOutage)
                        {
                            Log.Information(
                                "Public tunnel health recovered: previousState={PreviousState} currentState={CurrentState} outageSeconds={OutageSeconds:F1} recoveryElapsedMs={RecoveryElapsedMs} totalFailures={Failures} elapsedMs={ElapsedMs} timeoutMs={TimeoutMs} httpStatus={HttpStatus} activeEdges={ActiveEdges} localWebOk={LocalWebOk} protocol={Protocol} lastSuccessfulAt={LastSuccessfulAt:O} nextProbeAt={NextProbeAt:O} probeSequence={ProbeSequence} dnsElapsedMs={DnsElapsedMs} connectElapsedMs={ConnectElapsedMs} tlsElapsedMs={TlsElapsedMs} responseHeaderElapsedMs={ResponseHeaderElapsedMs} connectionReused={ConnectionReused}",
                                previousState, currentState, outageSeconds, recoveryElapsedMs, prevFailures, elapsedMs, timeoutMs,
                                probe.HttpStatus, activeEdges, localWebOk, _activeProtocol ?? "unknown",
                                _lastSuccessfulAt, nextProbeAt, seq, metrics.DnsElapsedMs, metrics.ConnectElapsedMs,
                                metrics.TlsElapsedMs, metrics.ResponseHeaderElapsedMs, metrics.ConnectionReused);
                        }
                        else if (prevFailures > 0 && _everVerified)
                        {
                            Log.Information(
                                "Public tunnel health recheck succeeded: previousState={PreviousState} currentState={CurrentState} transientFailures={Failures} recoveryElapsedMs={RecoveryElapsedMs} elapsedMs={ElapsedMs} timeoutMs={TimeoutMs} httpStatus={HttpStatus} activeEdges={ActiveEdges} localWebOk={LocalWebOk} lastSuccessfulAt={LastSuccessfulAt:O} nextProbeAt={NextProbeAt:O} probeSequence={ProbeSequence} dnsElapsedMs={DnsElapsedMs} connectElapsedMs={ConnectElapsedMs} tlsElapsedMs={TlsElapsedMs} responseHeaderElapsedMs={ResponseHeaderElapsedMs} connectionReused={ConnectionReused}",
                                previousState, currentState, prevFailures, recoveryElapsedMs, elapsedMs, timeoutMs,
                                probe.HttpStatus, activeEdges, localWebOk, _lastSuccessfulAt, nextProbeAt, seq,
                                metrics.DnsElapsedMs, metrics.ConnectElapsedMs, metrics.TlsElapsedMs,
                                metrics.ResponseHeaderElapsedMs, metrics.ConnectionReused);
                        }
                        else if (previousState != "connected")
                        {
                            Log.Information(
                                "Public tunnel health verified: previousState={PreviousState} currentState={CurrentState} elapsedMs={ElapsedMs} timeoutMs={TimeoutMs} httpStatus={HttpStatus} activeEdges={ActiveEdges} localWebOk={LocalWebOk} protocol={Protocol} lastSuccessfulAt={LastSuccessfulAt:O} nextProbeAt={NextProbeAt:O} probeSequence={ProbeSequence} dnsElapsedMs={DnsElapsedMs} connectElapsedMs={ConnectElapsedMs} tlsElapsedMs={TlsElapsedMs} responseHeaderElapsedMs={ResponseHeaderElapsedMs} connectionReused={ConnectionReused}",
                                previousState, currentState, elapsedMs, timeoutMs, probe.HttpStatus, activeEdges, localWebOk,
                                _activeProtocol ?? "unknown", _lastSuccessfulAt, nextProbeAt, seq,
                                metrics.DnsElapsedMs, metrics.ConnectElapsedMs, metrics.TlsElapsedMs,
                                metrics.ResponseHeaderElapsedMs, metrics.ConnectionReused);
                        }
                    }
                    else
                    {
                        _lastHealthySinceUtc = null;
                        _consecutiveFailures++;
                        _firstFailureAt ??= nowLocal;
                        _probeError = probe.ErrorMessage;

                        if (probe.IsTransientNetwork)
                        {
                            if (metrics.ConnectedAddress != null)
                                _lastFailedProbeAddress = metrics.ConnectedAddress;
                            else if (_lastGoodProbeAddress != null && metrics.ConnectionReused)
                                _lastFailedProbeAddress = _lastGoodProbeAddress;
                            // 复用旧连接失败或连续达到确认阈值时刷新连接池，避免失效连接持续影响后续探测。
                            if (metrics.ConnectionReused || _consecutiveFailures == 3)
                                refreshClient = true;
                        }

                        var effectiveCategory = probe.Category;
                        if (_settings.TunnelMode == "cloudflared" && activeEdges == 0
                            && effectiveCategory is "probe_timeout" or "connect_timeout" or "network_error")
                            effectiveCategory = "edges_lost";

                        _failureCategory = effectiveCategory;
                        bool immediateFail = probe.IsDeterministicImmediate;
                        // 已确认故障后维持故障态直至成功复测，避免在无新验证成功的情况下重新发布旧 PublicUrl。
                        bool confirmOutage = immediateFail || _outageConfirmed || _consecutiveFailures >= 3;
                        var exceptionType = probe.ExceptionType ?? metrics.ExceptionType;
                        var cancellationSource = probe.CancellationSource ?? metrics.CancellationSource ?? "none";

                        if (immediateFail)
                        {
                            bool shouldLogLoss = !_outageConfirmed || _publicReady;
                            _publicReady = false;
                            _publicUrl = null;
                            if (effectiveCategory == "instance_mismatch")
                                _lastVerifiedUrl = null;
                            _edgeUpProbeFailed = false;
                            _error = probe.ErrorMessage;
                            _outageConfirmed = true;
                            nextDelay = ComputeUnhealthyDelay(_consecutiveFailures);
                            var currentState = ComputeHealthStateLocked();
                            if (shouldLogLoss)
                            {
                                Log.Warning(
                                    "Public tunnel health lost: previousState={PreviousState} currentState={CurrentState} category={Category} probeCategory={ProbeCategory} failures={Failures} elapsedMs={ElapsedMs} timeoutMs={TimeoutMs} httpStatus={HttpStatus} localWebOk={LocalWebOk} running={Running} activeEdges={ActiveEdges} firstFailureAt={FirstFailureAt:O} lastSuccessfulAt={LastSuccessfulAt:O} nextProbeAt={NextProbeAt:O} probeSequence={ProbeSequence} exceptionType={ExceptionType} cancellationSource={CancellationSource} dnsElapsedMs={DnsElapsedMs} connectElapsedMs={ConnectElapsedMs} tlsElapsedMs={TlsElapsedMs} responseHeaderElapsedMs={ResponseHeaderElapsedMs} connectionReused={ConnectionReused} detail={Detail}",
                                    previousState, currentState, effectiveCategory, probe.Category, _consecutiveFailures,
                                    elapsedMs, timeoutMs, probe.HttpStatus, localWebOk, _running, activeEdges,
                                    _firstFailureAt, _lastSuccessfulAt, nowLocal + nextDelay, seq,
                                    exceptionType, cancellationSource, metrics.DnsElapsedMs, metrics.ConnectElapsedMs,
                                    metrics.TlsElapsedMs, metrics.ResponseHeaderElapsedMs, metrics.ConnectionReused, probe.ErrorMessage);
                            }
                        }
                        else if (!confirmOutage)
                        {
                            // 1-2 次瞬时失败：如果此前已验证，则进入复查状态并保留最近已验证地址，避免单次抖动把状态来回清空。
                            _publicReady = false;
                            _publicUrl = _everVerified ? _lastVerifiedUrl : null;
                            nextDelay = RecheckProbeInterval;
                            var currentState = ComputeHealthStateLocked();
                            if (_everVerified)
                            {
                                Log.Information(
                                    "Public tunnel health rechecking: previousState={PreviousState} currentState={CurrentState} category={Category} probeCategory={ProbeCategory} failure={Failures}/3 elapsedMs={ElapsedMs} timeoutMs={TimeoutMs} httpStatus={HttpStatus} localWebOk={LocalWebOk} running={Running} activeEdges={ActiveEdges} firstFailureAt={FirstFailureAt:O} lastSuccessfulAt={LastSuccessfulAt:O} nextProbeAt={NextProbeAt:O} probeSequence={ProbeSequence} exceptionType={ExceptionType} cancellationSource={CancellationSource} dnsElapsedMs={DnsElapsedMs} connectElapsedMs={ConnectElapsedMs} tlsElapsedMs={TlsElapsedMs} responseHeaderElapsedMs={ResponseHeaderElapsedMs} connectionReused={ConnectionReused} detail={Detail}",
                                    previousState, currentState, effectiveCategory, probe.Category, _consecutiveFailures,
                                    elapsedMs, timeoutMs, probe.HttpStatus, localWebOk, _running, activeEdges,
                                    _firstFailureAt, _lastSuccessfulAt, nowLocal + nextDelay, seq,
                                    exceptionType, cancellationSource, metrics.DnsElapsedMs, metrics.ConnectElapsedMs,
                                    metrics.TlsElapsedMs, metrics.ResponseHeaderElapsedMs, metrics.ConnectionReused, probe.ErrorMessage);
                            }
                        }
                        else
                        {
                            bool firstConfirm = !_outageConfirmed;
                            _publicReady = false;
                            _publicUrl = null;
                            _outageConfirmed = true;
                            _edgeUpProbeFailed = probe.IsTransientNetwork && activeEdges > 0;
                            _error = _edgeUpProbeFailed ? null : probe.ErrorMessage;
                            nextDelay = ComputeUnhealthyDelay(_consecutiveFailures);
                            var currentState = ComputeHealthStateLocked();

                            if (firstConfirm)
                            {
                                Log.Warning(
                                    "Public tunnel health lost: previousState={PreviousState} currentState={CurrentState} category={Category} probeCategory={ProbeCategory} failures={Failures} elapsedMs={ElapsedMs} timeoutMs={TimeoutMs} httpStatus={HttpStatus} localWebOk={LocalWebOk} running={Running} activeEdges={ActiveEdges} firstFailureAt={FirstFailureAt:O} lastSuccessfulAt={LastSuccessfulAt:O} nextProbeAt={NextProbeAt:O} probeSequence={ProbeSequence} exceptionType={ExceptionType} cancellationSource={CancellationSource} dnsElapsedMs={DnsElapsedMs} connectElapsedMs={ConnectElapsedMs} tlsElapsedMs={TlsElapsedMs} responseHeaderElapsedMs={ResponseHeaderElapsedMs} connectionReused={ConnectionReused} detail={Detail}",
                                    previousState, currentState, effectiveCategory, probe.Category, _consecutiveFailures,
                                    elapsedMs, timeoutMs, probe.HttpStatus, localWebOk, _running, activeEdges,
                                    _firstFailureAt, _lastSuccessfulAt, nowLocal + nextDelay, seq,
                                    exceptionType, cancellationSource, metrics.DnsElapsedMs, metrics.ConnectElapsedMs,
                                    metrics.TlsElapsedMs, metrics.ResponseHeaderElapsedMs, metrics.ConnectionReused, probe.ErrorMessage);
                            }

                            if (_edgeFailures >= ReconnectFailureThreshold && _edgeOutage.Elapsed >= ReconnectOutageThreshold)
                            {
                                while (_recentAutoReconnectsUtc.Count > 0 && nowUtc - _recentAutoReconnectsUtc.Peek() >= TimeSpan.FromHours(1))
                                    _recentAutoReconnectsUtc.Dequeue();

                                var cooldown = TimeSpan.FromTicks(ReconnectBaseCooldown.Ticks * (1L << Math.Min(_autoReconnectAttempts, 2)));
                                bool cooldownOk = !_lastAutoReconnectUtc.HasValue || (nowUtc - _lastAutoReconnectUtc.Value) >= cooldown;
                                if (cooldownOk && _recentAutoReconnectsUtc.Count < MaxAutoReconnectsPerHour)
                                {
                                    _autoReconnectAttempts++;
                                    _lastAutoReconnectUtc = nowUtc;
                                    _recentAutoReconnectsUtc.Enqueue(nowUtc);
                                    _autoReconnectRequested = true;
                                    _warning = "公网通道已全部断开，正在自动重连…";
                                    Log.Warning(
                                        "Public tunnel auto-reconnect triggered: reason=edges_lost_outage outageSeconds={OutageSeconds:F1} failures={Failures} attempt={Attempt} hourlyCount={HourlyCount}/{MaxHourly} nextCooldownSec={CooldownSec:F0}",
                                        _edgeOutage.Elapsed.TotalSeconds, _edgeFailures, _autoReconnectAttempts,
                                        _recentAutoReconnectsUtc.Count, MaxAutoReconnectsPerHour, cooldown.TotalSeconds);
                                    if (AutoReconnectHook is { } hook) hook();
                                    else StopOwnedProcess(_process);
                                    return;
                                }
                            }
                        }
                    }
                }

                if (refreshClient)
                {
                    client.Dispose();
                    client = CreateProbeClient();
                }

                try { await _probeNowSignal.WaitAsync(nextDelay, monitorToken); }
                catch (OperationCanceledException) when (monitorToken.IsCancellationRequested) { return; }
            }
        }
        finally
        {
            lock (_healthLock)
            {
                if (ReferenceEquals(_healthMonitorCts, monitorCts))
                    _healthMonitorCts = null;
            }
            client?.Dispose();
        }
    }

    private TimeSpan ComputeUnhealthyDelay(int failures)
    {
        var baseTicks = UnhealthyProbeInterval.Ticks;
        var maxTicks = Math.Max(baseTicks, MaxUnhealthyProbeInterval.Ticks);
        long ticks = failures switch
        {
            <= 6 => baseTicks,
            <= 12 => Math.Min(baseTicks * 2, maxTicks),
            _ => maxTicks
        };
        return TimeSpan.FromTicks(ticks);
    }

    internal static IPAddress[] OrderCandidateAddresses(IPAddress[] resolved, IPAddress? lastGood, IPAddress? lastFailed)
    {
        var distinct = resolved.Distinct().ToList();
        if (distinct.Count <= 1) return distinct.ToArray();

        // 交错排列 IPv4 与 IPv6（优先 IPv4 避免校园/内网 IPv6 黑洞阻塞首包，同时保留 IPv6 兜底）。
        var v4 = distinct.Where(ip => ip.AddressFamily == AddressFamily.InterNetwork).ToList();
        var v6 = distinct.Where(ip => ip.AddressFamily == AddressFamily.InterNetworkV6).ToList();
        var other = distinct.Where(ip => ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)).ToList();
        var ordered = new List<IPAddress>(distinct.Count);
        int maxPairs = Math.Max(v4.Count, v6.Count);
        for (int i = 0; i < maxPairs; i++)
        {
            if (i < v4.Count) ordered.Add(v4[i]);
            if (i < v6.Count) ordered.Add(v6[i]);
        }
        ordered.AddRange(other);

        if (lastGood != null && !Equals(lastGood, lastFailed))
        {
            int idx = ordered.IndexOf(lastGood);
            if (idx > 0)
            {
                ordered.RemoveAt(idx);
                ordered.Insert(0, lastGood);
            }
        }
        if (lastFailed != null && ordered.Count > 1)
        {
            int idx = ordered.IndexOf(lastFailed);
            if (idx >= 0 && idx < ordered.Count - 1)
            {
                ordered.RemoveAt(idx);
                ordered.Add(lastFailed);
            }
        }
        return ordered.Take(6).ToArray();
    }

    internal ValueTask<Stream> ConnectWithFallbackAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        ProbeAttemptMetrics? metrics = null;
        context.InitialRequestMessage?.Options.TryGetValue(ProbeMetricsKey, out metrics);
        return ConnectHostWithFallbackAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, metrics, ct);
    }

    internal async ValueTask<Stream> ConnectHostWithFallbackAsync(string host, int port, ProbeAttemptMetrics? metrics, CancellationToken ct)
    {
        if (metrics != null) metrics.ConnectionReused = false;

        IPAddress[] resolved;
        if (IPAddress.TryParse(host, out var literal))
        {
            resolved = [literal];
            if (metrics != null) metrics.DnsElapsedMs = 0;
        }
        else
        {
            var dnsSw = Stopwatch.StartNew();
            try
            {
                resolved = DnsResolverOverride is { } customDns
                    ? await customDns(host, ct).ConfigureAwait(false)
                    : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            }
            finally
            {
                dnsSw.Stop();
                if (metrics != null) metrics.DnsElapsedMs = dnsSw.ElapsedMilliseconds;
            }
        }

        if (resolved.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        IPAddress? lastGood, lastFailed;
        lock (_healthLock)
        {
            lastGood = _lastGoodProbeAddress;
            lastFailed = _lastFailedProbeAddress;
        }
        var candidates = OrderCandidateAddresses(resolved, lastGood, lastFailed);

        var connectSw = Stopwatch.StartNew();
        using var connectTimeoutCts = new CancellationTokenSource(ConnectTimeout);
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connectTimeoutCts.Token);
        var raceToken = raceCts.Token;

        var winnerLock = new object();
        bool raceEnded = false;
        Stream? winnerStream = null;
        IPAddress? winnerAddress = null;
        Exception? firstError = null;
        var activeTasks = new List<Task>(candidates.Length);
        var winnerSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelReg = raceToken.Register(() => cancelSignal.TrySetResult(true));

        async Task TryCandidateAsync(IPAddress address)
        {
            Stream? stream = null;
            Socket? socket = null;
            try
            {
                if (SocketConnectOverride is { } customConnect)
                {
                    stream = await customConnect(address, port, raceToken).ConfigureAwait(false);
                }
                else
                {
                    socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    await socket.ConnectAsync(new IPEndPoint(address, port), raceToken).ConfigureAwait(false);
                    stream = new NetworkStream(socket, ownsSocket: true);
                    socket = null;
                }

                bool won = false;
                lock (winnerLock)
                {
                    // 仅在竞速未结束、尚未取消且无其他获胜者时接受流，避免取消后的迟到连接被错误采纳。
                    if (!raceEnded && winnerStream == null && !raceToken.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        winnerStream = stream;
                        winnerAddress = address;
                        stream = null;
                        won = true;
                    }
                }
                if (won)
                    winnerSignal.TrySetResult(true);
            }
            catch (Exception ex)
            {
                lock (winnerLock)
                {
                    if (firstError == null && ex is not OperationCanceledException)
                        firstError = ex;
                }
            }
            finally
            {
                try { stream?.Dispose(); } catch { }
                try { socket?.Dispose(); } catch { }
            }
        }

        Stream? selectedStream = null;
        IPAddress? selectedAddress = null;
        try
        {
            for (int i = 0; i < candidates.Length && !raceToken.IsCancellationRequested; i++)
            {
                lock (winnerLock)
                {
                    if (winnerStream != null) break;
                }
                activeTasks.Add(TryCandidateAsync(candidates[i]));
                if (i + 1 < candidates.Length)
                {
                    var stagger = ConnectStaggerDelay;
                    if (stagger > TimeSpan.Zero)
                    {
                        var allDoneSoFar = Task.WhenAll(activeTasks);
                        await Task.WhenAny(winnerSignal.Task, allDoneSoFar, cancelSignal.Task, Task.Delay(stagger, raceToken)).ConfigureAwait(false);
                    }
                }
            }

            bool hasWinner;
            lock (winnerLock) hasWinner = winnerStream != null;
            if (!hasWinner && activeTasks.Count > 0 && !raceToken.IsCancellationRequested)
                await Task.WhenAny(winnerSignal.Task, Task.WhenAll(activeTasks), cancelSignal.Task).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (winnerSignal.Task.IsCompleted)
        {
            // Another candidate already won.
        }
        finally
        {
            connectSw.Stop();
            if (metrics != null) metrics.ConnectElapsedMs = connectSw.ElapsedMilliseconds;
            lock (winnerLock)
            {
                raceEnded = true;
                selectedStream = winnerStream;
                selectedAddress = winnerAddress;
            }
            // 由主协程统一取消竞速令牌，避免子任务访问已释放的 CancellationTokenSource。
            try { raceCts.Cancel(); } catch (ObjectDisposedException) { }
            if (activeTasks.Count > 0)
                _ = Task.WhenAll(activeTasks).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        if (selectedStream != null)
        {
            if (metrics != null) metrics.ConnectedAddress = selectedAddress;
            return selectedStream;
        }

        if (connectTimeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (metrics != null)
            {
                metrics.ConnectTimedOut = true;
                metrics.CancellationSource = "connect_timeout";
                metrics.ExceptionType = nameof(TimeoutException);
            }
            throw new SocketException((int)SocketError.TimedOut);
        }

        if (ct.IsCancellationRequested)
        {
            if (metrics != null)
            {
                metrics.CancellationSource = metrics.ShutdownToken.IsCancellationRequested ? "shutdown_or_stop"
                    : metrics.ProbeTimeoutToken.IsCancellationRequested ? "probe_timeout"
                    : "http_client";
            }
            ct.ThrowIfCancellationRequested();
        }

        throw firstError ?? new SocketException((int)SocketError.NetworkUnreachable);
    }

    private bool IsLocalWebUnavailable() =>
        _webInfo.Stopped.IsCancellationRequested
        || !string.IsNullOrWhiteSpace(_webInfo.Error)
        || (_running && !_webInfo.Enabled);

    private async Task<TunnelProbeResult> ExecuteHttpHealthProbeAsync(HttpClient client, string target, ProbeAttemptMetrics metrics, CancellationToken ct)
    {
        using var probeTimeoutCts = new CancellationTokenSource(ProbeTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, probeTimeoutCts.Token);
        metrics.ShutdownToken = ct;
        metrics.ProbeTimeoutToken = probeTimeoutCts.Token;
        var headerSw = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Options.Set(ProbeMetricsKey, metrics);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            metrics.ResponseHeaderElapsedMs = headerSw.ElapsedMilliseconds;
            int statusCode = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false));
                if (body.RootElement.ValueKind != JsonValueKind.Object
                    || !body.RootElement.TryGetProperty("instance_id", out var id)
                    || id.ValueKind != JsonValueKind.String || id.GetString() != _webInfo.InstanceId)
                {
                    return TunnelProbeResult.Fail("instance_mismatch", "公网返回的不是当前设备的 Sentinel",
                        isTransientNetwork: false, isDeterministicImmediate: true, httpStatus: statusCode);
                }
                return TunnelProbeResult.Ok(statusCode);
            }
            var httpCategory = statusCode is 502 or 503 or 504 ? "http_proxy_error" : "http_error";
            return TunnelProbeResult.Fail(httpCategory, $"公网访问返回 HTTP {statusCode}",
                isTransientNetwork: false, isDeterministicImmediate: false, httpStatus: statusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (probeTimeoutCts.IsCancellationRequested)
        {
            metrics.CancellationSource ??= metrics.ConnectTimedOut ? "connect_timeout" : "probe_timeout";
            metrics.ExceptionType = ex.GetType().Name;
            return metrics.ConnectTimedOut
                ? TunnelProbeResult.Fail("connect_timeout", "公网建连超时", isTransientNetwork: true,
                    exceptionType: ex.GetType().Name, cancellationSource: "connect_timeout")
                : TunnelProbeResult.Fail("probe_timeout", "公网检查超时", isTransientNetwork: true,
                    exceptionType: ex.GetType().Name, cancellationSource: "probe_timeout");
        }
        catch (JsonException ex)
        {
            metrics.ExceptionType = ex.GetType().Name;
            return TunnelProbeResult.Fail("instance_mismatch", "公网返回的不是当前设备的 Sentinel",
                isTransientNetwork: false, isDeterministicImmediate: true, httpStatus: 200, exceptionType: ex.GetType().Name);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or SocketException or AuthenticationException or IOException)
        {
            return ClassifyProbeException(ex, metrics);
        }
    }

    internal static string SanitizeDiagnosticText(string? text, int maxLength = 220)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sanitized = text;
        // 脱敏 JWT/Base64 隧道凭据、授权头/键值凭据、敏感路径与带凭据/查询参数的完整 URL。
        sanitized = Regex.Replace(sanitized, @"\beyJ[A-Za-z0-9+/_-]{8,}(?:\.[A-Za-z0-9+/_-]{4,}){0,2}={0,2}", "[redacted-token]");
        sanitized = Regex.Replace(sanitized, @"(?i)(Bearer\s+)[^\s""'<>|,;]+", "$1[redacted]");
        sanitized = Regex.Replace(sanitized, @"(?i)\b((?:tunnel_?token|auth_?token|token|password|secret|authorization)\s*[=:]\s*)[^\s""'<>|,;]+", "$1[redacted]");
        sanitized = Regex.Replace(sanitized, @"https?://[^\s""'<>|]+", "[redacted-url]", RegexOptions.IgnoreCase);
        sanitized = Regex.Replace(sanitized, @"[A-Za-z]:\\[^\s""'<>|]+", "[redacted-path]");
        sanitized = Regex.Replace(sanitized, @"\\\\[^\s""'<>|]+", "[redacted-path]");
        return sanitized.Length > maxLength ? sanitized[..maxLength] : sanitized;
    }

    internal static TunnelProbeResult ClassifyProbeException(Exception ex) => ClassifyProbeException(ex, null);

    private static TunnelProbeResult ClassifyProbeException(Exception ex, ProbeAttemptMetrics? metrics)
    {
        var exType = ex.GetBaseException().GetType().Name;
        if (metrics != null) metrics.ExceptionType ??= exType;

        if (metrics?.ConnectTimedOut == true)
            return TunnelProbeResult.Fail("connect_timeout", "公网建连超时", isTransientNetwork: true,
                exceptionType: exType, cancellationSource: "connect_timeout");

        if (ex is OperationCanceledException)
            return TunnelProbeResult.Fail("probe_timeout", "公网检查超时", isTransientNetwork: true,
                exceptionType: exType, cancellationSource: metrics?.CancellationSource ?? "probe_timeout");

        if (ex is HttpRequestException httpEx)
        {
            var safeMsg = SanitizeDiagnosticText(httpEx.Message, 160);
            if (httpEx.HttpRequestError == HttpRequestError.NameResolutionError)
                return TunnelProbeResult.Fail("dns_failed", $"公网检查失败(DNS): {safeMsg}", isTransientNetwork: true,
                    exceptionType: exType, cancellationSource: "none");
            if (httpEx.HttpRequestError == HttpRequestError.SecureConnectionError)
                return TunnelProbeResult.Fail("tls_failed", $"公网检查失败(TLS): {safeMsg}", isTransientNetwork: true,
                    exceptionType: exType, cancellationSource: "none");
        }

        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is AuthenticationException)
                return TunnelProbeResult.Fail("tls_failed", $"公网检查失败(TLS): {SanitizeDiagnosticText(cur.Message, 160)}", isTransientNetwork: true,
                    exceptionType: cur.GetType().Name, cancellationSource: "none");
            if (cur is SocketException sock)
            {
                if (sock.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or SocketError.NoRecovery)
                    return TunnelProbeResult.Fail("dns_failed", $"公网检查失败(DNS): {SanitizeDiagnosticText(sock.Message, 160)}", isTransientNetwork: true,
                        exceptionType: $"{sock.GetType().Name}:{sock.SocketErrorCode}", cancellationSource: "none");
                if (sock.SocketErrorCode == SocketError.TimedOut)
                    return TunnelProbeResult.Fail("connect_timeout", "公网建连超时", isTransientNetwork: true,
                        exceptionType: $"{sock.GetType().Name}:{sock.SocketErrorCode}", cancellationSource: "connect_timeout");
            }
        }

        return TunnelProbeResult.Fail("network_error", $"公网检查失败: {SanitizeDiagnosticText(ex.Message, 160)}", isTransientNetwork: true,
            exceptionType: exType, cancellationSource: "none");
    }

    private async Task<bool> RunNgrok(CancellationToken ct)
    {
        ResetHealth();
        var path = _settings.TunnelNgrokPath;
        if (!File.Exists(path) && OperatingSystem.IsWindows())
            path = FindExecutable("ngrok.exe") ?? path;

        if (!File.Exists(path))
        {
            lock (_healthLock) _error = $"ngrok 未找到: {path}";
            Log.Warning("ngrok not found at {Path}", path);
            return false;
        }

        var args = $"http {_settings.WebServerPort} --log=stdout --log-format=json";

        var psi = new ProcessStartInfo
        {
            FileName = path,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var started = false;
        try
        {
            if (!string.IsNullOrEmpty(_settings.TunnelNgrokAuthToken))
                psi.Environment["NGROK_AUTHTOKEN"] = _settings.TunnelNgrokAuthToken;
            _process = Process.Start(psi)!;
            started = true;
            using var stopWhenCancelled = ct.Register(() => StopOwnedProcess(_process));
            using var stopWhenWebStops = _webInfo.Stopped.Register(() => StopOwnedProcess(_process));
            lock (_healthLock) _running = true;

            using var processCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var stderrTask = _process.StandardError.ReadToEndAsync(processCts.Token);
            var reader = _process.StandardOutput;
            var regex = new Regex(@"""url"":""([^""]+)""");
            Task? healthTask = null;
            CancellationTokenSource? healthCts = null;

            try
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(ct);
                        if (line == null) break;
                        if (line.Contains("\"url\""))
                        {
                            var match = regex.Match(line);
                            if (match.Success)
                            {
                                var url = match.Groups[1].Value;
                                if (!string.Equals(_configuredUrl, url, StringComparison.Ordinal))
                                {
                                    if (healthCts != null)
                                    {
                                        await healthCts.CancelAsync();
                                        try { await healthTask!; }
                                        catch (OperationCanceledException) when (healthCts.IsCancellationRequested) { }
                                        healthCts.Dispose();
                                    }
                                    healthCts = CancellationTokenSource.CreateLinkedTokenSource(processCts.Token);
                                    long ngrokGen;
                                    lock (_healthLock)
                                    {
                                        ngrokGen = ++_healthGeneration;
                                        _configuredUrl = url;
                                        _publicReady = false;
                                        _publicUrl = null;
                                        _lastVerifiedUrl = null;
                                        _everVerified = false;
                                        _outageConfirmed = false;
                                        _consecutiveFailures = 0;
                                        _firstFailureAt = null;
                                        _failureCategory = null;
                                        _error = null;
                                    }
                                    healthTask = MonitorPublicHealthCoreAsync(url, healthCts.Token, ngrokGen);
                                    Log.Information("Tunnel URL: {Url}", url);
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }

                await _process.WaitForExitAsync(CancellationToken.None);
                lock (_healthLock)
                {
                    if (!ct.IsCancellationRequested)
                        _error ??= $"ngrok 已退出（退出代码 {_process.ExitCode}）。";
                }
            }
            finally
            {
                await processCts.CancelAsync();
                try { await stderrTask; }
                catch (OperationCanceledException) when (processCts.IsCancellationRequested) { }
                if (healthTask != null)
                {
                    try { await healthTask; }
                    catch (OperationCanceledException) when (processCts.IsCancellationRequested) { }
                }
                healthCts?.Dispose();
            }
        }
        catch (Exception ex)
        {
            StopOwnedProcess(_process);
            Log.Error(ex, "Failed to start ngrok");
            lock (_healthLock)
            {
                _error = $"ngrok 启动失败: {ex.Message}";
                _failureCategory = "process_exited";
            }
        }
        lock (_healthLock)
        {
            _healthGeneration++;
            _running = false;
            _publicReady = false;
            _publicUrl = null;
            _lastVerifiedUrl = null;
            _everVerified = false;
            _outageConfirmed = false;
            _activeConnIndices.Clear();
            _activeProtocol = null;
        }
        Interlocked.Exchange(ref _process, null)?.Dispose();
        return started;
    }

    private static void StopOwnedProcess(Process? process)
    {
        try
        {
            if (process is { HasExited: false }) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException ex) { Log.Debug(ex, "Tunnel process already exited"); }
    }

    private string? ResolveCloudflaredPath()
    {
        foreach (var candidate in CandidateExecutablePaths(_settings.TunnelCloudflaredPath, "cloudflared.exe"))
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return FindExecutable("cloudflared.exe");
    }

    private static IEnumerable<string> CandidateExecutablePaths(string configured, string defaultName)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            yield return configured;
            if (!Path.IsPathRooted(configured))
            {
                yield return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, configured);
                yield return Path.Combine(Environment.CurrentDirectory, configured);
            }
        }

        var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        while (dir != null)
        {
            yield return Path.Combine(dir.FullName, defaultName);
            dir = dir.Parent;
        }
    }

    private static string? ExtractTunnelId(string output)
    {
        var match = Regex.Match(output, @"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase);
        return match.Success ? match.Value : null;
    }

    private string GetConfigFile() => _boot != null
        ? Path.Combine(BootPublication.InstallDirectory, "boot-cloudflared.yml")
        : Path.Combine(AppPaths.DataDirectory, "cloudflared", "config.yml");

    private static string GetCredentialsFile(string tunnelId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cloudflared", tunnelId + ".json");

    /// <summary>读取标准 Base64 JSON 凭据，保留填充字符并确认对应当前隧道。</summary>
    private static string ExtractTunnelToken(string output, string tunnelId)
    {
        var match = Regex.Match(output, @"(?m)^[ \t]*(eyJ[A-Za-z0-9+/]*={0,2})[ \t]*\r?$");
        if (!match.Success) return string.Empty;
        var token = match.Groups[1].Value;
        try
        {
            using var json = JsonDocument.Parse(Convert.FromBase64String(token));
            var root = json.RootElement;
            if (!root.TryGetProperty("a", out var account) || account.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(account.GetString())
                || !root.TryGetProperty("s", out var secret) || secret.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(secret.GetString())
                || !root.TryGetProperty("t", out var id) || id.ValueKind != JsonValueKind.String
                || !string.Equals(id.GetString(), tunnelId, StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            return token;
        }
        catch (FormatException) { return string.Empty; }
        catch (JsonException) { return string.Empty; }
    }

    private void WriteCloudflaredConfig(string tunnelId, string hostname, string? credentialsFile)
    {
        // token 模式没有凭据文件，config 里只留 tunnel id 与 ingress，凭据由 --token 提供。
        var credentialsLine = string.IsNullOrWhiteSpace(credentialsFile)
            ? string.Empty
            : "credentials-file: '" + credentialsFile.Replace("'", "''") + "'";
        var protocolLine = AppSettings.NormalizeCloudflareProtocol(_boot?.Protocol ?? _settings.CloudflareProtocol) == "http2"
            ? "\nprotocol: http2" : "";
        var config = $"""
tunnel: {tunnelId}{protocolLine}
{credentialsLine}

ingress:
  - hostname: {hostname}
    service: http://127.0.0.1:{_settings.WebServerPort}
  - service: http_status:404
""";
        Directory.CreateDirectory(Path.GetDirectoryName(GetConfigFile())!);
        File.WriteAllText(GetConfigFile(), config);
    }

    private static async Task<CommandResult> RunCloudflaredCommandAsync(
        string path, string arguments, TimeSpan timeout, CancellationToken ct, IProgress<string>? progress = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = path,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi);
        if (process == null)
            return new CommandResult(false, "cloudflared 启动失败");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            async Task<string> ReadOutputAsync(StreamReader reader)
            {
                var output = new System.Text.StringBuilder();
                while (await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false) is { } line)
                {
                    output.AppendLine(line);
                    var url = Regex.Match(line, @"https://dash\.cloudflare\.com/[^\s]+", RegexOptions.IgnoreCase);
                    if (url.Success) progress?.Report(url.Value);
                }
                return output.ToString();
            }
            var stdout = ReadOutputAsync(process.StandardOutput);
            var stderr = ReadOutputAsync(process.StandardError);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var output = ((await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false))).Trim();
            return new CommandResult(process.ExitCode == 0, output);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            return new CommandResult(false, ct.IsCancellationRequested ? "公网发布配置已取消。" : "cloudflared 执行超时");
        }
    }

    private static string? FindExecutable(string name)
    {
        var paths = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? Array.Empty<string>();
        foreach (var dir in paths)
        {
            var full = Path.Combine(dir, name);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private bool _disposed;

    public void Dispose()
    {
        CancellationTokenSource? configCts;
        CancellationTokenSource? healthMonitorCts;
        lock (_opLock)
        {
            if (_disposed) return;
            _disposed = true;
            _shuttingDown = true;
            _opGeneration++;
            configCts = _configCts;
            _configuring = false;
        }
        lock (_healthLock)
        {
            _healthGeneration++;
            healthMonitorCts = _healthMonitorCts;
            _healthMonitorCts = null;
        }
        try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { }
        try { configCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { healthMonitorCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        StopOwnedProcess(_process);
        _cts?.Dispose();
        lock (_opLock)
            _shutdownCts.Dispose();
    }
}

public class TunnelStatus
{
    public bool Running { get; set; }
    public bool Configuring { get; set; }
    public string? PublicUrl { get; set; }
    public string? ConfiguredUrl { get; set; }
    public bool PublicReady { get; set; }
    public string? Mode { get; set; }
    public string? Error { get; set; }
    public string? Warning { get; set; }
    public int ActiveConnections { get; set; }
    public string? ActiveProtocol { get; set; }
    public string HealthState { get; set; } = "idle";
    public string? ProbeError { get; set; }
    public string? FailureCategory { get; set; }
    public string? LastVerifiedUrl { get; set; }
    public int ConsecutiveFailures { get; set; }
    public DateTime? FirstFailureAt { get; set; }
    public DateTime? LastSuccessfulAt { get; set; }
    public DateTime? LastHealthCheckAt { get; set; }
    public bool Probing { get; set; }
}

internal sealed class ProbeAttemptMetrics
{
    public bool ConnectionReused { get; set; } = true;
    public long? DnsElapsedMs { get; set; }
    public long? ConnectElapsedMs { get; set; }
    public long? TlsElapsedMs { get; set; }
    public long? ResponseHeaderElapsedMs { get; set; }
    public bool ConnectTimedOut { get; set; }
    public string? CancellationSource { get; set; }
    public string? ExceptionType { get; set; }
    public IPAddress? ConnectedAddress { get; set; }
    public CancellationToken ShutdownToken { get; set; }
    public CancellationToken ProbeTimeoutToken { get; set; }
}

internal readonly record struct TunnelProbeResult(
    bool IsSuccess,
    string? Category,
    string? ErrorMessage,
    bool IsTransientNetwork,
    bool IsDeterministicImmediate,
    int? HttpStatus = null,
    string? ExceptionType = null,
    string? CancellationSource = null)
{
    public static TunnelProbeResult Ok(int httpStatus = 200) =>
        new(true, null, null, false, false, httpStatus);

    public static TunnelProbeResult Fail(string category, string errorMessage,
        bool isTransientNetwork, bool isDeterministicImmediate = false, int? httpStatus = null,
        string? exceptionType = null, string? cancellationSource = null) =>
        new(false, category, errorMessage, isTransientNetwork, isDeterministicImmediate, httpStatus, exceptionType, cancellationSource);
}

public record TunnelSetupResult(bool Success, string Message, string? PublicUrl = null)
{
    public static TunnelSetupResult Ok(string message, string? publicUrl = null) => new(true, message, publicUrl);
    public static TunnelSetupResult Fail(string message) => new(false, message);
}

public record CommandResult(bool Success, string Output);
