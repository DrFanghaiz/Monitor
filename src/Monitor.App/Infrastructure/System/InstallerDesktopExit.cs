using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Monitor.App.Infrastructure.System;

internal static class InstallerDesktopExit
{
    private const int GracefulExitTimeoutMs = 30_000;

    internal static EventWaitHandle CreateSignal()
    {
        using var current = Process.GetCurrentProcess();
        return new EventWaitHandle(false, EventResetMode.AutoReset, SignalName(current.Id, current.StartTime.ToFileTimeUtc()));
    }

    private static string SignalName(int id, long started) => $@"Local\Sentinel.App.UpgradeExit.{id}.{started}";

    internal static bool TryClose(string installedExecutable)
    {
        var installedPath = Path.GetFullPath(installedExecutable);
        if (!string.Equals(Path.GetFileName(installedPath), "Sentinel.App.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!File.Exists(installedPath)) return true;

        using var installer = Process.GetCurrentProcess();
        if (installer.SessionId == 0) return true;
        var processes = Process.GetProcessesByName("Sentinel.App");
        try
        {
            var targets = new List<Process>();
            var identities = new List<UniqueProcess>();
            foreach (var process in processes)
            {
                try
                {
                    if (process.Id == installer.Id || process.SessionId != installer.SessionId ||
                        !string.Equals(process.MainModule?.FileName, installedPath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var started = process.StartTime.ToFileTimeUtc();
                    if (EventWaitHandle.TryOpenExisting(SignalName(process.Id, started), out var signal))
                    {
                        using var request = signal;
                        request.Set();
                        if (!WaitForExit(process)) return false;
                        continue;
                    }
                    if (FileVersionInfo.GetVersionInfo(installedPath).FileVersion == "4.38.0.0" && RequestLegacyClose(process))
                    {
                        if (!WaitForExit(process)) return false;
                        continue;
                    }
                    identities.Add(new UniqueProcess(process.Id, (uint)started, (uint)(started >> 32)));
                    targets.Add(process);
                }
                catch (UnauthorizedAccessException) { return false; }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // An exited or inaccessible process is left alone. The existing singleton gate still applies.
                }
            }

            if (targets.Count == 0) return true;
            var result = RmStartSession(out var session, 0, new StringBuilder(33));
            if (result != 0)
            {
                Console.Error.WriteLine($"Restart Manager could not start (error {result}).");
                return false;
            }
            try
            {
                result = RmRegisterResources(session, 0, IntPtr.Zero, (uint)identities.Count, identities.ToArray(),
                    0, IntPtr.Zero);
                if (result != 0)
                {
                    Console.Error.WriteLine($"Restart Manager could not register the installed app (error {result}).");
                    return targets.All(process => process.HasExited);
                }

                // Register process identities only. The default shutdown mode never force-terminates an application.
                result = RmShutdown(session, 0, IntPtr.Zero);
                if (result != 0)
                    Console.Error.WriteLine($"Restart Manager did not complete the exit request (error {result}).");
                return result == 0 ? targets.All(process => process.WaitForExit(5000))
                    : targets.All(process => process.HasExited);
            }
            finally { RmEndSession(session); }
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static bool WaitForExit(Process process)
    {
        if (process.WaitForExit(GracefulExitTimeoutMs)) return true;
        Console.Error.WriteLine($"Sentinel PID {process.Id} did not exit after {GracefulExitTimeoutMs / 1000} seconds.");
        return false;
    }

    // 4.38 has no upgrade signal. Its main window handles a normal close even when hidden in the tray.
    private static bool RequestLegacyClose(Process process)
    {
        const int windowStyle = -16;
        const int resizableFrame = 0x00040000;
        const uint close = 0x0010;
        var window = IntPtr.Zero;
        var className = new StringBuilder(256);
        while ((window = FindWindowEx(IntPtr.Zero, window, null, "Sentinel")) != IntPtr.Zero)
        {
            GetWindowThreadProcessId(window, out var pid);
            if (pid != process.Id || process.HasExited || (GetWindowLong(window, windowStyle) & resizableFrame) == 0)
                continue;
            className.Clear();
            if (GetClassName(window, className, className.Capacity) == 0 ||
                !className.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal))
                continue;
            return PostMessage(window, close, IntPtr.Zero, IntPtr.Zero);
        }
        return false;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string title);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct UniqueProcess(int id, uint low, uint high)
    {
        public readonly int Id = id;
        public readonly uint CreationTimeLow = low;
        public readonly uint CreationTimeHigh = high;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);

    [DllImport("rstrtmgr.dll", ExactSpelling = true)]
    private static extern int RmRegisterResources(uint session, uint fileCount, IntPtr files,
        uint appCount, [In] UniqueProcess[] apps, uint serviceCount, IntPtr services);

    [DllImport("rstrtmgr.dll", ExactSpelling = true)]
    private static extern int RmShutdown(uint session, uint flags, IntPtr callback);

    [DllImport("rstrtmgr.dll", ExactSpelling = true)]
    private static extern int RmEndSession(uint session);
}
