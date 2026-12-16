using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Monitor.App.Infrastructure.System;

internal readonly record struct UuConnectionObservation(
    int ProcessId, long ProcessStartedUtc, long ObservedTicks, long ConnectionStartTicks, string NameToken)
{
    internal bool IsSameSession(UuConnectionObservation other) =>
        ProcessId == other.ProcessId && ProcessStartedUtc == other.ProcessStartedUtc
        && NameToken == other.NameToken
        && Math.Abs(ConnectionStartTicks - other.ConnectionStartTicks) <= 2 * Stopwatch.Frequency;

    internal static UuConnectionObservation? FromUi(
        int pid, long processStartedUtc, long observedTicks, string name, string? duration)
    {
        const string prefix = "连接时间";
        if (processStartedUtc == 0 || string.IsNullOrWhiteSpace(name)
            || duration == null || !duration.StartsWith(prefix, StringComparison.Ordinal)
            || !TimeSpan.TryParseExact(duration[prefix.Length..].Trim().TrimStart('：', ':').Trim(),
                @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var elapsed))
            return null;

        long start = observedTicks - (long)elapsed.TotalSeconds * Stopwatch.Frequency;
        return start < 0 ? null : new(pid, processStartedUtc, observedTicks, start,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))));
    }
}
