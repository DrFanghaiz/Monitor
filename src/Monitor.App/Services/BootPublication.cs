using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.Security;
using Serilog;

namespace Monitor.App.Services;

internal sealed record BootPublication(int Port, string Hostname, string TunnelId, string Token,
    string InstallationId, string? LocallyManagedCredentials = null)
{
    public string Protocol { get; init; } = "auto";

    public const string ServiceName = "SentinelBootStatus";
    public const string DesktopMutex = @"Global\Sentinel.App.SingleInstance";
    public static string InstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sentinel");
    public static bool IsDefaultInstallation =>
        string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), InstallDirectory, StringComparison.OrdinalIgnoreCase);

    public static bool IsRegistered()
    {
        if (!IsDefaultInstallation) return false;
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName);
        return key != null && !IsPendingDeletion(key.GetValue("DeleteFlag"));
    }

    internal static bool IsPendingDeletion(object? flag) => flag is not null && !Equals(flag, 0);

    public static string Refresh(AppSettings settings)
    {
        try
        {
            if (!IsRegistered()) return "";
            var gate = PublicationGate.From(settings);
            var publication = TunnelService.GetBootPublication(settings);
            var saved = BootSecret.Read();
            if (publication is not null)
            {
                var json = JsonSerializer.Serialize(publication);
                if (saved != json) BootSecret.Write(json);
                return "已保存固定隧道配置，开机后可恢复状态页。";
            }

            if (gate.RetainsSavedPublication(saved))
                return "当前 Windows 账户无法获取隧道凭据，已保留与当前配置匹配的开机发布配置。";

            if (saved is not null) BootSecret.Write(null);
            return gate.HasFixedPublication
                ? "当前 Windows 账户无法获取固定隧道凭据，无法配置开机发布。"
                : "等待启用已配置管理员密码的 Cloudflare 固定域名发布。";
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException
            or CryptographicException or JsonException or FormatException)
        {
            Log.Warning("Could not preserve unattended publishing settings ({ErrorType})", ex.GetType().Name);
            return "未能保存开机发布配置，无法确认无人登录时可恢复。";
        }
    }

    public static int Clear()
    {
        if (!IsDefaultInstallation) return 1;
        try
        {
            if (BootSecret.Read() is not null) BootSecret.Write(null);
            return 0;
        }
        catch (Win32Exception) { return 1; }
    }

    public static BootPublication? Read()
    {
        if (!File.Exists(AppPaths.ConfigPath)) return null;
        var json = BootSecret.Read();
        if (json is null) return null;
        var snapshot = JsonSerializer.Deserialize<BootPublication>(json);
        return snapshot is not null && snapshot.IsValid && StillAllowed(snapshot) ? snapshot : null;
    }

    public static bool StillAllowed(BootPublication publication)
    {
        try
        {
            using var config = new FileStream(AppPaths.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<PublicationGate>(config)?.Allows(publication) == true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal bool IsValid => Port is >= 1024 and <= 65535
        && Uri.CheckHostName(Hostname) == UriHostNameType.Dns && Hostname.Contains('.')
        && Guid.TryParseExact(TunnelId, "D", out _)
        && !string.IsNullOrWhiteSpace(InstallationId)
        && (LocallyManagedCredentials is null
            ? TunnelService.IsNamedTunnelToken(Token, TunnelId)
            : string.IsNullOrEmpty(Token) && TunnelService.IsLocallyManagedCredentials(LocallyManagedCredentials, TunnelId));

    internal sealed record PublicationGate(bool WebServerEnabled, bool TunnelEnabled, string? TunnelMode,
        bool CloudflareUseQuickTunnel, int WebServerPort, string? CloudflareHostname,
        string? CloudflareTunnelId, string? InstallationId, string? AdminPasswordHash, string? CloudflareProtocol = null)
    {
        public static PublicationGate From(AppSettings settings) => new(settings.WebServerEnabled, settings.TunnelEnabled,
            settings.TunnelMode, settings.CloudflareUseQuickTunnel, settings.WebServerPort, settings.CloudflareHostname,
            settings.CloudflareTunnelId, settings.InstallationId, settings.AdminPasswordHash, settings.CloudflareProtocol);

        public bool HasFixedPublication => WebServerEnabled && TunnelEnabled && TunnelMode == "cloudflared"
            && !CloudflareUseQuickTunnel && WebServerPort is >= 1024 and <= 65535
            && Uri.CheckHostName(CloudflareHostname) == UriHostNameType.Dns && CloudflareHostname!.Contains('.')
            && Guid.TryParseExact(CloudflareTunnelId, "D", out _)
            && !string.IsNullOrWhiteSpace(InstallationId) && !string.IsNullOrWhiteSpace(AdminPasswordHash);

        public bool Allows(BootPublication snapshot) => HasFixedPublication && WebServerPort == snapshot.Port
            && string.Equals(CloudflareHostname, snapshot.Hostname, StringComparison.OrdinalIgnoreCase)
            && string.Equals(CloudflareTunnelId, snapshot.TunnelId, StringComparison.OrdinalIgnoreCase)
            && InstallationId == snapshot.InstallationId
            && AppSettings.NormalizeCloudflareProtocol(CloudflareProtocol) == AppSettings.NormalizeCloudflareProtocol(snapshot.Protocol);

        public bool RetainsSavedPublication(string? saved)
        {
            if (!HasFixedPublication || saved is null) return false;
            return JsonSerializer.Deserialize<BootPublication>(saved) is { IsValid: true } previous && Allows(previous);
        }
    }

    public static bool DesktopRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(DesktopMutex, out var mutex)) return false;
            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    internal static FileStream? TryAcquireOrigin(string directory)
    {
        try { return new FileStream(Path.Combine(directory, "boot-origin.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }
    }
}
