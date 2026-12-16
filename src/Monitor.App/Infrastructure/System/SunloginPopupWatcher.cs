using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Serilog;

namespace Monitor.App.Infrastructure.System;

internal sealed class SunloginPopupWatcher : IDisposable
{
    private readonly object _gate = new();
    private readonly SunloginPopupCorrelator _correlator = new(Stopwatch.Frequency);
    private CancellationTokenSource? _pollCancellation;
    private bool _disposed;
    private int _fallbackCapturesRemaining;
    private long _nextFallbackCapture;
    private long _lastWarning = -60 * Stopwatch.Frequency;

    public void SetActive(bool running)
    {
        if (!running)
        {
            Stop();
            return;
        }

        lock (_gate)
        {
            if (_disposed || _pollCancellation != null) return;
            _pollCancellation = new CancellationTokenSource();
            var token = _pollCancellation.Token;
            _ = Task.Run(() => PollAsync(token));
        }
    }

    public void BeginSession(long ticks) { lock (_gate) _correlator.BeginSession(ticks); }
    public void EndSession(long ticks)
    {
        lock (_gate)
        {
            _fallbackCapturesRemaining = 0;
            _correlator.EndSession(ticks);
        }
    }
    public SunloginPopupResult Evaluate(long ticks) { lock (_gate) return _correlator.Evaluate(ticks); }
    public long CloseWatermark { get { lock (_gate) return _correlator.CloseWatermark; } }
    public string? ReadClosedDevice(long from, long to) { lock (_gate) return _correlator.ReadClosedDevice(from, to); }
    public void CommitHandoff(string name, long ticks) { lock (_gate) _correlator.CommitHandoff(name, ticks); }

    public void TryCaptureNotificationAreaFallback()
    {
        // Run GDI and OCR on the watcher, outside the occupancy tick and its lock.
        lock (_gate)
        {
            if (_pollCancellation == null) return;
            _fallbackCapturesRemaining = 3;
            _nextFallbackCapture = Stopwatch.GetTimestamp();
        }
    }

    private async Task PollAsync(CancellationToken token)
    {
        var seen = new Dictionary<IntPtr, (int Attempts, long AtTicks, string? Name)>();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
        try
        {
            do
            {
                try
                {
                    var windows = FindWindows();
                    foreach (var handle in seen.Keys.ToArray())
                        if (!windows.ContainsKey(handle)) seen.Remove(handle);

                    foreach (var (handle, bounds) in windows)
                    {
                        if (token.IsCancellationRequested) return;
                        long now = Stopwatch.GetTimestamp();
                        bool known = seen.TryGetValue(handle, out var previous);
                        if (known && (previous.Name != null || previous.Attempts >= 3)
                            && Stopwatch.GetElapsedTime(previous.AtTicks, now) < TimeSpan.FromSeconds(15))
                            continue;

                        var name = Capture(bounds, requireSunloginContext: false);
                        if (name != null && !string.Equals(previous.Name, name, StringComparison.OrdinalIgnoreCase))
                            Record(name, now, token);
                        seen[handle] = (previous.Attempts + 1, now, name ?? previous.Name);
                    }

                    bool fallback = false;
                    long fallbackTicks = Stopwatch.GetTimestamp();
                    lock (_gate)
                    {
                        if (token.IsCancellationRequested) return;
                        if (_fallbackCapturesRemaining > 0 && fallbackTicks >= _nextFallbackCapture)
                        {
                            fallback = _correlator.Evaluate(fallbackTicks).Status == SunloginPopupStatus.None;
                            _fallbackCapturesRemaining = fallback ? _fallbackCapturesRemaining - 1 : 0;
                            _nextFallbackCapture = fallbackTicks + 3 * Stopwatch.Frequency / 2;
                        }
                    }
                    if (fallback && Screen.PrimaryScreen is { } primary)
                    {
                        var area = primary.WorkingArea;
                        int width = Math.Min(area.Width, Math.Clamp(area.Width / 3, 600, 900));
                        int height = Math.Min(area.Height, Math.Clamp(area.Height / 3, 360, 520));
                        var name = Capture(new Rectangle(area.Right - width, area.Bottom - height, width, height),
                            requireSunloginContext: true);
                        if (name != null) Record(name, fallbackTicks, token);
                    }
                }
                catch (Exception ex)
                {
                    Warn(ex);
                }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void Record(string name, long now, CancellationToken token)
    {
        lock (_gate)
            if (!token.IsCancellationRequested) _correlator.RecordPopup(name, now);
    }

    private static Dictionary<IntPtr, Rectangle> FindWindows()
    {
        var screens = Screen.AllScreens;
        var owners = new Dictionary<uint, bool>();
        var windows = new Dictionary<IntPtr, Rectangle>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || IsIconic(handle) || !GetWindowRect(handle, out var rect))
                return true;
            var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            if (bounds.Width is < 140 or > 800 || bounds.Height is < 45 or > 420
                || !screens.Any(screen =>
                {
                    var area = screen.WorkingArea;
                    var screenBounds = screen.Bounds;
                    return bounds.Right >= area.Left + area.Width / 2
                        && bounds.Bottom >= area.Top + area.Height / 2
                        && area.Right - bounds.Right <= Math.Max(220, area.Width / 4)
                        && bounds.Right <= screenBounds.Right + 24
                        && area.Bottom - bounds.Bottom <= Math.Max(340, area.Height / 3)
                        && bounds.Bottom <= screenBounds.Bottom + 24;
                }))
                return true;

            GetWindowThreadProcessId(handle, out uint pid);
            if (!owners.TryGetValue(pid, out bool isSunlogin))
            {
                try
                {
                    using var process = Process.GetProcessById((int)pid);
                    var name = process.ProcessName;
                    isSunlogin = name.Contains("AweSun", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Sunlogin", StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
                {
                    // Window owner can exit during enumeration.
                }
                owners.Add(pid, isSunlogin);
            }
            if (isSunlogin) windows.Add(handle, bounds);
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private string? Capture(Rectangle bounds, bool requireSunloginContext)
    {
        try
        {
            bounds.Intersect(SystemInformation.VirtualScreen);
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;
            using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            using var enlarged = WindowsOcrEngine.Upscale2x(bitmap);
            var lines = WindowsOcrEngine.RecognizeLines(enlarged);
            if (lines != null) return SunloginPopupTextParser.TryExtractDeviceName(lines, requireSunloginContext);
            Warn(null);
        }
        catch (Exception ex) { Warn(ex); }
        return null;
    }

    private void Warn(Exception? ex)
    {
        lock (_gate)
        {
            long now = Stopwatch.GetTimestamp();
            if (now - _lastWarning < 60 * Stopwatch.Frequency) return;
            _lastWarning = now;
        }
        Log.Warning(ex, "Sunlogin popup capture or OCR unavailable");
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_pollCancellation == null) return;
            _pollCancellation.Cancel();
            _pollCancellation.Dispose();
            _pollCancellation = null;
            _fallbackCapturesRemaining = 0;
            _correlator.ClearPopups();
        }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Stop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out Rect bounds);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
}
