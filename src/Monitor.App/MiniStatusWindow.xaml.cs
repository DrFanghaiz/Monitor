using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Navigation;
using System.Windows.Threading;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Models;
using Monitor.App.Services;
using Monitor.App.Ui;
using Screen = System.Windows.Forms.Screen;
using ScreenPoint = System.Drawing.Point;

namespace Monitor.App;

public partial class MiniStatusWindow : Window
{
    private const double OuterLeft = 8;
    private const double OuterRight = 8;
    private const double OuterTop = 4;
    private const double OuterBottom = 12;
    private const double DotSlotSize = 32;
    private const double DotCircleSize = 16;
    private const double DotCollapsedOffset = (DotSlotSize - DotCircleSize) / 2; // 8 DIP
    private const double CapsuleCornerRadius = 16;
    private const double DetailMinWidth = 318;
    private const double DetailMaxWidth = 440;
    private const double HeaderMaxWidth = 480;

    private readonly AppSettings _settings;
    private readonly StatusService? _status;
    private readonly MiniOverlayState _visibility;
    private readonly Func<bool> _prefersReducedMotion;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _pointerTimer;
    private TrayMenuWindow? _menu;
    private AppStatus? _lastStatus;
    private MiniOverlayPresentation? _presentation;
    private bool _hiddenForFullscreen;
    private IntPtr _hwnd;
    private IntPtr _previousForeground;
    private ScreenPoint _anchor;
    private ScreenPoint _anchorBeforeDrag;
    private ScreenPoint? _pressAt;
    private bool _dragging;
    private bool _positioned;
    private bool _capsuleOpensLeft;
    private bool _surfaceOpen;
    private bool _isActivable;
    private bool _renderedIdentityPending;
    private int _animGeneration;
    private MiniOverlayMode _renderedMode = MiniOverlayMode.Dot;
    private string _renderedHeaderKey = "";
    private string _renderedSemanticKey = "";
    private double _targetSurfaceWidth = DotCircleSize;
    private double _targetSurfaceHeight = DotCircleSize;

    public MiniStatusWindow(AppSettings settings, StatusService? status)
        : this(settings, status, () => !SystemParameters.ClientAreaAnimation) { }

    internal MiniStatusWindow(AppSettings settings, StatusService? status, Func<bool> prefersReducedMotion)
    {
        InitializeComponent();
        _settings = settings;
        _status = status;
        _prefersReducedMotion = prefersReducedMotion;
        _visibility = new MiniOverlayState(settings.MiniWindowPinned);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => { Refresh(); UpdateFullscreenGuard(); };
        _pointerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _pointerTimer.Tick += (_, _) => SyncPointer();

        CapsuleClip.SizeChanged += (_, _) => UpdateRoundedClip();
        MouseEnter += (_, _) => SyncPointer();
        MouseLeave += (_, _) => SyncPointer();
        MouseRightButtonUp += OnMouseRightButtonUp;
        DotChrome.MouseLeftButtonDown += OnPointerDown;
        HeaderHitArea.MouseLeftButtonDown += OnPointerDown;
        MouseMove += OnPointerMove;
        MouseLeftButtonUp += OnPointerUp;
        LostMouseCapture += (_, _) => FinishPointer(allowClick: false);
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => ApplyVisualState(forceLayout: true), DispatcherPriority.Loaded);

        ApplyTheme();
        RenderSnapshot(null);
        Loaded += (_, _) =>
        {
            if (!_positioned)
            {
                var area = Screen.PrimaryScreen!.WorkingArea;
                _anchor = settings.MiniWindowAnchorX is int x && settings.MiniWindowAnchorY is int y
                    ? new ScreenPoint(x, y) : new ScreenPoint(area.Left + area.Width / 2, area.Top);
                _positioned = true;
            }
            ApplyVisualState(forceLayout: true);
            Refresh();
            _timer.Start();
            _pointerTimer.Start();
            SyncPointer();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _pointerTimer.Start();
                return;
            }
            _pointerTimer.Stop();
            FinishPointer(allowClick: false);
            _menu?.CloseMenu();
            _visibility.ResetInteraction();
            ResetSurfaceImmediately();
        };
        Closed += (_, _) => { _timer.Stop(); _pointerTimer.Stop(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        ApplyWindowActivationStyle(allowActivate: false);
    }

    private void UpdateRoundedClip()
    {
        double w = CapsuleClip.ActualWidth;
        double h = CapsuleClip.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double r = Math.Min(CapsuleCornerRadius, Math.Min(w, h) / 2.0);
        CapsuleClip.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
    }

    private void ResetSurfaceImmediately()
    {
        ++_animGeneration;
        RestoreForegroundAndNoActivate();
        ClearAnimation(CapsuleTransform, TranslateTransform.XProperty, DotCollapsedOffset);
        ClearAnimation(CapsuleTransform, TranslateTransform.YProperty, DotCollapsedOffset);
        ClearAnimation(CapsuleSurface, WidthProperty, DotCircleSize);
        ClearAnimation(CapsuleSurface, HeightProperty, DotCircleSize);
        ClearAnimation(HeaderTextCluster, OpacityProperty, 0);
        ClearAnimation(ToggleChevronButton, OpacityProperty, 0);
        ClearAnimation(DetailContainer, OpacityProperty, 0);
        ClearAnimation(DetailTransform, TranslateTransform.YProperty, 0);
        ClearAnimation(ChevronRotation, RotateTransform.AngleProperty, 0);
        HeaderTextCluster.Visibility = Visibility.Collapsed;
        ToggleChevronButton.Visibility = Visibility.Collapsed;
        DetailContainer.Visibility = Visibility.Collapsed;
        _surfaceOpen = false;
        _capsuleOpensLeft = false;
        CapsuleHost.FlowDirection = FlowDirection.LeftToRight;
        _renderedMode = MiniOverlayMode.Dot;
        _renderedHeaderKey = "";
        _renderedSemanticKey = "";
        _targetSurfaceWidth = DotCircleSize;
        _targetSurfaceHeight = DotCircleSize;
        if (_positioned && IsVisible) ResizeWindow(DotSlotSize, DotSlotSize);
    }

    private void ApplyWindowActivationStyle(bool allowActivate)
    {
        if (_hwnd == IntPtr.Zero) return;
        _isActivable = allowActivate;
        var ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        var next = allowActivate
            ? (ex | WS_EX_TOOLWINDOW) & ~WS_EX_NOACTIVATE
            : ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (next != ex) SetWindowLong(_hwnd, GWL_EXSTYLE, next);
    }

    private void RestoreForegroundAndNoActivate()
    {
        if (_isActivable) ApplyWindowActivationStyle(allowActivate: false);
        var previous = _previousForeground;
        _previousForeground = IntPtr.Zero;
        if (_hwnd != IntPtr.Zero && previous != IntPtr.Zero && GetForegroundWindow() == _hwnd && IsWindow(previous))
        {
            SetForegroundWindow(previous);
        }
    }

    private void ResizeWindow(double surfaceWidth, double surfaceHeight)
    {
        if (!_positioned || !IsVisible) return;
        double contentW = SnapDipToWholePixels(Math.Max(DotSlotSize, Math.Ceiling(surfaceWidth)));
        double contentH = Math.Max(DotSlotSize, Math.Ceiling(surfaceHeight));
        CapsuleHost.Width = contentW;
        CapsuleHost.Height = contentH;
        Width = contentW + OuterLeft + OuterRight;
        Height = contentH + OuterTop + OuterBottom;
        UpdateLayout();
        PlaceAtAnchor();
    }

    private static double SnapDipToWholePixels(double dip) => Math.Ceiling(dip / 4.0) * 4.0;

    private void PlaceAtAnchor()
    {
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out var rect)) return;
        var area = Screen.FromPoint(_anchor).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        int widthPx = rect.Right - rect.Left;
        int heightPx = rect.Bottom - rect.Top;
        int compactWidthPx = (int)Math.Ceiling((DotSlotSize + OuterLeft + OuterRight) * dpi.DpiScaleX);
        int compactHeightPx = (int)Math.Ceiling((DotSlotSize + OuterTop + OuterBottom) * dpi.DpiScaleY);
        int compactLeft = CompactLeft(area, dpi.DpiScaleX);

        int left = _capsuleOpensLeft
            ? compactLeft + compactWidthPx - widthPx
            : compactLeft;
        int clampedLeft = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - widthPx));
        int top = Math.Clamp(_anchor.Y, area.Top,
            Math.Max(area.Top, area.Bottom - (_surfaceOpen ? heightPx : compactHeightPx)));

        if (rect.Left != clampedLeft || rect.Top != top)
            SetWindowPos(_hwnd, HWND_TOPMOST, clampedLeft, top, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    private int CompactLeft(System.Drawing.Rectangle area, double scale)
    {
        int widthPx = (int)Math.Ceiling((DotSlotSize + OuterLeft + OuterRight) * scale);
        return Math.Clamp(_anchor.X - widthPx / 2, area.Left, Math.Max(area.Left, area.Right - widthPx));
    }

    private bool ShouldOpenLeft(System.Drawing.Rectangle area, double scale)
    {
        int compactLeft = CompactLeft(area, scale);
        int compactWidthPx = (int)Math.Ceiling((DotSlotSize + OuterLeft + OuterRight) * scale);
        double rightRoom = area.Right - compactLeft;
        double leftRoom = compactLeft + compactWidthPx - area.Left;
        return rightRoom < 360 * scale && leftRoom > rightRoom;
    }

    private void SyncPointer()
    {
        if (!IsVisible || _hwnd == IntPtr.Zero || !GetCursorPos(out var pointer) || !GetWindowRect(_hwnd, out var rect))
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var now = Environment.TickCount64;
        var mode = _visibility.Mode;

        int hitLeft, hitRight, hitBottom;
        int hitTop = rect.Top; // 包含顶部 4px 外边距，贴屏幕上沿即可稳定触发
        if (mode == MiniOverlayMode.Dot)
        {
            // 静置或收回中：仅红点槽区域触发悬停，避免胶囊缩回过程反复触发
            hitLeft = _capsuleOpensLeft
                ? rect.Right - (int)Math.Ceiling((OuterRight + DotSlotSize) * dpi.DpiScaleX)
                : rect.Left + (int)Math.Floor(OuterLeft * dpi.DpiScaleX);
            hitRight = _capsuleOpensLeft
                ? rect.Right - (int)Math.Floor(OuterRight * dpi.DpiScaleX)
                : rect.Left + (int)Math.Ceiling((OuterLeft + DotSlotSize) * dpi.DpiScaleX);
            hitBottom = rect.Top + (int)Math.Ceiling((OuterTop + DotSlotSize) * dpi.DpiScaleY);
        }
        else
        {
            // 展开态：使用目标胶囊轮廓（带 4px 缓冲），允许指针顺滑移入摘要/详情区域
            double capW = Math.Max(_targetSurfaceWidth, DotSlotSize);
            double capH = Math.Max(_targetSurfaceHeight, DotSlotSize);
            int padX = (int)Math.Ceiling(4 * dpi.DpiScaleX);
            int padY = (int)Math.Ceiling(4 * dpi.DpiScaleY);
            hitLeft = _capsuleOpensLeft
                ? rect.Right - (int)Math.Ceiling((OuterRight + capW) * dpi.DpiScaleX) - padX
                : rect.Left + Math.Max(0, (int)Math.Floor(OuterLeft * dpi.DpiScaleX) - padX);
            hitRight = _capsuleOpensLeft
                ? rect.Right - Math.Max(0, (int)Math.Floor(OuterRight * dpi.DpiScaleX) - padX)
                : rect.Left + (int)Math.Ceiling((OuterLeft + capW) * dpi.DpiScaleX) + padX;
            hitBottom = rect.Top + (int)Math.Ceiling((OuterTop + capH) * dpi.DpiScaleY) + padY;
        }

        bool inside = pointer.X >= hitLeft && pointer.X < hitRight
            && pointer.Y >= hitTop && pointer.Y < hitBottom;
        var notice = _visibility.Notice;
        _visibility.SetHover(inside, now);
        _visibility.Tick(now);
        // 保留 50 ms 的悬停和提示过期检测。未变化时无需重新排版或更新无障碍文本。
        if (_renderedMode != _visibility.Mode || notice != _visibility.Notice
            || _renderedIdentityPending != _visibility.IsIdentityPending)
            ApplyVisualState();
    }

    private void ApplyVisibility(bool refit = false) => ApplyVisualState(forceLayout: refit);

    private void ApplyVisualState(bool forceLayout = false, bool? reducedMotionOverride = null, bool userActivated = false)
    {
        // 若 15 秒身份等待刚刚到期，立即同步重算详情与摘要模型，防止头部与详情出现口径割裂
        if (_lastStatus != null && _renderedIdentityPending != _visibility.IsIdentityPending)
        {
            _renderedIdentityPending = _visibility.IsIdentityPending;
            _presentation = MiniOverlayPresentation.From(_lastStatus, _settings.PublicCoordinationUrl, _renderedIdentityPending);
            forceLayout = true;
        }

        var reducedMotion = reducedMotionOverride ?? _prefersReducedMotion();
        var mode = _visibility.Mode;
        var presentation = _presentation;

        // 仅在固定详情时允许激活；关闭详情后恢复 WS_EX_NOACTIVATE 并在仍占前台时把焦点归还原应用
        if (mode == MiniOverlayMode.Details)
        {
            if (!_isActivable) ApplyWindowActivationStyle(allowActivate: true);
        }
        else if (_isActivable || _previousForeground != IntPtr.Zero)
        {
            RestoreForegroundAndNoActivate();
        }

        UpdateDetailTexts(presentation);

        // 静置红点显示计算小圆点；展开态由文案直接呈现计算信息，保持红点干净
        ComputeDot.Visibility = mode == MiniOverlayMode.Dot && presentation is { Computing: true }
            ? Visibility.Visible : Visibility.Collapsed;

        // 头部优先级：控制冲突与远控采样异常始终高于旧连接/待确认通知，绝不被掩盖
        bool highPriorityAlert = presentation != null
            && (presentation.Alerts & (MiniOverlayAlert.Conflict | MiniOverlayAlert.Remote)) != MiniOverlayAlert.None
            && !_visibility.DisconnectNotice;

        string headerPrimary = "";
        string headerDuration = "";
        string headerSecondary = "";
        bool showChevron = mode is MiniOverlayMode.Summary or MiniOverlayMode.Details;

        if (mode == MiniOverlayMode.Notice)
        {
            if (highPriorityAlert && presentation != null)
            {
                headerPrimary = presentation.SummaryPrimary;
                headerDuration = presentation.SummaryDuration;
            }
            else
            {
                headerPrimary = _visibility.Notice ?? "";
            }
        }
        else if (mode is MiniOverlayMode.Summary or MiniOverlayMode.Details && presentation != null)
        {
            if (highPriorityAlert || _visibility.Notice == null)
            {
                headerPrimary = presentation.SummaryPrimary;
                headerDuration = presentation.SummaryDuration;
            }
            else
            {
                headerPrimary = _visibility.Notice;
            }
            headerSecondary = presentation.SummarySecondary;
        }

        var headerKey = $"{(int)mode}|{headerPrimary}|{headerDuration}|{headerSecondary}";
        // 仅对语义主体/事件切换做柔淡入，普通分钟计数或计算数刷新直接更新文字不闪暗
        var semanticKey = $"{(int)mode}|{headerPrimary}";
        bool modeChanged = mode != _renderedMode;
        bool headerTextChanged = !modeChanged && mode != MiniOverlayMode.Dot && headerKey != _renderedHeaderKey;
        bool semanticChanged = !modeChanged && mode != MiniOverlayMode.Dot && semanticKey != _renderedSemanticKey;

        if (!forceLayout && !modeChanged && !headerTextChanged)
        {
            return;
        }

        var previousMode = _renderedMode;
        _renderedMode = mode;
        _renderedHeaderKey = headerKey;
        _renderedSemanticKey = semanticKey;

        if (!_positioned || !IsVisible)
        {
            if (mode != MiniOverlayMode.Dot) ApplyContentTexts(mode, headerPrimary, headerDuration, headerSecondary, showChevron);
            return;
        }

        // 已经在静置红点态且无展开表面时，直接同步落定尺寸与锚点，不触发冗余 16→16 动画
        if (mode == MiniOverlayMode.Dot && previousMode == MiniOverlayMode.Dot && !_surfaceOpen)
        {
            ClearAnimation(CapsuleTransform, TranslateTransform.XProperty, DotCollapsedOffset);
            ClearAnimation(CapsuleTransform, TranslateTransform.YProperty, DotCollapsedOffset);
            ClearAnimation(CapsuleSurface, WidthProperty, DotCircleSize);
            ClearAnimation(CapsuleSurface, HeightProperty, DotCircleSize);
            ClearAnimation(HeaderTextCluster, OpacityProperty, 0);
            ClearAnimation(ToggleChevronButton, OpacityProperty, 0);
            ClearAnimation(DetailContainer, OpacityProperty, 0);
            HeaderTextCluster.Visibility = Visibility.Collapsed;
            ToggleChevronButton.Visibility = Visibility.Collapsed;
            DetailContainer.Visibility = Visibility.Collapsed;
            _capsuleOpensLeft = false;
            CapsuleHost.FlowDirection = FlowDirection.LeftToRight;
            _targetSurfaceWidth = DotCircleSize;
            _targetSurfaceHeight = DotCircleSize;
            ResizeWindow(DotSlotSize, DotSlotSize);
            return;
        }

        var area = Screen.FromPoint(_anchor).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        double scale = dpi.DpiScaleX;
        int compactLeft = CompactLeft(area, scale);
        int compactWidthPx = (int)Math.Ceiling((DotSlotSize + OuterLeft + OuterRight) * scale);

        bool expanding = mode != MiniOverlayMode.Dot;
        if (expanding && (!_surfaceOpen || _dragging))
        {
            _capsuleOpensLeft = ShouldOpenLeft(area, scale);
            CapsuleHost.FlowDirection = _capsuleOpensLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        }

        double availablePx = _capsuleOpensLeft
            ? compactLeft + compactWidthPx - area.Left
            : area.Right - compactLeft;
        double maxSurfaceWidth = Math.Max(DotSlotSize, Math.Floor(availablePx / scale) - OuterLeft - OuterRight);

        if (expanding) ApplyContentTexts(mode, headerPrimary, headerDuration, headerSecondary, showChevron);

        // 计算目标胶囊轮廓尺寸（长名称超限时优先截断名称列，保留时长、次要摘要与箭头列）
        double targetW = DotCircleSize;
        double targetH = DotCircleSize;
        double targetX = DotCollapsedOffset;
        double targetY = DotCollapsedOffset;
        double headerWidth = DotSlotSize;

        if (expanding)
        {
            double primaryW = MeasureTextWidth(SummaryPrimaryText, headerPrimary, dpi);
            double durationW = headerDuration.Length > 0
                ? MeasureTextWidth(SummaryDurationText, " · " + headerDuration, dpi) + 2
                : 0;
            double secondaryW = showChevron && headerSecondary.Length > 0
                ? 17 + MeasureTextWidth(SummarySecondaryText, headerSecondary, dpi) + 2
                : 0;
            double trailingW = showChevron ? 32 : 12;
            headerWidth = Math.Min(
                Math.Ceiling(30 + primaryW + 4 + durationW + secondaryW + trailingW),
                Math.Min(HeaderMaxWidth, maxSurfaceWidth));
            headerWidth = Math.Max(DotSlotSize + 24, headerWidth);

            targetW = headerWidth;
            targetH = DotSlotSize;
            targetX = 0;
            targetY = 0;

            if (mode == MiniOverlayMode.Details)
            {
                double detailMax = Math.Min(DetailMaxWidth, maxSurfaceWidth);
                double detailMin = Math.Min(DetailMinWidth, detailMax);
                double detailW = Math.Clamp(Math.Max(detailMin, headerWidth), detailMin, detailMax);
                DetailContainer.Width = detailW;
                DetailStack.Measure(new Size(detailW, double.PositiveInfinity));
                double detailH = Math.Ceiling(DetailStack.DesiredSize.Height);
                targetW = detailW;
                targetH = DotSlotSize + detailH;
            }
        }

        _targetSurfaceWidth = targetW;
        _targetSurfaceHeight = targetH;

        int gen = ++_animGeneration;

        // 扩张前先放大窗口，保证动画轮廓永不裁切；缩小时在动画落定后再收紧窗口
        double windowSurfaceW = Math.Max(CapsuleHost.Width > 0 ? CapsuleHost.Width : DotSlotSize, Math.Max(DotSlotSize, targetW));
        double windowSurfaceH = Math.Max(CapsuleHost.Height > 0 ? CapsuleHost.Height : DotSlotSize, Math.Max(DotSlotSize, targetH));
        if (expanding)
        {
            _surfaceOpen = true;
            HeaderTextCluster.Visibility = Visibility.Visible;
            ToggleChevronButton.Visibility = showChevron ? Visibility.Visible : Visibility.Collapsed;
            if (mode == MiniOverlayMode.Details) DetailContainer.Visibility = Visibility.Visible;
            ResizeWindow(windowSurfaceW, windowSurfaceH);
        }

        // 阴影层级随展开状态克制过渡（降低深色详情在浅色桌面上的厚重感）
        CapsuleShadow.BlurRadius = mode == MiniOverlayMode.Details ? 14 : expanding ? 11 : 8;
        CapsuleShadow.Opacity = App.IsDarkTheme
            ? (mode == MiniOverlayMode.Details ? 0.30 : expanding ? 0.26 : 0.20)
            : (mode == MiniOverlayMode.Details ? 0.16 : expanding ? 0.14 : 0.11);

        void Settle()
        {
            if (gen != _animGeneration) return;
            if (!expanding)
            {
                _surfaceOpen = false;
                HeaderTextCluster.Visibility = Visibility.Collapsed;
                ToggleChevronButton.Visibility = Visibility.Collapsed;
                DetailContainer.Visibility = Visibility.Collapsed;
                _capsuleOpensLeft = false;
                CapsuleHost.FlowDirection = FlowDirection.LeftToRight;
                ResizeWindow(DotSlotSize, DotSlotSize);
                return;
            }
            if (mode != MiniOverlayMode.Details)
            {
                DetailContainer.Visibility = Visibility.Collapsed;
            }
            ResizeWindow(targetW, targetH);
        }

        // 减少动态效果：立即切换到精确终态，不保留任何动画属性
        if (reducedMotion)
        {
            ClearAnimation(CapsuleTransform, TranslateTransform.XProperty, targetX);
            ClearAnimation(CapsuleTransform, TranslateTransform.YProperty, targetY);
            ClearAnimation(CapsuleSurface, WidthProperty, targetW);
            ClearAnimation(CapsuleSurface, HeightProperty, targetH);
            ClearAnimation(HeaderTextCluster, OpacityProperty, expanding ? 1 : 0);
            ClearAnimation(ToggleChevronButton, OpacityProperty, showChevron ? 1 : 0);
            ClearAnimation(DetailContainer, OpacityProperty, mode == MiniOverlayMode.Details ? 1 : 0);
            ClearAnimation(DetailTransform, TranslateTransform.YProperty, 0);
            ClearAnimation(ChevronRotation, RotateTransform.AngleProperty, mode == MiniOverlayMode.Details ? 180 : 0);
            Settle();
            if (userActivated && mode == MiniOverlayMode.Details) FocusForKeyboard();
            return;
        }

        bool fromDot = previousMode == MiniOverlayMode.Dot && expanding;
        bool toDetails = mode == MiniOverlayMode.Details && previousMode != MiniOverlayMode.Details;
        bool fromDetails = previousMode == MiniOverlayMode.Details && mode != MiniOverlayMode.Details;
        var morphDuration = TimeSpan.FromMilliseconds(
            !expanding ? (fromDetails ? 200 : 170)
            : toDetails ? 225
            : fromDot ? 210
            : 180);
        var morphEase = new CubicEase { EasingMode = expanding ? EasingMode.EaseOut : EasingMode.EaseInOut };

        AnimateDouble(CapsuleTransform, TranslateTransform.XProperty, targetX, morphDuration, morphEase);
        AnimateDouble(CapsuleTransform, TranslateTransform.YProperty, targetY, morphDuration, morphEase);
        AnimateDouble(CapsuleSurface, HeightProperty, targetH, morphDuration, morphEase);
        AnimateDouble(CapsuleSurface, WidthProperty, targetW, morphDuration, morphEase, Settle);

        AnimateDouble(ChevronRotation, RotateTransform.AngleProperty,
            mode == MiniOverlayMode.Details ? 180 : 0, TimeSpan.FromMilliseconds(180),
            new CubicEase { EasingMode = EasingMode.EaseOut });

        // 头部文案节奏：从红点展开时等轮廓展开约 80% 后再显字避免尾部半裁切；语义变化轻柔过渡；普通刷新无闪烁
        if (fromDot)
        {
            AnimateKeyframedOpacity(HeaderTextCluster, 0, 1, delayMs: 95, endMs: 205);
            if (showChevron) AnimateKeyframedOpacity(ToggleChevronButton, 0, 1, delayMs: 105, endMs: 210);
            else ClearAnimation(ToggleChevronButton, OpacityProperty, 0);
        }
        else if (!expanding)
        {
            AnimateKeyframedOpacity(HeaderTextCluster, HeaderTextCluster.Opacity, 0, delayMs: 0, endMs: 60);
            AnimateKeyframedOpacity(ToggleChevronButton, ToggleChevronButton.Opacity, 0, delayMs: 0, endMs: 50);
        }
        else if (semanticChanged)
        {
            AnimateDouble(HeaderTextCluster, OpacityProperty, 1, TimeSpan.FromMilliseconds(140),
                new CubicEase { EasingMode = EasingMode.EaseOut }, fromOverride: Math.Min(HeaderTextCluster.Opacity, 0.55));
            if (showChevron) AnimateDouble(ToggleChevronButton, OpacityProperty, 1, TimeSpan.FromMilliseconds(140),
                new CubicEase { EasingMode = EasingMode.EaseOut });
            else ClearAnimation(ToggleChevronButton, OpacityProperty, 0);
        }
        else
        {
            if (!HeaderTextCluster.HasAnimatedProperties) ClearAnimation(HeaderTextCluster, OpacityProperty, 1);
            if (showChevron)
            {
                if (!ToggleChevronButton.HasAnimatedProperties)
                    AnimateDouble(ToggleChevronButton, OpacityProperty, 1, TimeSpan.FromMilliseconds(140),
                        new CubicEase { EasingMode = EasingMode.EaseOut });
            }
            else ClearAnimation(ToggleChevronButton, OpacityProperty, 0);
        }

        // 详情区节奏：进入详情时轮廓先向下打开、内容轻滑淡入；退出详情时先于缩窄快速淡出，避免数字半裁切
        if (toDetails)
        {
            AnimateKeyframedOpacity(DetailContainer, 0, 1, delayMs: 85, endMs: 215);
            AnimateDouble(DetailTransform, TranslateTransform.YProperty, 0, TimeSpan.FromMilliseconds(200),
                new CubicEase { EasingMode = EasingMode.EaseOut }, fromOverride: -6);
        }
        else if (fromDetails)
        {
            AnimateKeyframedOpacity(DetailContainer, DetailContainer.Opacity, 0, delayMs: 0, endMs: 55);
            AnimateDouble(DetailTransform, TranslateTransform.YProperty, -4, TimeSpan.FromMilliseconds(55),
                new CubicEase { EasingMode = EasingMode.EaseIn });
        }
        else if (mode == MiniOverlayMode.Details)
        {
            // 不打断正在进行中的详情淡入动画
            if (!DetailContainer.HasAnimatedProperties)
            {
                ClearAnimation(DetailContainer, OpacityProperty, 1);
                ClearAnimation(DetailTransform, TranslateTransform.YProperty, 0);
            }
        }

        if (userActivated && mode == MiniOverlayMode.Details) FocusForKeyboard();
    }

    private void FocusForKeyboard()
    {
        try
        {
            var currentFg = GetForegroundWindow();
            var menuHwnd = _menu != null ? new WindowInteropHelper(_menu).Handle : IntPtr.Zero;
            if (currentFg != IntPtr.Zero && currentFg != _hwnd && currentFg != menuHwnd)
            {
                _previousForeground = currentFg;
            }
            Activate();
            if (ToggleChevronButton.Visibility == Visibility.Visible)
                Keyboard.Focus(ToggleChevronButton);
        }
        catch (InvalidOperationException) { }
    }

    private void ApplyContentTexts(MiniOverlayMode mode, string headerPrimary, string headerDuration,
        string headerSecondary, bool showChevron)
    {
        SummaryPrimaryText.Text = headerPrimary;
        SummaryDurationText.Text = headerDuration;
        SummaryDurationGroup.Visibility = headerDuration.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SummarySecondaryText.Text = headerSecondary;
        SummarySecondaryGroup.Visibility = showChevron && headerSecondary.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        ToggleChevronButton.ToolTip = mode == MiniOverlayMode.Details ? "收起详情 (Esc)" : "展开详情";
        AutomationProperties.SetName(ToggleChevronButton, mode == MiniOverlayMode.Details ? "收起详情" : "展开详情");
    }

    private void UpdateDetailTexts(MiniOverlayPresentation? next)
    {
        if (next == null) return;

        if (_visibility.DisconnectNotice)
        {
            RemoteToolBadge.Visibility = Visibility.Collapsed;
            RemoteOperatorText.Text = "远控已断开";
            RemoteOperatorText.ToolTip = null;
            RemoteDurationText.Visibility = Visibility.Collapsed;
            RemoteNoteText.Visibility = Visibility.Collapsed;
        }
        else if (next.IsRemote)
        {
            RemoteToolText.Text = next.RemoteTool;
            RemoteToolBadge.Visibility = next.RemoteTool.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            RemoteOperatorText.Text = next.RemoteOperator;
            RemoteOperatorText.ToolTip = next.RemoteOperator;
            RemoteDurationText.Text = next.RemotePreciseDuration;
            RemoteDurationText.Visibility = next.RemotePreciseDuration.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            RemoteNoteText.Text = next.RemoteDetailNote;
            RemoteNoteText.Visibility = next.RemoteDetailNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            RemoteToolBadge.Visibility = Visibility.Collapsed;
            RemoteOperatorText.Text = next.RemoteOperator;
            RemoteOperatorText.ToolTip = null;
            RemoteDurationText.Visibility = Visibility.Collapsed;
            RemoteNoteText.Text = next.RemoteDetailNote;
            RemoteNoteText.Visibility = next.RemoteDetailNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        ComputeSummaryText.Text = next.ComputeSummary;
        ComputeNoteText.Text = next.ComputeDetailNote;
        ComputeNoteText.Visibility = next.ComputeDetailNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        GuidanceStatusText.Text = next.GuidanceStatus;
        GuidanceStatusBadge.Visibility = next.GuidanceStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        GuidanceText.Text = next.Guidance;
        GuidanceRow.Visibility = next.Guidance.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        LinkText.Visibility = next.CoordinationUrl == null ? Visibility.Collapsed : Visibility.Visible;
        CoordinationLink.NavigateUri = next.CoordinationUrl is { } url ? new Uri(url) : null;
    }

    private static double MeasureTextWidth(TextBlock target, string text, DpiScale dpi)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var typeface = new Typeface(target.FontFamily, target.FontStyle, target.FontWeight, target.FontStretch);
        var formatted = new FormattedText(text, target.Language.GetEquivalentCulture(), FlowDirection.LeftToRight,
            typeface, target.FontSize, Brushes.Black, null, TextOptions.GetTextFormattingMode(target), dpi.PixelsPerDip);
        return Math.Ceiling(formatted.WidthIncludingTrailingWhitespace);
    }

    private static void ClearAnimation(DependencyObject target, DependencyProperty property, double value)
    {
        ((IAnimatable)target).BeginAnimation(property, null);
        target.SetValue(property, value);
    }

    private static void AnimateDouble(DependencyObject target, DependencyProperty property, double to,
        TimeSpan duration, IEasingFunction easing, Action? completed = null, double? fromOverride = null)
    {
        var from = fromOverride ?? (double)target.GetValue(property);
        target.SetValue(property, to);
        var animation = new DoubleAnimation(from, to, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        if (completed != null) animation.Completed += (_, _) => completed();
        ((IAnimatable)target).BeginAnimation(property, animation);
    }

    private static void AnimateKeyframedOpacity(UIElement target, double from, double to, int delayMs, int endMs)
    {
        target.Opacity = to;
        var anim = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        if (delayMs > 0)
            anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delayMs))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(endMs))));
        target.BeginAnimation(OpacityProperty, anim);
    }

    internal void ApplyTheme()
    {
        var dark = App.IsDarkTheme;
        Resources["CapsuleSurface"] = ColorBrush(dark ? "#F716171B" : "#F8F7F8FA");
        Resources["CapsuleEdge"] = ColorBrush(dark ? "#343741" : "#CBD1DC");
        Resources["CapsuleDivider"] = ColorBrush(dark ? "#282B34" : "#E2E6EE");
        Resources["CapsuleGroupFill"] = ColorBrush(dark ? "#1E2027" : "#EEF1F6");
        Resources["CapsuleTagFill"] = ColorBrush(dark ? "#2A2E38" : "#E1E6EF");
        Resources["CapsuleActionHover"] = ColorBrush(dark ? "#2A2E38" : "#E5E9F1");
        Resources["CapsuleFocusRing"] = ColorBrush(dark ? "#60A5FA" : "#2563EB");
        Resources["CapsuleText"] = ColorBrush(dark ? "#F4F5F7" : "#141519");
        Resources["CapsuleSecondary"] = ColorBrush(dark ? "#CFD4DF" : "#374151");
        Resources["CapsuleSecondaryText"] = ColorBrush(dark ? "#C8CDD8" : "#434B5C");
        Resources["CapsuleMuted"] = ColorBrush(dark ? "#959BA9" : "#555E6F");
        Resources["CapsuleAccent"] = ColorBrush(dark ? "#60A5FA" : "#1D4ED8");
        Resources["CapsuleDangerFill"] = ColorBrush(dark ? "#3B1D20" : "#FEE2E2");
        Resources["CapsuleDangerText"] = ColorBrush(dark ? "#FF8A85" : "#B42318");

        CapsuleShadow.Color = (Color)ColorConverter.ConvertFromString(dark ? "#000000" : "#0F172A");
        if (_presentation is { } status) ApplyStatusColors(status.PrimaryColor);
    }

    internal void SetEnabled(bool enabled)
    {
        _hiddenForFullscreen = false;
        if (!enabled)
        {
            _visibility.ResetRemote();
            Hide();
            _timer.Stop();
            return;
        }
        _hiddenForFullscreen = IsForegroundFullscreen();
        if (_hiddenForFullscreen)
        {
            if (IsVisible) Hide();
        }
        else if (!IsVisible)
        {
            Show();
            ApplyVisualState(forceLayout: true);
            SyncPointer();
        }
        _timer.Start();
        Refresh();
        UpdateFullscreenGuard();
    }

    public void Refresh()
    {
        if (IsVisible || _hiddenForFullscreen) RenderSnapshot(_status?.GetSummaryStatus());
    }

    private void RenderSnapshot(AppStatus? status)
    {
        long now = Environment.TickCount64;
        var remote = status?.RemoteControl;
        if (remote != null && !_visibility.ObserveRemote(remote.Status, remote.ActiveSessionId,
                remote.Conflict ? "控制冲突" : MiniOverlayPresentation.Identity(remote, " · "),
                remote.Conflict || MiniOverlayPresentation.HasDisplayIdentity(remote), now, remote.IdentityPending)) return;

        _lastStatus = status;
        _renderedIdentityPending = _visibility.IsIdentityPending;
        var next = MiniOverlayPresentation.From(status, _settings.PublicCoordinationUrl, _renderedIdentityPending);
        if (next.HasSample) _visibility.ObserveAlerts(next.Alerts, now);
        _visibility.Tick(now);

        // 若 Tick 刚刚结束身份等待，重新生成一致的展示模型
        if (_renderedIdentityPending != _visibility.IsIdentityPending)
        {
            _renderedIdentityPending = _visibility.IsIdentityPending;
            next = MiniOverlayPresentation.From(status, _settings.PublicCoordinationUrl, _renderedIdentityPending);
        }

        if (next == _presentation)
        {
            ApplyVisualState();
            return;
        }

        var previous = _presentation;
        _presentation = next;
        if (previous?.PrimaryColor != next.PrimaryColor) ApplyStatusColors(next.PrimaryColor);

        bool summaryChanged = previous == null
            || previous.SummaryPrimary != next.SummaryPrimary
            || previous.SummaryDuration != next.SummaryDuration
            || previous.SummarySecondary != next.SummarySecondary
            || previous.Alerts != next.Alerts;
        if (summaryChanged)
        {
            var summaryFull = next.SummaryDuration.Length > 0
                ? $"{next.SummaryPrimary} · {next.SummaryDuration}"
                : next.SummaryPrimary;
            var tooltip = next.SummarySecondary.Length > 0
                ? $"{summaryFull} · {next.SummarySecondary}"
                : summaryFull;
            DotChrome.ToolTip = HeaderHitArea.ToolTip = tooltip;
            AutomationProperties.SetName(DotChrome, "Sentinel 状态：" + tooltip);
            AutomationProperties.SetName(HeaderHitArea, "Sentinel 状态：" + tooltip);
        }
        bool detailChanged = previous == null
            || previous.RemoteTool != next.RemoteTool
            || previous.RemoteOperator != next.RemoteOperator
            || previous.RemoteDetailNote != next.RemoteDetailNote
            || previous.ComputeSummary != next.ComputeSummary
            || previous.ComputeDetailNote != next.ComputeDetailNote
            || previous.Guidance != next.Guidance
            || previous.GuidanceStatus != next.GuidanceStatus
            || previous.CoordinationUrl != next.CoordinationUrl;

        ApplyVisualState(forceLayout: (_visibility.Details && detailChanged) || (_visibility.Expanded && summaryChanged));
    }

    private void ApplyStatusColors(string primary)
    {
        var visiblePrimary = App.IsDarkTheme ? primary switch
        {
            MiniOverlayPresentation.IdleColor => "#32D74B",
            MiniOverlayPresentation.RemoteColor => "#FF5A52",
            MiniOverlayPresentation.ComputeColor => "#FBBF24",
            MiniOverlayPresentation.LocalColor => "#60A5FA",
            MiniOverlayPresentation.UnknownColor => "#9A9AA6",
            _ => "#60A5FA"
        } : primary;
        DotOnly.Fill = ColorBrush(visiblePrimary);
        ComputeDot.Fill = ColorBrush(App.IsDarkTheme ? "#FBBF24" : MiniOverlayPresentation.ComputeColor);
    }

    private void OnPointerDown(object sender, MouseButtonEventArgs e)
    {
        if (!GetCursorPos(out var pointer)) return;
        _pressAt = new ScreenPoint(pointer.X, pointer.Y);
        _anchorBeforeDrag = _anchor;
        _dragging = false;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnPointerMove(object sender, MouseEventArgs e)
    {
        if (_pressAt is not { } start || !GetCursorPos(out var pointer)) return;
        int dx = pointer.X - start.X, dy = pointer.Y - start.Y;
        var dpi = VisualTreeHelper.GetDpi(this);
        if (!_dragging)
        {
            if (Math.Abs(dx) < SystemParameters.MinimumHorizontalDragDistance * dpi.DpiScaleX
                && Math.Abs(dy) < SystemParameters.MinimumVerticalDragDistance * dpi.DpiScaleY) return;
            _dragging = true;
            _visibility.Hold(MiniOverlayHold.Drag, true, Environment.TickCount64);
            ApplyVisualState();
        }

        // 将锚点约束在当前屏工作区内，拖动接近右边缘时实时切换展开方向，防止收起后红点跳位
        var rawAnchor = new ScreenPoint(_anchorBeforeDrag.X + dx, _anchorBeforeDrag.Y + dy);
        var area = Screen.FromPoint(rawAnchor).WorkingArea;
        int halfCompactW = (int)Math.Ceiling((DotSlotSize + OuterLeft + OuterRight) * dpi.DpiScaleX / 2.0);
        int compactH = (int)Math.Ceiling((DotSlotSize + OuterTop + OuterBottom) * dpi.DpiScaleY);
        _anchor = new ScreenPoint(
            Math.Clamp(rawAnchor.X, area.Left + halfCompactW, Math.Max(area.Left + halfCompactW, area.Right - halfCompactW)),
            Math.Clamp(rawAnchor.Y, area.Top, Math.Max(area.Top, area.Bottom - compactH)));

        bool openLeft = ShouldOpenLeft(area, dpi.DpiScaleX);
        if (openLeft != _capsuleOpensLeft)
        {
            _capsuleOpensLeft = openLeft;
            CapsuleHost.FlowDirection = _capsuleOpensLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        }
        PlaceAtAnchor();
    }

    private void OnPointerUp(object sender, MouseButtonEventArgs e)
    {
        if (_pressAt == null) return;
        FinishPointer(allowClick: true);
        e.Handled = true;
    }

    private void FinishPointer(bool allowClick)
    {
        if (_pressAt == null) return;
        _pressAt = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        var now = Environment.TickCount64;
        bool activate = false;
        if (_dragging)
        {
            _dragging = false;
            _settings.MiniWindowAnchorX = _anchor.X;
            _settings.MiniWindowAnchorY = _anchor.Y;
            SaveOverlayPreferences();
            SyncPointer();
            _visibility.Hold(MiniOverlayHold.Drag, false, now);
        }
        else if (allowClick)
        {
            SyncPointer();
            bool opening = !_visibility.Details;
            _visibility.ToggleDetails(now);
            activate = opening && _visibility.Details;
        }
        ApplyVisualState(userActivated: activate);
    }

    private void OnToggleChevronClick(object sender, RoutedEventArgs e)
    {
        var now = Environment.TickCount64;
        bool opening = !_visibility.Details;
        _visibility.ToggleDetails(now);
        ApplyVisualState(userActivated: opening && _visibility.Details);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        var now = Environment.TickCount64;
        if (e.Key == Key.Escape)
        {
            if (_visibility.Details)
            {
                _visibility.CloseDetails(now);
                ApplyVisualState();
            }
            else if (_visibility.Mode is MiniOverlayMode.Summary or MiniOverlayMode.Notice)
            {
                CollapseNow();
            }
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Enter or Key.Space)
        {
            if (e.OriginalSource is Button or Hyperlink) return;
            bool opening = !_visibility.Details;
            _visibility.ToggleDetails(now);
            ApplyVisualState(userActivated: opening && _visibility.Details);
            e.Handled = true;
        }
    }

    private void OpenDetailsFromMenu()
    {
        var now = Environment.TickCount64;
        bool opening = !_visibility.Details;
        _visibility.ToggleDetails(now);
        ApplyVisualState(userActivated: opening && _visibility.Details);
    }

    private void CollapseNow()
    {
        SyncPointer();
        _visibility.CollapseNow();
        if (_settings.MiniWindowPinned)
        {
            _settings.MiniWindowPinned = false;
            SaveOverlayPreferences();
        }
        ApplyVisualState();
    }

    private void SetPinned(bool pinned)
    {
        SyncPointer();
        _visibility.SetPinned(pinned, Environment.TickCount64);
        _settings.MiniWindowPinned = pinned;
        SaveOverlayPreferences();
        ApplyVisualState();
    }

    private void SaveOverlayPreferences()
    {
        try { _settings.Save(); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(ex, "Could not save status overlay preferences");
        }
    }

    private void OpenCoordination(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not open the coordination link");
        }
    }

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _menu?.CloseMenu();
        _visibility.Hold(MiniOverlayHold.Menu, true, Environment.TickCount64);
        ApplyVisualState();

        var anchor = _anchor;
        if (_hwnd != IntPtr.Zero && GetWindowRect(_hwnd, out var rect))
            anchor = new ScreenPoint(rect.Right, rect.Bottom);

        var menu = new TrayMenuWindow();
        _menu = menu;
        menu.Closed += (_, _) =>
        {
            if (_menu != menu) return;
            _menu = null;
            SyncPointer();
            _visibility.Hold(MiniOverlayHold.Menu, false, Environment.TickCount64);
            ApplyVisualState();
        };
        menu.ShowItems(anchor, "Sentinel 状态条菜单", new[]
        {
            MenuItemSpec.Action(_visibility.Details ? "收起悬浮详情" : "展开悬浮详情", OpenDetailsFromMenu),
            MenuItemSpec.Action("打开控制台", () => ((App)Application.Current).ShowMainWindow()),
            MenuItemSpec.Toggle("保持常亮", _visibility.Pinned, () => SetPinned(!_visibility.Pinned)),
            MenuItemSpec.Action(_visibility.Pinned ? "取消常亮并收起" : "收起", CollapseNow),
            MenuItemSpec.Action("隐藏此悬浮窗", () => ((App)Application.Current).SetMiniWindowEnabled(false, persist: true)),
            MenuItemSpec.Divider(),
            MenuItemSpec.Action("退出 Sentinel", () => ((App)Application.Current).ExitApplication(), danger: true)
        });
    }

    private void UpdateFullscreenGuard() => ApplyFullscreenGuard(IsForegroundFullscreen());

    private void ApplyFullscreenGuard(bool fullscreen)
    {
        if (!IsVisible && !_hiddenForFullscreen) return;
        bool shouldHide = fullscreen && _visibility.Mode == MiniOverlayMode.Dot && !_surfaceOpen;
        if (shouldHide == _hiddenForFullscreen) return;
        _hiddenForFullscreen = shouldHide;
        if (shouldHide) Hide();
        else
        {
            Show();
            ApplyVisualState(forceLayout: true);
            SyncPointer();
        }
    }

    private static Brush ColorBrush(string hex) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

    private bool IsForegroundFullscreen()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        if (fg == _hwnd) return false;

        GetWindowThreadProcessId(fg, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;

        var cls = new System.Text.StringBuilder(256);
        GetClassName(fg, cls, cls.Capacity);
        var name = cls.ToString();
        if (name is "Shell_TrayWnd" or "Progman" or "WorkerW" or "Shell_SecondaryTrayWnd") return false;

        if (!GetWindowRect(fg, out var r)) return false;
        var screen = System.Windows.Forms.Screen.FromHandle(fg)?.Bounds ?? System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        var w = r.Right - r.Left;
        var h = r.Bottom - r.Top;
        return w >= screen.Width - 2 && h >= screen.Height - 2;
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
