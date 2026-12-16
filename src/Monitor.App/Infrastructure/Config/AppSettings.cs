using System.Text.Json;

using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace Monitor.App.Infrastructure.Config;

public class AppSettings
{
    public string? AdminPasswordHash { get; set; } = "";
    public string DefaultPassword { get; set; } = "123456";
    public string Theme { get; set; } = "light";
    public string BackupPath { get; set; } = "./backups";
    public string Language { get; set; } = "zh-CN";
    public bool AutoBackup { get; set; } = true;
    public int BackupRetentionDays { get; set; } = 30;
    public bool WebServerEnabled { get; set; } = true;
    public int WebServerPort { get; set; } = 8080;
    public string WebServerPassword { get; set; } = "";
    public string WebServerPasswordHash { get; set; } = "";
    public bool RemoteMonitorEnabled { get; set; } = true;
    public int RemoteMonitorInterval { get; set; } = 3;
    // 4.7.19：删掉 RemoteTools 白名单——远控工具的实际判定在 ProcessDetector.Tools 里，
    // 这个字段从来没有被读取过，只是配置里一条会误导人的死数据。
    // 4.7.19：默认不再自动把本机发布到公网。开启隧道需要同时满足：
    // 配置里显式打开、Web 服务开启、管理员密码已设置（见 App.Startup 的门禁）。
    public bool TunnelEnabled { get; set; } = false;
    public bool PublishGpuMemory { get; set; }
    public bool PublishOperatorNames { get; set; }
    public bool PublishComputeDetails { get; set; }
    public bool PublishRemoteHistory { get; set; }
    public bool PublishSystemUsage { get; set; }
    public string PublicCoordinationUrl { get; set; } = "";

    internal static string? NormalizeCoordinationUrl(string? value) =>
        value is { Length: <= 2048 } && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0 && uri.UserInfo.Length == 0
            ? uri.AbsoluteUri : null;
    [JsonIgnore]
    public string MonitorWebhookUrl { get => UnprotectToken(StoredMonitorWebhook); set => StoredMonitorWebhook = ProtectToken(value); }
    [JsonPropertyName("MonitorWebhook")]
    public string StoredMonitorWebhook { get; set; } = "";
    public string TunnelMode { get; set; } = "cloudflared";
    [JsonIgnore]
    public string TunnelNgrokAuthToken { get => UnprotectToken(StoredNgrokToken); set => StoredNgrokToken = ProtectToken(value); }
    [JsonPropertyName("TunnelNgrokAuthToken")]
    public string StoredNgrokToken { get; set; } = "";
    public string TunnelNgrokPath { get; set; } = "ngrok.exe";
    public string TunnelCloudflaredPath { get; set; } = "cloudflared.exe";
    public string CloudflareTunnelName { get; set; } = "monitor";
    public string CloudflareTunnelId { get; set; } = "";
    public string InstallationId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// 命名隧道的 token（cloudflared tunnel token 的输出）。4.7.29 起优先用它启动：
    /// 凭据文件只在“创建隧道的那台机器”上存在，换机器（服务器）时只有 token 可用。
    /// </summary>
    [JsonIgnore]
    public string CloudflareTunnelToken { get => UnprotectToken(StoredCloudflareToken); set => StoredCloudflareToken = ProtectToken(value); }
    [JsonPropertyName("CloudflareTunnelToken")]
    public string StoredCloudflareToken { get; set; } = "";
    public string CloudflareHostname { get; set; } = "";
    public bool CloudflareUseQuickTunnel { get; set; }
    public string CloudflareProtocol { get; set; } = "auto";

    internal static string NormalizeCloudflareProtocol(string? protocol) =>
        string.Equals(protocol, "http2", StringComparison.OrdinalIgnoreCase) ? "http2" : "auto";
    public string OperatorRegistrationKey { get; set; } = "";
    public string OperatorRegistrationKeyHash { get; set; } = "";
    public bool OnboardingDismissed { get; set; } = false;

    // ---- 诊断 ----
    /// <summary>打开 UI 行为追踪日志（关闭隐藏到托盘、托盘退出、窗口被重新显示等）。默认关闭。</summary>
    public bool UiTraceEnabled { get; set; }

    // ---- 成员与设备绑定（身份自动识别） ----
    public string[] MemberRoster { get; set; } = [];

    public string? FindRosterMember(string? name) =>
        MemberRoster.FirstOrDefault(member => string.Equals(member, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>把常用远控设备映射到成员姓名，连接时自动识别操作人；识别不到再走网页登记。</summary>
    public List<MemberDeviceBinding> MemberDevices { get; set; } = new();

    /// <summary>本机在 UU 远程里的设备名（用于从设备列表排除本机，留空则按计算机名/首台推断）。</summary>
    public string UuLocalDeviceName { get; set; } = "";

    // ---- 迷你悬浮窗 / 托盘 ----
    /// <summary>是否显示始终置顶的迷你状态窗。</summary>
    public bool MiniWindowEnabled { get; set; } = true;
    public bool MiniWindowPinned { get; set; }
    public int? MiniWindowAnchorX { get; set; }
    public int? MiniWindowAnchorY { get; set; }

    // ---- 计算任务监控 ----
    public bool ComputeMonitorEnabled { get; set; } = true;
    public int ComputeMonitorInterval { get; set; } = 2;
    /// <summary>重任务进程名白名单（不含 .exe，忽略大小写）。</summary>
    public List<string> ComputeJobProcesses { get; set; } = new()
    {
        "gurobi_cl", "gurobi", "python", "pythonw", "matlab", "cplex", "julia",
        "java", "Rscript", "R", "cbc", "highs", "scip", "ipopt", "ampl", "gams"
    };
    /// <summary>关机/注销保护：有计算任务时劝阻关机。</summary>
    public bool ShutdownGuardEnabled { get; set; } = true;

    private static readonly string _configPath = AppPaths.ConfigPath;

    public static AppSettings Load()
    {
        if (File.Exists(_configPath))
        {
            var json = File.ReadAllText(_configPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            using var doc = JsonDocument.Parse(json);
            var needsInstallationId = !doc.RootElement.TryGetProperty("InstallationId", out _)
                || string.IsNullOrWhiteSpace(settings.InstallationId);
            if (needsInstallationId) settings.InstallationId = Guid.NewGuid().ToString("N");

            // Phase 6: snake_case fallback for operator_registration_key
            if (string.IsNullOrEmpty(settings.OperatorRegistrationKey))
            {
                if (doc.RootElement.TryGetProperty("operator_registration_key", out var el))
                    settings.OperatorRegistrationKey = el.GetString() ?? "";
                if (string.IsNullOrEmpty(settings.OperatorRegistrationKeyHash)
                    && doc.RootElement.TryGetProperty("operator_registration_key_hash", out var hashEl))
                    settings.OperatorRegistrationKeyHash = hashEl.GetString() ?? "";
            }

            var migratedTokens = settings.ProtectLegacyTunnelTokens();
            settings.MergeDefaults();
            settings.MigratePlainWebPassword();
            settings.MigratePlainRegistrationKey();
            if (migratedTokens || needsInstallationId) settings.Save();
            return settings;
        }
        var created = new AppSettings();
        created.MergeDefaults();
        return created;
    }

    private static readonly object SaveLock = new();

    internal Action? ConfigurationSaved { get; set; }
    [JsonIgnore]
    internal string BootPublicationStatus { get; set; } = "";

    public void Save()
    {
        SaveTo(_configPath);
        ConfigurationSaved?.Invoke();
    }

    internal void SaveTo(string path)
    {
        lock (SaveLock)
        {
            ProtectLegacyTunnelTokens();
            if (!string.IsNullOrEmpty(WebServerPasswordHash))
                WebServerPassword = "";
            if (!string.IsNullOrEmpty(OperatorRegistrationKeyHash))
                OperatorRegistrationKey = "";

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, this, new JsonSerializerOptions { WriteIndented = true });
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    private const string ProtectedTokenPrefix = "dpapi-user:";

    private static string ProtectToken(string value)
        => string.IsNullOrEmpty(value) ? "" : ProtectedTokenPrefix + Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));

    private static string UnprotectToken(string value)
        => string.IsNullOrEmpty(value) ? "" : value.StartsWith(ProtectedTokenPrefix, StringComparison.Ordinal)
            ? Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value[ProtectedTokenPrefix.Length..]), null, DataProtectionScope.CurrentUser))
            : value;

    private bool ProtectLegacyTunnelTokens()
    {
        var changed = false;
        if (!string.IsNullOrEmpty(StoredCloudflareToken) && !StoredCloudflareToken.StartsWith(ProtectedTokenPrefix, StringComparison.Ordinal))
        {
            StoredCloudflareToken = ProtectToken(StoredCloudflareToken);
            changed = true;
        }
        if (!string.IsNullOrEmpty(StoredNgrokToken) && !StoredNgrokToken.StartsWith(ProtectedTokenPrefix, StringComparison.Ordinal))
        {
            StoredNgrokToken = ProtectToken(StoredNgrokToken);
            changed = true;
        }
        return changed;
    }

    private void MergeDefaults()
    {
        CloudflareProtocol = NormalizeCloudflareProtocol(CloudflareProtocol);
        var defaults = new AppSettings();
        if (ComputeJobProcesses == null || ComputeJobProcesses.Count == 0) ComputeJobProcesses = defaults.ComputeJobProcesses;
        if (ComputeMonitorInterval <= 0) ComputeMonitorInterval = defaults.ComputeMonitorInterval;
        if (MemberDevices == null) MemberDevices = new();
        MemberRoster = (MemberRoster ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Where(name => name.Length is >= 2 and <= 30 && !name.Any(char.IsControl))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (string.IsNullOrEmpty(TunnelMode)) TunnelMode = defaults.TunnelMode;
        if (string.IsNullOrEmpty(TunnelCloudflaredPath)) TunnelCloudflaredPath = defaults.TunnelCloudflaredPath;
        if (string.IsNullOrEmpty(TunnelNgrokPath)) TunnelNgrokPath = defaults.TunnelNgrokPath;
        if (string.IsNullOrEmpty(CloudflareTunnelName)) CloudflareTunnelName = defaults.CloudflareTunnelName;
        if (string.IsNullOrWhiteSpace(BackupPath) || !Path.IsPathRooted(BackupPath))
            BackupPath = AppPaths.BackupDirectory;
    }

    private void MigratePlainRegistrationKey()
    {
        if (string.IsNullOrWhiteSpace(OperatorRegistrationKey) || !string.IsNullOrWhiteSpace(OperatorRegistrationKeyHash))
            return;

        OperatorRegistrationKeyHash = BCrypt.Net.BCrypt.HashPassword(OperatorRegistrationKey.Trim());
        OperatorRegistrationKey = "";
        Save();
    }

    private void MigratePlainWebPassword()
    {
        if (string.IsNullOrWhiteSpace(WebServerPassword)) return;
        var legacyPassword = WebServerPassword.Trim();
        if (string.IsNullOrWhiteSpace(WebServerPasswordHash) && legacyPassword != "123456")
            WebServerPasswordHash = BCrypt.Net.BCrypt.HashPassword(legacyPassword);
        WebServerPassword = "";
        Save();
    }

    public string Get(string key, string defaultValue = "")
    {
        return key switch
        {
            "web_server_password" => WebServerPassword,
            "web_server_password_hash" => WebServerPasswordHash,
            "web_server_port" => WebServerPort.ToString(),
            "web_server_enabled" => WebServerEnabled.ToString().ToLower(),
            "tunnel_enabled" => TunnelEnabled.ToString().ToLower(),
            "tunnel_mode" => TunnelMode,
            "cloudflare_hostname" => CloudflareHostname,
            "cloudflare_tunnel_name" => CloudflareTunnelName,
            "cloudflare_tunnel_id" => CloudflareTunnelId,
            "cloudflare_tunnel_token" => CloudflareTunnelToken,
            "operator_registration_key_hash" => OperatorRegistrationKeyHash,
            "onboarding_dismissed" => OnboardingDismissed.ToString().ToLower(),
            "auto_backup" => AutoBackup.ToString().ToLower(),
            "backup_retention_days" => BackupRetentionDays.ToString(),
            "remote_monitor_enabled" => RemoteMonitorEnabled.ToString().ToLower(),
            "theme" => Theme,
            "language" => Language,
            "admin_password_hash" => AdminPasswordHash ?? "",
            "default_password" => DefaultPassword,
            _ => defaultValue
        };
    }

    public void Set(string key, string value)
    {
        switch (key)
        {
            case "web_server_password": WebServerPassword = value; break;
            case "web_server_password_hash": WebServerPasswordHash = value; WebServerPassword = ""; break;
            case "web_server_port": if (int.TryParse(value, out var port) && port is >= 1024 and <= 65535) WebServerPort = port; break;
            case "web_server_enabled": if (bool.TryParse(value, out var webEnabled)) WebServerEnabled = webEnabled; break;
            case "tunnel_enabled": if (bool.TryParse(value, out var tunnelEnabled)) TunnelEnabled = tunnelEnabled; break;
            case "tunnel_mode": TunnelMode = value; break;
            case "cloudflare_hostname": CloudflareHostname = value; break;
            case "cloudflare_tunnel_name": CloudflareTunnelName = value; break;
            case "cloudflare_tunnel_id": CloudflareTunnelId = value; break;
            case "cloudflare_tunnel_token": CloudflareTunnelToken = value; break;
            case "operator_registration_key_hash": OperatorRegistrationKeyHash = value; OperatorRegistrationKey = ""; break;
            case "onboarding_dismissed": if (bool.TryParse(value, out var dismissed)) OnboardingDismissed = dismissed; break;
            case "auto_backup": if (bool.TryParse(value, out var autoBackup)) AutoBackup = autoBackup; break;
            case "backup_retention_days": if (int.TryParse(value, out var days) && days > 0) BackupRetentionDays = days; break;
            case "remote_monitor_enabled": if (bool.TryParse(value, out var remoteEnabled)) RemoteMonitorEnabled = remoteEnabled; break;
            case "compute_monitor_enabled": if (bool.TryParse(value, out var computeEnabled)) ComputeMonitorEnabled = computeEnabled; break;
            case "shutdown_guard_enabled": if (bool.TryParse(value, out var guardEnabled)) ShutdownGuardEnabled = guardEnabled; break;
            case "theme": Theme = value; break;
            case "language": Language = value; break;
            case "admin_password_hash": AdminPasswordHash = value; break;
            case "default_password": DefaultPassword = value; break;
        }
        Save();
    }
}
