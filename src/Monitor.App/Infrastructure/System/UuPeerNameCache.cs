using System.Text.Json;
using Monitor.App.Infrastructure.Config;
using Serilog;

namespace Monitor.App.Infrastructure.System;

internal sealed record UuPeerDetails(string? Name, string? Platform, string? NameSource, DateTimeOffset? NameUpdatedAt,
    DateTimeOffset? PlatformUpdatedAt);

// 只保存实际确认过的 UU 设备。旧版名称没有观测时间，限历史指纹显示使用。
public static class UuPeerNameCache
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(AppPaths.DataDirectory, "uu_device_profiles.json");
    private static Dictionary<string, UuPeerDetails>? _profiles;
    private static Dictionary<string, string>? _legacy;

    public static string? TryGet(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        lock (Gate)
        {
            if (Get(deviceId)?.Name is { } name) return name;
            _legacy ??= Read<string>(Path.Combine(AppPaths.DataDirectory, "uu_peers.json"));
            return _legacy.GetValueOrDefault(deviceId);
        }
    }

    internal static UuPeerDetails? Get(string deviceId)
    {
        lock (Gate)
        {
            _profiles ??= Read<UuPeerDetails>(FilePath);
            return _profiles.GetValueOrDefault(deviceId);
        }
    }

    internal static UuPeerDetails Observe(string id, string? uiName, DateTimeOffset now, UuDeviceProfile? cli)
    {
        lock (Gate)
        {
            var old = Get(id);
            var next = old ?? new UuPeerDetails(null, null, null, null, null);
            if (!string.IsNullOrWhiteSpace(uiName))
                next = next with { Name = uiName.Trim(), NameSource = "ui", NameUpdatedAt = now };
            else if (cli?.Name != null && (next.NameUpdatedAt == null || cli.ObservedAt > next.NameUpdatedAt))
                next = next with { Name = cli.Name, NameSource = "cli", NameUpdatedAt = cli.ObservedAt };
            if (cli?.Platform != null && (next.PlatformUpdatedAt == null || cli.ObservedAt > next.PlatformUpdatedAt))
                next = next with { Platform = cli.Platform, PlatformUpdatedAt = cli.ObservedAt };

            if (next == old || (next.Name == null && next.Platform == null)) return next;
            _profiles![id] = next;
            // 相同资料仅在内存刷新观测时间，避免每轮轮询写盘。
            if (old?.Name == next.Name && old?.Platform == next.Platform && old?.NameSource == next.NameSource)
                return next;
            try
            {
                AppPaths.EnsureDataDirectory();
                var temporary = FilePath + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(_profiles));
                File.Move(temporary, FilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning("UU device profile save failed: {ErrorType}", ex.GetType().Name);
            }
            return next;
        }
    }

    private static Dictionary<string, T> Read<T>(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Dictionary<string, T>>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning("UU device profile read failed: {ErrorType}", ex.GetType().Name);
        }
        return new();
    }
}
