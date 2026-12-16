namespace Monitor.App.Models;

public sealed record GpuReading(string Name, float? Load, float? Temperature, float? Power,
    float? MemoryUsedMb, float? MemoryTotalMb)
{
    public double? MemoryFreeMb => FreeMemory(MemoryUsedMb, MemoryTotalMb);

    public static double? FreeMemory(double? used, double? total) => used is double u && total is double t
        && double.IsFinite(u) && double.IsFinite(t) && u >= 0 && t > 0 && u <= t ? t - u : null;
}

public sealed record DriveReading(string Name, long FreeBytes, long TotalBytes)
{
    public bool IsLow => FreeBytes < 5L * 1024 * 1024 * 1024 || FreeBytes < TotalBytes / 20;
}
