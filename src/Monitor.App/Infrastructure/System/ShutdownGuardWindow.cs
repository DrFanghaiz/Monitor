using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Serilog;

namespace Monitor.App.Infrastructure.System;

/// <summary>在自己的窗口线程上处理系统关机请求，独立于桌面控制台。</summary>
internal sealed class ShutdownGuardWindow : IDisposable
{
    private const int QueryEndSession = 0x0011;
    private const int EndSessionCritical = 0x40000000;
    private const int WindowStylePopup = unchecked((int)0x80000000);
    private const string Reason = "有计算进程正在运行。关机或重启可能中断计算。";
    private readonly Func<bool> _shouldBlock;
    private volatile Dispatcher? _dispatcher;
    private volatile bool _disposed;

    public ShutdownGuardWindow(Func<bool> shouldBlock)
    {
        _shouldBlock = shouldBlock;
        var thread = new Thread(Run) { IsBackground = true, Name = "Sentinel shutdown guard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void Run()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        _dispatcher = dispatcher;
        if (_disposed) return;

        try
        {
            // 系统向顶层窗口发出关机通知。即使窗口隐藏，也要提前登记阻止原因。
            using var window = new HwndSource(new HwndSourceParameters("Sentinel")
            {
                WindowStyle = WindowStylePopup
            });
            var handle = window.Handle;
            var requested = false;
            void SetReason(bool active)
            {
                if (requested == active) return;
                requested = active;
                var ok = active ? ShutdownBlockReasonCreate(handle, Reason) : ShutdownBlockReasonDestroy(handle);
                if (!ok)
                    Log.Warning("Could not {Action} the Windows shutdown guard reason (error {Win32Error})",
                        active ? "register" : "clear", Marshal.GetLastWin32Error());
            }

            window.AddHook((IntPtr _, int message, IntPtr _, IntPtr flags, ref bool handled) =>
            {
                if (message == QueryEndSession && (flags.ToInt64() & EndSessionCritical) == 0)
                {
                    var block = _shouldBlock();
                    SetReason(block);
                    handled = block;
                }
                return IntPtr.Zero;
            });
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => SetReason(_shouldBlock());
            SetReason(_shouldBlock());
            timer.Start();
            try
            {
                Dispatcher.Run();
            }
            finally
            {
                timer.Stop();
                SetReason(false);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Windows shutdown guard stopped");
        }
    }

    public void Dispose()
    {
        _disposed = true;
        var dispatcher = _dispatcher;
        if (dispatcher is { HasShutdownStarted: false })
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr window, string reason);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr window);
}
