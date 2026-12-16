namespace Monitor.App.Infrastructure.System;

// UI, fingerprint, and caches are memory-only boundaries. No real CLI is invoked.
public sealed record UuControllerUiInfo(string DisplayName, int Count, string? Duration)
{
    internal UuConnectionObservation? Connection { get; init; }
}
public static class UuControllerUi
{
    public static UuControllerUiInfo? Current { get; set; }
    public static UuControllerUiInfo? TryRead(bool bypassCache = false) => Current;
}
#if !REMOTE_IDENTITY_FIX
public class ProcessDetector
{
    public static (int Width, int Height)? FindUuSessionWindow() => (2048, 1152);
}

internal enum UuFileCorrelationStatus { None, Pending, Unique, Conflict, Incomplete, Provisional }
internal readonly record struct UuFileCorrelationResult(UuFileCorrelationStatus Status, string? DeviceId, long ReadyTicks = 0);
internal sealed class UuFileOpenTracker
{
    public bool HasUiRejection => false;
    public UuFileCorrelationResult Evaluate(long ticks, long? cutoffTicks = null) => default;
    public UuFileCorrelationResult InspectProvisional(long ticks) => default;
    public void LogUiRejection(string reason, string? fileId = null, string? uiId = null) { }
}
internal enum SunloginPopupStatus { None, Confirmed, Conflict }
internal readonly record struct SunloginPopupResult(SunloginPopupStatus Status, string? DeviceName, long? EventTicks);
internal sealed class SunloginPopupWatcher
{
    public SunloginPopupResult Evaluate(long ticks) => default;
}
#endif
