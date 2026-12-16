using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.Wpf;
using Microsoft.Web.WebView2.Core;
using Monitor.App.Infrastructure.Diagnostics;
using Serilog;

namespace Monitor.App;

public partial class MainWindow : Window
{
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_ENTERSIZEMOVE = 0x0231;
    private const int WM_EXITSIZEMOVE = 0x0232;

    private readonly DispatcherTimer _chromeTimer;
    // 概览只保存最近 15 分钟的资源曲线，等这段记录自然过期再回收浏览器。
    private readonly DispatcherTimer _trayTimer = new() { Interval = TimeSpan.FromMinutes(15) };
    private BlazorWebView? _consoleWebView;
    private CoreWebView2? _core;
    private bool _consoleClosed;
    private bool _recoveringConsole;
    private long? _lastConsoleRecovery;
    private bool _dark;
    private int _tick;
    private const int BackgroundDelaySeconds = 10;
    private int _inactiveTicks;
    private string? _chipColor;
    internal static bool ConsoleHidden { get; private set; }
    internal static event Action<bool>? ConsoleVisibilityChanged;
    private bool _pendingMaximizedDrag;
    private Point _maximizedDragOrigin;

    // ---- 左右边缘缩放 ----
    // WebView 四周留了 6px 内缩，父窗口能收到 WM_NCHITTEST，WndProc 直接返回缩放命中即可。
    // 4.7.6 之前还有一套 SetWindowsHookEx(WH_MOUSE_LL) 的低级鼠标钩子，但 SetWindowsHookEx
    // 从未被调用过（死代码），4.7.7 清理时一并删除，避免误以为鼠标钩子在生效。
    // 4.7.24：补齐八向缩放（原来只有左右两边可拖，上下边和四个角都没有命中）。
    private const int HTLEFT = 10, HTRIGHT = 11;
    private const int HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    /// <summary>边缘命中宽度（DIP）。窗口边框本身不可见，8px 左右是桌面应用常见手感。</summary>
    private const double ResizeEdge = 8;

    public MainWindow() : this(startInTray: false) { }

    internal MainWindow(bool startInTray)
    {
        InitializeComponent();
        var wa = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Min(1100, wa.Width * 0.82));
        Height = Math.Max(MinHeight, Math.Min(720, wa.Height * 0.82));
        ClampToWorkArea();
        StateChanged += (_, _) => UpdateMaxButton();
        TitleBar.MouseMove += TitleBar_MouseMove;
        TitleBar.MouseLeftButtonUp += (_, _) => _pendingMaximizedDrag = false;
        // 正常关窗（退出应用）和"关闭按钮隐藏到托盘"是两条路径，用日志区分是谁触发的
        Closing += (_, _) => UiTrace.Write("MainWindow.Closing", UiTrace.Describe(this, "main"));
        if (startInTray)
            IsVisibleChanged += OpenConsoleWhenShown;
        else
            OpenConsole();

        UpdateClock();
        _chromeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _chromeTimer.Tick += (_, _) =>
        {
            UpdateClock();
            _tick++;
            if (_tick % 2 == 0) UpdateStatusChip();
            // 窗口仍可见时保留实时刷新。短暂切换应用不触发浏览器回收。
            if (IsActive || _core == null || _inactiveTicks >= BackgroundDelaySeconds) return;
            _inactiveTicks++;
            if (_inactiveTicks == BackgroundDelaySeconds) SetMemoryTarget(_core, low: true);
        };
        Activated += (_, _) =>
        {
            if (_inactiveTicks == BackgroundDelaySeconds && !ConsoleHidden && _core != null)
                SetMemoryTarget(_core, low: false);
            _inactiveTicks = 0;
        };
        _trayTimer.Tick += ReleaseIdleConsole;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && !_consoleClosed && _consoleWebView != null) _trayTimer.Start();
            else _trayTimer.Stop();
            UpdateConsoleVisibility();
        };
        StateChanged += (_, _) => UpdateConsoleVisibility();
        UpdateConsoleVisibility();
        if (global::Monitor.App.App.IsDarkTheme)
            ApplyTitleBarTheme("dark");
    }

    // ---------------- 标题栏时钟与状态 ----------------
    private void UpdateConsoleVisibility()
    {
        var hidden = !IsVisible || WindowState == WindowState.Minimized;
        if (ConsoleHidden == hidden) return;
        ConsoleHidden = hidden;
        if (hidden)
            _chromeTimer.Stop();
        else
        {
            UpdateClock();
            UpdateStatusChip();
            _chromeTimer.Start();
        }
        _inactiveTicks = 0;
        if (_core != null) SetMemoryTarget(_core, hidden);
        ConsoleVisibilityChanged?.Invoke(!hidden);
    }

    private static void SetMemoryTarget(CoreWebView2 core, bool low)
    {
        try
        {
            core.MemoryUsageTargetLevel = low
                ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
        }
        catch (NotImplementedException ex)
        {
            Log.Debug(ex, "WebView2 runtime does not support memory usage targets");
        }
    }

    private void UpdateClock()
        => TitleClock.Text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    private void UpdateStatusChip()
    {
        var st = App.StatusService?.GetSidebarStatus();
        // 4.7.19：和侧栏共用一份映射，避免两处文案/配色漂移（旧版这里 unknown 也是红色“疑似占用”）。
        var look = Ui.StatusPresentation.For(st?.Status, st?.ComputeBusy ?? false, st?.IsRemote ?? false,
            st?.Conflict ?? false, st?.IsTiming ?? false, st?.CurrentUser, computeStatus: st?.ComputeStatus);

        TitleChipText.Text = look.Text;
        if (_chipColor == look.Dot) return;
        _chipColor = look.Dot;
        TitleDot.Fill = Brush(look.Dot);
    }

    private async void Theme_Click(object sender, RoutedEventArgs e)
    {
        try { if (_core != null) await _core.ExecuteScriptAsync("monitorToggleTheme()"); }
        catch { }
    }

    private void OpenConsole()
    {
        try
        {
            var view = new BlazorWebView { HostPage = "wwwroot/index.html", Margin = new Thickness(6, 0, 6, 6) };
            view.SetResourceReference(BlazorWebView.ServicesProperty, "services");
            view.RootComponents.Add(new RootComponent
            {
                Selector = "#app",
                ComponentType = typeof(Monitor.App.Components.App)
            });
            view.BlazorWebViewInitialized += (_, e) => OnConsoleInitialized(view, e);
            _consoleWebView = view;
            WebHost.Children.Add(view);
            WebViewRecoveryPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not initialize the Sentinel console");
            WebViewRecoveryPanel.Visibility = Visibility.Visible;
        }
    }

    private void OpenConsoleWhenShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) return;
        IsVisibleChanged -= OpenConsoleWhenShown;
        OpenConsole();
    }

    private async void ReleaseIdleConsole(object? sender, EventArgs args)
    {
        _trayTimer.Stop();
        if (IsVisible || _consoleClosed || _recoveringConsole || _consoleWebView is not { } view || _core is not { } core)
            return;

        try
        {
            if (await core.ExecuteScriptAsync("window.monitorCanReleaseConsole?.()") != "true") return;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Log.Debug(ex, "Could not determine whether the tray console was idle");
            return;
        }

        // 查询期间可能重新打开、再次隐藏或发生浏览器恢复。只回收同一次隐藏的原控件。
        if (IsVisible || _trayTimer.IsEnabled || _consoleClosed || _recoveringConsole || !ReferenceEquals(view, _consoleWebView))
            return;
        _recoveringConsole = true;
        try
        {
            await CloseConsoleAsync(view);
            if (_consoleClosed) return;
            if (IsVisible) OpenConsole();
            else IsVisibleChanged += OpenConsoleWhenShown;
        }
        finally
        {
            _recoveringConsole = false;
        }
    }

    private void OnConsoleInitialized(BlazorWebView view, BlazorWebViewInitializedEventArgs e)
    {
        if (_consoleClosed || !ReferenceEquals(_consoleWebView, view)) return;
        var core = e.WebView.CoreWebView2;
        _core = core;
        _inactiveTicks = 0;
        if (ConsoleHidden) SetMemoryTarget(core, low: true);
        core.WebMessageReceived += OnWebMessageReceived;
        core.ProcessFailed += OnConsoleProcessFailed;
        if (_lastConsoleRecovery.HasValue) Log.Information("WebView2 console recovered");
    }

    private void OnConsoleProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (_consoleClosed || _recoveringConsole || _consoleWebView is not { } view
            || !ReferenceEquals(sender, _core)
            || e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessExited))
            return;

        Log.Warning("WebView2 console process failed ({FailureKind})", e.ProcessFailedKind);
        _recoveringConsole = true;
        // 退出 WebView2 回调后再销毁控件，避免在回调内部重新进入浏览器组件。
        _ = Dispatcher.InvokeAsync(() => RecoverConsoleAsync(view), DispatcherPriority.Background);
    }

    private async Task RecoverConsoleAsync(BlazorWebView view)
    {
        try
        {
            if (_consoleClosed || !ReferenceEquals(_consoleWebView, view)) return;
            var now = Environment.TickCount64;
            var autoRetry = _lastConsoleRecovery is not long previous || now - previous >= 30_000;
            _lastConsoleRecovery = now;
            await CloseConsoleAsync(view);
            if (_consoleClosed) return;
            if (autoRetry) OpenConsole();
            else WebViewRecoveryPanel.Visibility = Visibility.Visible;
        }
        finally
        {
            _recoveringConsole = false;
        }
    }

    private async Task CloseConsoleAsync(BlazorWebView view)
    {
        var core = _core;
        _core = null;
        _consoleWebView = null;
        if (core != null)
        {
            try
            {
                core.ProcessFailed -= OnConsoleProcessFailed;
                core.WebMessageReceived -= OnWebMessageReceived;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                Log.Debug(ex, "The console browser already disconnected during cleanup");
            }
        }
        try
        {
            WebHost.Children.Remove(view);
            await view.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not fully dispose the Sentinel console");
        }
    }

    private async void RetryWebView_Click(object sender, RoutedEventArgs e)
    {
        if (_consoleClosed || _recoveringConsole) return;
        _recoveringConsole = true;
        try
        {
            if (_consoleWebView is { } existing)
                await CloseConsoleAsync(existing);
            if (!_consoleClosed)
            {
                _lastConsoleRecovery = null;
                OpenConsole();
            }
        }
        finally
        {
            _recoveringConsole = false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _consoleClosed = true;
        _trayTimer.Stop();
        _chromeTimer.Stop();
        if (_consoleWebView is { } view)
            _ = CloseConsoleAsync(view);
        base.OnClosed(e);
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var type) && type.GetString() == "sentinel-theme"
                && root.TryGetProperty("theme", out var theme))
            {
                var themeName = theme.GetString() ?? "light";
                ApplyTitleBarTheme(themeName);
                (Application.Current as App)?.SaveThemePreference(themeName);
            }
            else if (root.TryGetProperty("type", out var rtype) && rtype.GetString() == "sentinel-resize"
                && root.TryGetProperty("dx", out var dxEl) && root.TryGetProperty("dy", out var dyEl)
                && WindowState != WindowState.Maximized)
            {
                Width = Math.Max(MinWidth, ActualWidth + dxEl.GetDouble());
                Height = Math.Max(MinHeight, ActualHeight + dyEl.GetDouble());
            }
        }
        catch
        {
        }
    }

    private void ApplyTitleBarTheme(string theme)
    {
        bool dark = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase);
        _dark = dark;
        // 托盘菜单等 WinForms/WPF 混合界面据此跟随同一份主题
        global::Monitor.App.App.IsDarkTheme = dark;
        TitleBar.Background = Brush(dark ? "#131820" : "#EEF2F7");
        TitleBar.BorderBrush = Brush(dark ? "#2A3442" : "#DFE5EC");
        TitleText.Foreground = Brush(dark ? "#F0F3F8" : "#1C232E");
        MinBtn.Foreground = Brush(dark ? "#F0F3F8" : "#1C232E");
        MaxBtn.Foreground = Brush(dark ? "#F0F3F8" : "#1C232E");
        CloseBtn.Foreground = Brush(dark ? "#F0F3F8" : "#1C232E");
        TitleClock.Foreground = Brush(dark ? "#AEBCCC" : "#5D6979");
        TitleChip.Background = Brush(dark ? "#232C39" : "#FFFFFF");
        TitleChip.BorderBrush = Brush(dark ? "#384453" : "#DFE5EC");
        TitleChipText.Foreground = Brush(dark ? "#F0F3F8" : "#1C232E");
        ThemeBtn.Foreground = Brush(dark ? "#F0F3F8" : "#1C232E");
        // 4.7.7 审计 P2-2：WebView 四周留了 6px 内缩（左右用于拖拽命中条、底部用于调整大小），
        // 这块底色跟随 Plan C 工作台壳体色，深浅色均无缝衔接。
        WebHost.Background = Brush(dark ? "#131820" : "#EEF2F7");
        WebViewRecoveryMessage.Foreground = TitleText.Foreground;
        Background = Brush(dark ? "#131820" : "#EEF2F7");
        // 排查用：主题到底被谁、以什么值应用了一次（多来源：配置启动 + 页面消息）
        UiTrace.Write("MainWindow.ApplyTitleBarTheme",
            $"{theme} -> dark={dark} titleBar={TitleBar.Background} webHost={WebHost.Background}");
        (Application.Current as App)?.RefreshMiniWindowTheme();
        UpdateStatusChip();
    }

    private static SolidColorBrush Brush(string hex)
        => new((Color)ColorConverter.ConvertFromString(hex));

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindButton(e.OriginalSource as DependencyObject) != null)
            return;

        if (e.ClickCount == 2)
        {
            _pendingMaximizedDrag = false;
            ToggleMaximize();
            e.Handled = true;
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            if (WindowState == WindowState.Maximized)
            {
                _pendingMaximizedDrag = true;
                _maximizedDragOrigin = e.GetPosition(this);
            }
            else
            {
                _pendingMaximizedDrag = false;
                try { DragMove(); } catch { }
            }
        }
    }

    private void TitleBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_pendingMaximizedDrag || e.LeftButton != MouseButtonState.Pressed || WindowState != WindowState.Maximized)
            return;
        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _maximizedDragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _maximizedDragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _pendingMaximizedDrag = false;
        var ratioX = ActualWidth > 0 ? Math.Clamp(pos.X / ActualWidth, 0.05, 0.95) : 0.5;
        var cursor = System.Windows.Forms.Cursor.Position;
        var work = System.Windows.Forms.Screen.FromPoint(cursor).WorkingArea;
        var toDip = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var cursorDip = toDip.Transform(new Point(cursor.X, cursor.Y));
        var workTopLeftDip = toDip.Transform(new Point(work.Left, work.Top));
        var workBottomRightDip = toDip.Transform(new Point(work.Right, work.Bottom));

        var restoreWidth = RestoreBounds.Width > 0 && !double.IsInfinity(RestoreBounds.Width) ? RestoreBounds.Width : Width;
        var restoreHeight = RestoreBounds.Height > 0 && !double.IsInfinity(RestoreBounds.Height) ? RestoreBounds.Height : Height;
        WindowState = WindowState.Normal;
        UpdateMaxButton();

        var maxLeft = Math.Max(workTopLeftDip.X, workBottomRightDip.X - restoreWidth);
        var maxTop = Math.Max(workTopLeftDip.Y, workBottomRightDip.Y - Math.Max(38, restoreHeight));
        Left = Math.Clamp(cursorDip.X - restoreWidth * ratioX, workTopLeftDip.X, maxLeft);
        Top = Math.Clamp(cursorDip.Y - Math.Min(pos.Y, TitleBar.ActualHeight / 2), workTopLeftDip.Y, maxTop);
        try { DragMove(); } catch { }
    }

    private static Button? FindButton(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is Button b) return b;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    /// <summary>默认尺寸按工作区收缩，避免在小屏/高缩放下窗口底部超出屏幕而无法拖拽。</summary>
    private void ClampToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        if (Width > wa.Width - 80) Width = Math.Max(MinWidth, wa.Width - 80);
        if (Height > wa.Height - 80) Height = Math.Max(MinHeight, wa.Height - 80);
        if (Width < MinWidth) Width = MinWidth;
        if (Height < MinHeight) Height = MinHeight;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        UiTrace.Write("MainWindow.CloseClick", $"sender={sender?.GetType().Name} app={Application.Current?.GetType().Name ?? "<null>"}");
        if (Application.Current is App app)
            app.HideToTray();
        else
            Close();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateMaxButton();
    }

    private void UpdateMaxButton()
    {
        bool max = WindowState == WindowState.Maximized;
        MaxBtn.Content = max ? "\uE923" : "\uE922"; // 还原 / 最大化
        MaxBtn.ToolTip = max ? "还原" : "最大化";
    }

    // ---------------- 原生窗口消息 ----------------
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
            TryEnableRoundedCorners(source.Handle);
        }
    }

    /// <summary>Windows 11 用 DWM 圆角；旧系统回退到窗口区域裁剪。</summary>
    private void TryEnableRoundedCorners(IntPtr hwnd)
    {
        try
        {
            int pref = DWMWCP_ROUND;
            int hr = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
            if (hr != 0)
            {
                ApplyRoundedRegion(hwnd);
                SizeChanged += (_, _) => ApplyRoundedRegion(hwnd);
            }
        }
        catch
        {
            try { ApplyRoundedRegion(hwnd); } catch { }
        }
    }

    private void ApplyRoundedRegion(IntPtr hwnd)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int radius = (int)Math.Round(12 * dpi.DpiScaleX);
            var rgn = CreateRoundRectRgn(0, 0, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX) + 1,
                (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY) + 1, radius * 2, radius * 2);
            if (rgn != IntPtr.Zero && SetWindowRgn(hwnd, rgn, true) == 0)
                DeleteObject(rgn);
        }
        catch { }
    }

    private void LeftEdge_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        BeginEdgeResize(10);
    }

    private void RightEdge_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        BeginEdgeResize(11);
    }

    private void BeginEdgeResize(int hitTest)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        ReleaseCapture();
        SendMessage(hwnd, 0x00A1, (IntPtr)hitTest, IntPtr.Zero);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (App.ShowConsoleMessage != 0 && msg == App.ShowConsoleMessage && Application.Current is App app)
        {
            Dispatcher.BeginInvoke(new Action(app.ShowMainWindow));
            handled = true;
            return IntPtr.Zero;
        }
        // 拖动/缩放期间暂停后台刷新：页面每秒整体重渲染一次，会和 WebView2 的重绘抢主线程，
        // 表现就是拖边框时一顿一顿。这里只置一个静态标记，由各定时器自己让路。
        if (msg == WM_ENTERSIZEMOVE) App.IsUserResizing = true;
        else if (msg == WM_EXITSIZEMOVE) App.IsUserResizing = false;
        // 四边 + 四角显式返回缩放命中：WebView 已内缩 6px，父窗口能收到这里的消息；
        // 即使 WindowChrome 未接管，也能保证光标变成对应的缩放光标并进入系统缩放。
        if (msg == WM_NCHITTEST && WindowState != WindowState.Maximized)
        {
            var raw = lParam.ToInt32();
            var screen = new Point((short)(raw & 0xFFFF), (short)((raw >> 16) & 0xFFFF));
            var pt = PointFromScreen(screen);
            var w = ActualWidth;
            var h = ActualHeight;
            if (w > 0 && h > 0)
            {
                // 右上角标题栏按钮区（最外侧 4×4 极角除外）不触发顶部和右侧缩放，保证关闭按钮右边缘可直接点击。
                var inTopRightCorner = pt.X >= w - 4 && pt.Y <= 4;
                var inCaptionButtons = pt.Y <= 38 && pt.X >= w - 184 && !inTopRightCorner;
                var left = pt.X <= ResizeEdge;
                var right = pt.X >= w - ResizeEdge && !inCaptionButtons;
                var top = pt.Y <= ResizeEdge && !inCaptionButtons;
                var bottom = pt.Y >= h - ResizeEdge;

                if (top && left) { handled = true; return (IntPtr)HTTOPLEFT; }
                if (top && right) { handled = true; return (IntPtr)HTTOPRIGHT; }
                if (bottom && left) { handled = true; return (IntPtr)HTBOTTOMLEFT; }
                if (bottom && right) { handled = true; return (IntPtr)HTBOTTOMRIGHT; }
                if (top) { handled = true; return (IntPtr)HTTOP; }
                if (bottom) { handled = true; return (IntPtr)HTBOTTOM; }
                if (left) { handled = true; return (IntPtr)HTLEFT; }
                if (right) { handled = true; return (IntPtr)HTRIGHT; }
            }
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);
}
