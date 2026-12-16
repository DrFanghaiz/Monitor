using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Monitor.App.Infrastructure.Config;
using Serilog;

namespace Monitor.App.Infrastructure.System;

// 只在正常退出时写入单次使用的续接凭据。包含设备摘要，姓名始终查当前绑定。
internal sealed record UuRestartIdentity(string DeviceToken, UuConnectionObservation Connection)
{
    private const int MaxRestartSeconds = 90;
    private static string FilePath => Path.Combine(AppPaths.DataDirectory, "uu_restart_identity.json");

    internal bool IsFresh(long nowTicks) =>
        nowTicks >= Connection.ObservedTicks && nowTicks - Connection.ObservedTicks <= MaxRestartSeconds * Stopwatch.Frequency;

    internal bool Matches(UuConnectionObservation current) =>
        Connection.IsSameSession(current) && current.ObservedTicks >= Connection.ObservedTicks
        // 新连接即使同名也不能通过。旧连接在上次确认时必须已运行至少五秒。
        && current.ConnectionStartTicks <= Connection.ObservedTicks - 5 * Stopwatch.Frequency;

    internal static string Token(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim().ToUpperInvariant())));

    internal static UuRestartIdentity? Take(long nowTicks)
    {
        try
        {
            string data = File.ReadAllText(FilePath);
            // 删除失败时不信任凭据，避免再次启动时重复消费。
            File.Delete(FilePath);
            var saved = JsonSerializer.Deserialize<UuRestartIdentity>(data);
            if (saved is { DeviceToken.Length: 64, Connection: { ProcessId: > 0, ProcessStartedUtc: > 0,
                ObservedTicks: > 0, ConnectionStartTicks: >= 0, NameToken.Length: 64 } }
                && saved.Connection.ConnectionStartTicks <= saved.Connection.ObservedTicks && saved.IsFresh(nowTicks))
                return saved;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning("UU restart identity unavailable: {ErrorType}", ex.GetType().Name);
        }
        return null;
    }

    internal static void Save(UuRestartIdentity? checkpoint)
    {
        try
        {
            if (checkpoint == null)
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
                return;
            }

            Directory.CreateDirectory(AppPaths.DataDirectory);
            string temporary = FilePath + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(checkpoint));
                File.Move(temporary, FilePath, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("UU restart identity save failed: {ErrorType}", ex.GetType().Name);
        }
    }
}
