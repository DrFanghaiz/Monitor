namespace Monitor.App.Services;

/// <summary>时间显示工具（原 TimerService.FormatDuration 迁出，供远程会话等复用）。</summary>
public static class TimeFormat
{
    internal const int CompactDurationFromSeconds = 99 * 3600;

    public static string FormatDuration(int seconds)
    {
        var v = Math.Max(0, seconds);
        var h = v / 3600;
        var m = (v % 3600) / 60;
        var s = v % 60;
        return $"{h:D2}:{m:D2}:{s:D2}";
    }

    public static string FormatCompactDuration(int seconds)
        => seconds < CompactDurationFromSeconds ? FormatDuration(seconds)
            : $"{seconds / 86400} 天 {(seconds % 86400) / 3600} 小时";
}
