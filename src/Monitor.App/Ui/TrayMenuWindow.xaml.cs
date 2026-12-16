using System.Windows;
using Serilog;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Monitor.App.Ui;

/// <summary>
/// 托盘右键菜单：自绘成与主界面一致的样式（圆角卡片、13px 字号、跟随深浅色主题），
/// 取代 WinForms <c>ContextMenuStrip</c> 的 Windows 经典菜单外观。
/// </summary>
public partial class TrayMenuWindow : Window
{
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private bool _closing;
    private DateTime _shownAtUtc = DateTime.MinValue;

    /// <summary>弹出瞬间的前台窗口。激活失败时它仍等于「点之前的窗口」，用来区分「用户点了别处」。</summary>
    private IntPtr _foregroundAtShow = IntPtr.Zero;

    /// <summary>兜底的失焦检测：激活失败（前台窗口是管理员进程等）时 Deactivated 不会来。</summary>
    private readonly System.Windows.Threading.DispatcherTimer _focusWatch = new()
    {
        Interval = TimeSpan.FromMilliseconds(120)
    };

    /// <summary>
    /// 当前进程的 DPI 缩放（96→1.0，120→1.25）。程序是 system-DPI-aware，
    /// 因此用 WinForms 的 Graphics 取系统 DPI 即可，与 WinForms 返回的物理像素一致。
    /// </summary>
    private static double DpiScale
    {
        get
        {
            try
            {
                using var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero);
                return g.DpiX > 0 ? g.DpiX / 96.0 : 1.0;
            }
            catch
            {
                return 1.0;
            }
        }
    }

    private Brush _text = Brushes.Black;
    private Brush _hover = Brushes.Transparent;
    private Brush _danger = Brushes.Red;
    private Brush _accent = Brushes.DodgerBlue;

    public TrayMenuWindow()
    {
        InitializeComponent();
        // 位置完全由 AlignToAnchor 用物理像素决定；关掉 WPF 自己的启动定位，
        // 否则布局完成时会把窗口重新摆到 (0,0)，出现“有时贴图标、有时跑到左上角”。
        WindowStartupLocation = WindowStartupLocation.Manual;
        Deactivated += (_, _) =>
        {
            // 4.7.20 修复：旧逻辑要求「先收到 Activated 才允许失焦关闭」。但 Activate() 失败时
            // 窗口永远拿不到焦点，也就永远不关——用户实测「点多少次右键就叠多少个菜单」。
            // 改成按时间判断：显示后 200ms 内的失焦忽略（防止刚 Show 就被判失焦），之后失焦即关。
            if ((DateTime.UtcNow - _shownAtUtc).TotalMilliseconds < 200) return;
            CloseMenu();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) CloseMenu();
        };
        Closed += (_, _) =>
        {
            _focusWatch.Stop();
            UiTrace("Closed", "menu closed");
        };
        // 点菜单以外的地方要关掉。Deactivated 是主路径（窗口真的拿到焦点时），
        // 但本窗口是 Topmost + 无激活显示，若被系统拒绝抢焦点，Deactivated 永远不来——
        // 那就是用户报的「点别处菜单不消失」。所以再加一条只看「前台窗口是否还是本该的那个」的兜底。
        _focusWatch.Tick += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if ((DateTime.UtcNow - _shownAtUtc).TotalMilliseconds < 120) return;
            var fg = GetForegroundWindow();
            if (fg == hwnd) return;
            if (fg == IntPtr.Zero) return;
            // 前台既不是我们、也不是弹出前那个窗口 ⇒ 用户点了别处。
            if (_foregroundAtShow != IntPtr.Zero && fg != _foregroundAtShow)
            {
                UiTrace("Close.focusWatch", $"fg={fg} prev={_foregroundAtShow}");
                CloseMenu();
            }
        };
    }

    /// <summary>
    /// 关闭菜单。失焦关闭与点击关闭可能同时发生，重复调用 Close() 会在“窗口关闭中”抛
    /// InvalidOperationException 并把进程带走，所以这里加一次性守卫。
    /// </summary>
    public void CloseMenu()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); } catch { }
    }

    /// <summary>构建并弹出菜单，锚定在托盘图标附近。</summary>
    public void ShowMenu(System.Drawing.Point anchor, bool miniEnabled, Action openConsole, Action toggleMini, Action exit)
        => ShowItems(anchor, "Sentinel 托盘菜单", new[]
        {
            MenuItemSpec.Action("打开控制台", openConsole),
            MenuItemSpec.Toggle("显示迷你悬浮窗", miniEnabled, toggleMini),
            MenuItemSpec.Divider(),
            MenuItemSpec.Action("退出 Sentinel", exit, danger: true)
        });

    /// <summary>
    /// 弹出任意菜单（4.7.22）：托盘与 HUD 右键共用同一套自绘样式与定位逻辑，
    /// 避免出现「托盘是自绘菜单、HUD 还是 Windows 经典菜单」的风格断裂。
    /// </summary>
    public void ShowItems(System.Drawing.Point anchor, string title, IReadOnlyList<MenuItemSpec> items, int? alignRight = null)
    {
        Title = title;
        _alignRight = alignRight;
        // 失焦关闭的时间闸门基准（构造时记录一次已不够：窗口可能被复用/多次弹出）。
        _shownAtUtc = DateTime.UtcNow;
        ApplyTheme();

        Items.Children.Clear();
        foreach (var item in items)
        {
            if (item.Separator) { AddSeparator(); continue; }
            if (item.IsToggle) AddToggle(item.Text, item.Checked, item.Run);
            else AddAction(item.Text, item.Run, item.Danger);
        }

        // 内容还没进布局时窗口 DesiredSize 高度是 0，直接用它会算错位置并让窗口先出现在 (0,0)；
        // 这里先量 Items（行栈），把窗口尺寸确定下来再摆位显示。
        Items.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var content = Items.DesiredSize;
        var width = Math.Max(Root.MinWidth, content.Width + 10) + 32;   // + Items 内边距 5*2 + 外层阴影留白 16*2
        var height = content.Height + 10 + 32;

        // 定位（4.7.19 重做）：之前用「物理像素 ÷ DpiScale = DIP」再赋左 WPF 的 Left/Top，
        // 在本机（3840x2160 @150%，另有左侧 800x1280 副屏）上仍然偏出 1200 多像素——
        // WPF 的 DIP 换算与 system-DPI-aware 进程的 Cursor/Screen 坐标并不总是同一个比例，
        // 中间任何一次隐式转换都会把菜单扔到半个屏幕外。
        // 现在只做一件事：全部用**物理像素**算，再用 SetWindowPos 直接摆 HWND，
        // 不经过任何 DIP 转换；尺寸也以窗口真实矩形为准（SizeToContent 会改掉 Width/Height）。
        // 4.7.22：尺寸交给 WPF 的 SizeToContent 自己算。实测预先 Measure 出来的 DesiredSize
        // 比模板应用后的最终窗高大 30px 左右，按它算位置会让菜单底边离光标差 30px。
        // 所以这里不做尺寸干预，定位统一在「显示之后、按真实矩形」完成。
        _anchor = anchor;
        // 记录「弹出前谁在前台」——这是判断“用户点了别处”的基准，必须在 Show() 之前取。
        _foregroundAtShow = GetForegroundWindow();
        Show();
        AlignToAnchor(_anchor);
        // 4.7.22 修正：**不再抢焦点**。菜单是无激活显示的 Topmost 窗口，强行 Activate() 在
        // NotifyIcon 消息回调里经常被系统拒绝，结果 Activate 失败时 WPF 仍会补一次
        // Deactivated，菜单刚出现就被自己的失焦逻辑关掉（实测点完图标闪一下消失）。
        // 不抢焦点也不影响点菜单项——鼠标点击照样能落到窗口上；判断“点别处”改为只看
        // 前台窗口是不是还是弹出前那个（见 _focusWatch）。
        _focusWatch.Start();
        // 4.7.22：Show() 之后 WPF 还会跑一轮布局（SizeToContent 会重算尺寸），
        // 布局会把窗口摆回默认位置——表现就是「有时贴图标、有时飘到屏幕角落」。
        // 因此在布局完成与首帧渲染后再各校正一次（都是幂等的 SetWindowPos）。
        Dispatcher.BeginInvoke(new Action(() => AlignToAnchor(_anchor)), System.Windows.Threading.DispatcherPriority.Loaded);
        ContentRendered += OnContentRendered;
        // 首次打开时字体/模板加载会让窗高再变一次，用一次性的 220ms 定时器按最终矩形再校正一遍。
        // WPF 在显示后的头几百毫秒里会反复改窗高（模板/字体/阴影逐个就位），
        // 单次延时校正总会赶上某个中间尺寸，所以这里给一段有限期的收敛窗口：
        // 每 100ms 按当时的真实矩形重摆一次，最多 8 次（0.8s）后停止，不无限轮询。
        var tries = 0;
        var settle = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        settle.Tick += (_, _) =>
        {
            AlignToAnchor(_anchor);
            if (++tries >= 8) settle.Stop();
        };
        settle.Start();
        return;
    }

    private System.Drawing.Point _anchor;

    /// <summary>非空时右边缘对齐到该物理像素（托盘图标右缘），否则用「光标 x + 16」。</summary>
    private int? _alignRight;

    private void OnContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnContentRendered;
        AlignToAnchor(_anchor);
    }

    /// <summary>按物理像素把窗口贴到托盘图标上方（右侧对齐、底部留 8px）。</summary>
    private void AlignToAnchor(System.Drawing.Point anchor)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (!GetWindowRect(hwnd, out var rect)) return;
        var w = Math.Max(rect.Right - rect.Left, 1);
        var h = Math.Max(rect.Bottom - rect.Top, 1);

        var work = System.Windows.Forms.Screen.FromPoint(anchor).WorkingArea;
        // 4.7.22：右缘对齐优先——托盘图标宽度随缩放变化，用「光标 x + 16」总会略微探出图标右缘。
        var left = _alignRight.HasValue ? _alignRight.Value - w : anchor.X - w + 16;
        var top = anchor.Y - h - 8;
        if (top < work.Top) top = anchor.Y + 8;                       // 托盘在屏幕顶端时向下展开
        left = Math.Clamp(left, work.Left + 8, work.Right - w - 8);
        top = Math.Clamp(top, work.Top + 8, work.Bottom - h - 8);

        // 两套都写：WPF 的 Left/Top 用 DIP（防止布局阶段自己把窗口摆回 0,0），
        // 再用 SetWindowPos 以物理像素做最终校正（WPF 的 DIP 换算和实际屏幕并不总是同一比例）。
        var dpi = VisualTreeHelper.GetDpi(this);
        if (dpi.DpiScaleX > 0 && dpi.DpiScaleY > 0)
        {
            Left = left / dpi.DpiScaleX;
            Top = top / dpi.DpiScaleY;
        }
        SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        UiTrace("Shown", $"left={left} top={top} size={w}x{h} anchor={anchor.X},{anchor.Y} work={work.Left},{work.Top},{work.Right},{work.Bottom}");
    }

    private void ApplyTheme()
    {
        var dark = global::Monitor.App.App.IsDarkTheme;
        Root.Background = Brush(dark ? "#2C2C2E" : "#FFFFFF");
        Root.BorderBrush = Brush(dark ? "#3A3A3C" : "#E5E5EA");
        _text = Brush(dark ? "#F5F5F7" : "#1D1D1F");
        _hover = Brush(dark ? "#3A3A3C" : "#F0F0F4");
        _danger = Brush(dark ? "#FF6961" : "#C0271E");
        _accent = Brush("#0A84FF");
        Resources["TrayHover"] = _hover;
        Shadow.Opacity = dark ? 0.45 : 0.16;
    }

    private void AddAction(string text, Action run, bool danger = false)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = danger ? _danger : _text
        };
        var row = NewRow(label, text, null);
        row.Click += (_, _) =>
        {
            UiTrace("Click", text);
            try { run(); }
            catch (Exception ex)
            {
                Log.Warning(ex, "托盘菜单动作失败");
                UiTrace("Click.runError", ex.GetType().Name + ": " + ex.Message);
            }
            Dispatcher.BeginInvoke(new Action(CloseMenu), System.Windows.Threading.DispatcherPriority.Background);
        };
        Items.Children.Add(row);
    }

    private void AddToggle(string text, bool enabled, Action run)
    {
        var box = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1.4),
            BorderBrush = enabled ? _accent : Brush("#8E8E93"),
            Background = enabled ? _accent : Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 9, 0)
        };
        if (enabled)
        {
            box.Child = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 3,8 L 6.2,11 L 11,4.6"),
                Stroke = Brushes.White,
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
        }

        var label = new TextBlock
        {
            Text = text,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _text
        };

        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(box);
        content.Children.Add(label);

        var row = NewRow(content, text, enabled ? "已开启" : "已关闭");
        row.Click += (_, _) =>
        {
            UiTrace("Click", $"{text} enabled={enabled}");
            try { run(); }
            catch (Exception ex)
            {
                Log.Warning(ex, "托盘菜单动作失败");
                UiTrace("Click.runError", ex.GetType().Name + ": " + ex.Message);
            }
            // Close() 不能在同一调用栈里同步执行：UIA Invoke / 输入回调里关窗会重入消息泵并卡死
            Dispatcher.BeginInvoke(new Action(CloseMenu), System.Windows.Threading.DispatcherPriority.Background);
        };
        Items.Children.Add(row);
    }

    private void AddSeparator()
    {
        Items.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(10, 5, 10, 5),
            Background = new SolidColorBrush(Color.FromArgb(38, 128, 128, 128))
        });
    }

    private Button NewRow(object content, string name, string? state)
    {
        var row = new Button
        {
            Style = (Style)Resources["TrayRow"],
            Content = content
        };
        AutomationProperties.SetName(row, name);
        if (state != null) AutomationProperties.SetItemStatus(row, state);
        return row;
    }

    private static void UiTrace(string evt, string detail)
        => Infrastructure.Diagnostics.UiTrace.Write("TrayMenu." + evt, detail);

    private static SolidColorBrush Brush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
