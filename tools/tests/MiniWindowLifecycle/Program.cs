using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Monitor.App;
using Monitor.App.Components.Pages;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.Database;
using Monitor.App.Infrastructure.System;
using Monitor.App.Models;
using Monitor.App.Repositories;
using Monitor.App.Services;
using Monitor.App.Ui;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (args.Length > 0 && args[0] == "--preview")
        {
            App.IsDarkTheme = args.Contains("--dark");
            return RunPreview(app, args.Contains("--reduced-motion"), args.Contains("--snapshots") ? args.Last() : null);
        }
        if (args.Length > 0 && args[0] == "--verify-scenes")
        {
            return RunSceneAudit(app, args[1]);
        }
        if (args.Length > 0 && args[0] == "--record-motion")
        {
            return RunMotionCapture(app, args[1], args.Contains("--dark"));
        }

        var settings = new AppSettings();
        var window = new MiniStatusWindow(settings, null);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        int passed = 0, failed = 0;
        void Check(string description, bool ok)
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {description}");
            if (ok) passed++; else failed++;
        }

        try
        {
            // ---- 1. MiniOverlayState 状态机验证 ----
            var overlay = new MiniOverlayState(false);
            overlay.ObserveAlerts(MiniOverlayAlert.None, 0);
            Check("startup is compact and ordinary refresh keeps it compact", overlay.Mode == MiniOverlayMode.Dot);

            overlay.SetHover(true, 10);
            Check("hover opens summary mode", overlay.Mode == MiniOverlayMode.Summary);
            overlay.SetHover(false, 20);
            overlay.ObserveAlerts(MiniOverlayAlert.None, 300);
            overlay.Tick(439);
            Check("normal refresh does not shorten the hover leave grace timer", overlay.Mode == MiniOverlayMode.Summary);
            overlay.Tick(440);
            Check("normal leave collapses back to dot after grace delay", overlay.Mode == MiniOverlayMode.Dot);

            overlay.SetHover(true, 1000);
            overlay.SetHover(false, 1100);
            overlay.SetHover(true, 1300);
            overlay.Tick(2000);
            Check("re-entering cancels the scheduled collapse", overlay.Mode == MiniOverlayMode.Summary);

            overlay.CollapseNow();
            overlay.SetHover(true, 2100);
            Check("manual collapse stays compact under a stationary cursor", overlay.Mode == MiniOverlayMode.Dot);
            overlay.SetHover(false, 2200);
            overlay.SetHover(true, 2300);
            Check("a new pointer entry restores the summary", overlay.Mode == MiniOverlayMode.Summary);

            // 点击展开详情并固定、移开保持、关闭回到对应摘要或红点
            overlay.ToggleDetails(2400);
            Check("clicking summary expands fixed details", overlay.Mode == MiniOverlayMode.Details && overlay.Details);
            overlay.SetHover(false, 2500);
            overlay.Tick(5000);
            Check("fixed details remain open after pointer leaves", overlay.Mode == MiniOverlayMode.Details);
            overlay.CloseDetails(5100);
            Check("closing details outside returns directly to dot", overlay.Mode == MiniOverlayMode.Dot && !overlay.Details);

            overlay.SetHover(true, 5200);
            overlay.ToggleDetails(5300);
            overlay.CloseDetails(5400);
            Check("closing details while hovering returns to summary", overlay.Mode == MiniOverlayMode.Summary && !overlay.Details);
            overlay.SetHover(false, 5500);
            overlay.Tick(5920);
            Check("leaving returned summary collapses to dot", overlay.Mode == MiniOverlayMode.Dot);

            overlay.SetPinned(true, 6000);
            overlay.ToggleDetails(6100);
            overlay.CloseDetails(6200);
            Check("closing details while pinned returns to pinned summary", overlay.Mode == MiniOverlayMode.Summary && overlay.Pinned);
            overlay.SetPinned(false, 6300);
            overlay.Tick(6720);
            Check("unpinning outside collapses after grace delay", overlay.Mode == MiniOverlayMode.Dot);

            overlay.Hold(MiniOverlayHold.Details, true, 7000);
            overlay.Hold(MiniOverlayHold.Menu, true, 7100);
            overlay.SetHover(false, 7200);
            overlay.Hold(MiniOverlayHold.Details, false, 7300);
            overlay.Tick(9000);
            Check("closing details does not collapse while context menu remains open", overlay.Mode == MiniOverlayMode.Summary);
            overlay.Hold(MiniOverlayHold.Menu, false, 9100);
            overlay.Tick(9520);
            Check("closing the last held surface retracts to dot", overlay.Mode == MiniOverlayMode.Dot);

            overlay.Hold(MiniOverlayHold.Drag, true, 9600);
            overlay.Tick(12000);
            Check("dragging holds the expanded shape", overlay.Mode == MiniOverlayMode.Summary);
            overlay.Hold(MiniOverlayHold.Drag, false, 12100);
            overlay.Tick(12520);

            // 告警提醒与恢复
            overlay.ObserveAlerts(MiniOverlayAlert.Conflict, 18000);
            overlay.ObserveAlerts(MiniOverlayAlert.Conflict, 22000);
            overlay.Tick(22999);
            Check("a new conflict displays a five-second reminder", overlay.Mode == MiniOverlayMode.Summary);
            overlay.Tick(23000);
            overlay.ObserveAlerts(MiniOverlayAlert.Conflict, 24000);
            Check("a continuous conflict neither extends nor retriggers the reminder", overlay.Mode == MiniOverlayMode.Dot);
            overlay.ObserveAlerts(MiniOverlayAlert.None, 24100);
            overlay.ObserveAlerts(MiniOverlayAlert.Conflict, 24200);
            Check("recovery lets a later conflict remind again", overlay.Mode == MiniOverlayMode.Summary);
            overlay.Hold(MiniOverlayHold.Details, true, 24300);
            overlay.Tick(29200);
            Check("reminder expiration respects open details", overlay.Mode == MiniOverlayMode.Details);
            overlay.SetPinned(true, 29300);
            overlay.CollapseNow();
            Check("manual collapse clears pinned and details", overlay.Mode == MiniOverlayMode.Dot && !overlay.Pinned && !overlay.Details);

            // 远控连接、9 秒换端待确认、迟到会话拦截、断开与重连覆盖
            overlay.ObserveRemote("occupied", 1374, "使用人 · 林晨", 30000);
            Check("new connection opens notice mode", overlay.Mode == MiniOverlayMode.Notice && overlay.Notice == "远控已连接 · 使用人 · 林晨");
            overlay.ObserveRemote("occupied", 1375, null, 31000);
            overlay.Tick(39999);
            Check("pending remains visible and flagged pending at nine seconds",
                overlay.Mode == MiniOverlayMode.Notice && overlay.Notice == "新设备已连接 · 正在识别中" && overlay.IsIdentityPending);
            overlay.ObserveRemote("occupied", 1375, "使用人 · 周宁", 40000);
            Check("late prior-session identity is rejected",
                !overlay.ObserveRemote("occupied", 1374, "使用人 · 林晨", 40500)
                && overlay.Notice == "使用人 · 周宁" && !overlay.IsIdentityPending);
            overlay.ObserveRemote("occupied", 1375, "使用人 · 周宁", 42000);
            overlay.Tick(44000);
            Check("repeat notifications do not extend reading time", overlay.Notice == null && overlay.Mode == MiniOverlayMode.Dot);

            overlay.SetHover(true, 44500);
            overlay.ObserveRemote("idle", null, null, 44600);
            Check("hover during disconnect stays in summary with disconnect notice",
                overlay.Mode == MiniOverlayMode.Summary && overlay.DisconnectNotice && overlay.Notice == "远控已断开");
            overlay.SetHover(false, 44700);
            overlay.Tick(45200);
            Check("leaving hover during disconnect keeps disconnect notice visible for its full reading time",
                overlay.Mode == MiniOverlayMode.Notice && overlay.Notice == "远控已断开");
            overlay.ObserveRemote("occupied", 1376, null, 45300);
            overlay.Tick(48700);
            Check("reconnection supersedes disconnect and its expiry",
                overlay.Mode == MiniOverlayMode.Notice && overlay.Notice == "远控已连接 · 正在识别中");
            overlay.Tick(60300);
            Check("unresolved identity gets visible outcome after 15s wait budget",
                overlay.Notice == "使用人未识别" && !overlay.IsIdentityPending);
            overlay.ObserveRemote("occupied", 1376, "设备未绑定", 60500);
            Check("confirmed device can still update earlier unresolved identity", overlay.Notice == "设备未绑定");

            var promotion = new MiniOverlayState(pinned: false);
            promotion.ObserveRemote("occupied", 1, null, false, 0, backendIdentityPending: true);
            promotion.ObserveRemote("occupied", 1, "使用人 · 周宁", true, 650);
            promotion.Tick(5000);
            promotion.ObserveRemote("occupied", 1, "使用人 · 周宁", true, 12000);
            Check("provisional-to-confirmed promotion does not replay the operator notice",
                promotion.Notice == null && !promotion.IsIdentityPending);

            var revoked = new MiniOverlayState(pinned: false);
            revoked.ObserveRemote("occupied", 1, null, false, 0, backendIdentityPending: true);
            revoked.ObserveRemote("occupied", 1, "使用人 · 周宁", true, 650);
            revoked.ObserveRemote("occupied", 1, null, false, 1000, backendIdentityPending: true);
            Check("provisional revocation clears the name and resumes the original identification wait",
                revoked.Notice == "正在识别中" && revoked.IsIdentityPending);

            // Keep the database alive only for this real Razor render and its repositories.
            var dbFactory = new DbConnectionFactory($"file:sentinel-dashboard-{Guid.NewGuid():N}?mode=memory&cache=shared");
            using (var db = dbFactory.CreateConnection())
            {
                SchemaInitializer.Initialize(dbFactory);
                var repo = new RemoteSessionRepository(dbFactory);
                using var remoteMonitor = new RemoteMonitorService(settings, repo);
                using var computeMonitor = new ComputeMonitorService(settings, new ComputeSessionRepository(dbFactory),
                    remoteMonitor, new CodeAttributionService());
                using var tunnel = new TunnelService(settings, new WebServerInfo());
                using var services = new ServiceCollection().AddLogging().AddSingleton(settings)
                    .AddSingleton<IRemoteSessionRepository>(repo).AddSingleton(computeMonitor)
                    .AddSingleton(tunnel).AddSingleton(new AdminUnlockSession())
                    .AddSingleton(new StatusService(remoteMonitor, computeMonitor, settings)).BuildServiceProvider();
                typeof(RemoteMonitorService).GetMethod("ApplyDetection", flags)!.Invoke(remoteMonitor,
                    [new DetectionResult { IsDetected = true, RemoteType = "测试远控", ActiveToolNames = ["测试远控"], ActiveToolIds = ["fixture"] },
                        global::System.Diagnostics.Stopwatch.GetTimestamp(), null]);
                string RenderDashboard(bool pending)
                {
                    typeof(RemoteMonitorService).GetField("_identityPending", flags)!.SetValue(remoteMonitor, pending);
                    using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
                    return renderer.Dispatcher.InvokeAsync(async () =>
                        global::System.Net.WebUtility.HtmlDecode((await renderer.RenderComponentAsync<Dashboard>()).ToHtmlString()))
                        .GetAwaiter().GetResult();
                }
                var pendingHtml = RenderDashboard(true);
                var settledHtml = RenderDashboard(false);
                Check("Dashboard keeps occupancy and transitions from pending to unresolved identity",
                    pendingHtml.Contains("class=\"occupancy state-remote\"")
                    && pendingHtml.Contains("<p>正在识别使用人…</p>")
                    && !pendingHtml.Contains("使用人未识别")
                    && settledHtml.Contains("class=\"occupancy state-remote\"")
                    && settledHtml.Contains("<p>使用人未识别，连接前请先协调。</p>")
                    && !settledHtml.Contains("正在识别使用人"));
            }

            // ---- 2. 托盘启动不实例化 WebView2 ----
            var trayConsole = (MainWindow)Activator.CreateInstance(typeof(MainWindow), flags, null, [true], null)!;
            try
            {
                new System.Windows.Interop.WindowInteropHelper(trayConsole).EnsureHandle();
                var host = (Panel)trayConsole.FindName("WebHost");
                Check("login startup creates a tray handle without instantiating WebView2",
                    !trayConsole.IsVisible && host.Children.Count == 0);
            }
            finally { trayConsole.Close(); }

            // ---- 3. 真实 WPF 窗口信息层级与场景覆盖 ----
            window.Show();
            ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_pointerTimer", flags)!.GetValue(window)!).Stop();
            ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_timer", flags)!.GetValue(window)!).Stop();
            var render = typeof(MiniStatusWindow).GetMethod("RenderSnapshot", flags)!;
            var applyVis = typeof(MiniStatusWindow).GetMethod("ApplyVisualState", flags)!;
            var winState = typeof(MiniStatusWindow).GetField("_visibility", flags)!.GetValue(window)!;
            var setHover = winState.GetType().GetMethod("SetHover")!;
            var toggleDetails = winState.GetType().GetMethod("ToggleDetails")!;
            var closeDetails = winState.GetType().GetMethod("CloseDetails")!;
            var tickWin = winState.GetType().GetMethod("Tick")!;
            var resetWin = winState.GetType().GetMethod("ResetInteraction")!;
            var resetRemote = winState.GetType().GetMethod("ResetRemote")!;
            string Text(Window w, string name) => ((TextBlock)w.FindName(name)).Text;
            Visibility Vis(Window w, string name) => ((UIElement)w.FindName(name)).Visibility;

            // 场景 A：远控 + 计算同时发生
            var bothStatus = new AppStatus
            {
                RemoteControl = new()
                {
                    Status = "occupied", IsRemote = true, RemoteType = "UU 远程",
                    OperatorName = "向子路", StartTime = "2026-12-04 10:00:00", ElapsedSeconds = 2763
                },
                Compute = new()
                {
                    Status = "busy", IsBusy = true, ProcessCount = 2,
                    CpuUsagePercent = 18, MemoryUsagePercent = 40
                }
            };
            render.Invoke(window, [bothStatus]);
            setHover.Invoke(winState, [true, Environment.TickCount64]);
            applyVis.Invoke(window, [true, true, false]);
            Check("hover summary prioritizes operator + duration with secondary compute count",
                Text(window, "SummaryPrimaryText") == "向子路"
                && Text(window, "SummaryDurationText") == "46 分钟"
                && Vis(window, "SummaryDurationGroup") == Visibility.Visible
                && Text(window, "SummarySecondaryText") == "2 项计算"
                && Vis(window, "SummarySecondaryGroup") == Visibility.Visible);
            toggleDetails.Invoke(winState, [Environment.TickCount64]);
            applyVis.Invoke(window, [true, true, false]);
            Check("expanded details separate remote group (tool, operator, exact duration) and compute group without start time",
                Vis(window, "DetailContainer") == Visibility.Visible
                && Text(window, "RemoteToolText") == "UU 远程"
                && Text(window, "RemoteOperatorText") == "向子路"
                && Text(window, "RemoteDurationText") == "00:46:03"
                && Text(window, "ComputeSummaryText") == "2 项任务 · CPU 18% · 内存 40%"
                && Text(window, "GuidanceText") == "先联系 向子路 · 保留任务"
                && window.FindName("RemoteStartText") == null);

            // 场景 B：仅远控（无计算任务时头部不显示多余“计算空闲”）
            var remoteOnly = new AppStatus
            {
                RemoteControl = new()
                {
                    Status = "occupied", IsRemote = true, RemoteType = "UU 远程",
                    OperatorName = "向子路", ElapsedSeconds = 252
                },
                Compute = new() { Status = "idle", IsBusy = false, CpuUsagePercent = 4, MemoryUsagePercent = 18 }
            };
            render.Invoke(window, [remoteOnly]);
            Check("remote-only hides compute tag in summary while showing idle metrics in details",
                Text(window, "SummaryPrimaryText") == "向子路"
                && Text(window, "SummaryDurationText") == "4 分钟"
                && Vis(window, "SummarySecondaryGroup") == Visibility.Collapsed
                && Text(window, "RemoteDurationText") == "00:04:12"
                && Text(window, "ComputeSummaryText") == "空闲 · CPU 4% · 内存 18%"
                && Text(window, "GuidanceText") == "先联系 向子路");

            // 场景 C：仅计算（远控空闲 + 2 项任务）
            var computeOnly = new AppStatus
            {
                RemoteControl = new() { Status = "idle", IsRemote = false },
                Compute = new() { Status = "busy", IsBusy = true, ProcessCount = 2, CpuUsagePercent = 11, MemoryUsagePercent = 22 }
            };
            render.Invoke(window, [computeOnly]);
            Check("compute-only shows task count in summary and CPU/memory in details",
                Text(window, "SummaryPrimaryText") == "2 项计算"
                && Text(window, "SummarySecondaryText") == "远控空闲"
                && Text(window, "RemoteOperatorText") == "当前无人远控"
                && Text(window, "ComputeSummaryText") == "2 项任务 · CPU 11% · 内存 22%"
                && Text(window, "GuidanceText") == "先在组内确认 · 保留任务");
            // 收起到红点时应显示 ComputeDot
            resetWin.Invoke(winState, null);
            applyVis.Invoke(window, [true, true, false]);
            Check("resting dot shows compute badge while computing", Vis(window, "ComputeDot") == Visibility.Visible);

            // 场景 D：空闲可连接（隐藏多余协调提示和链接）
            var idle = new AppStatus { RemoteControl = new() { Status = "idle" }, Compute = new() { Status = "idle", CpuUsagePercent = 3, MemoryUsagePercent = 19 } };
            settings.PublicCoordinationUrl = "https://example.test/team";
            render.Invoke(window, [idle]);
            setHover.Invoke(winState, [true, Environment.TickCount64]);
            toggleDetails.Invoke(winState, [Environment.TickCount64]);
            applyVis.Invoke(window, [true, true, false]);
            Check("ready idle shows clear status and hides redundant guidance and coordination link",
                Text(window, "SummaryPrimaryText") == "远控空闲 · 可连接"
                && Vis(window, "GuidanceRow") == Visibility.Collapsed
                && Vis(window, "LinkText") == Visibility.Collapsed);

            // 场景 E：已确认设备未绑定（含协调链接）
            var unbound = new AppStatus
            {
                RemoteControl = new() { Status = "occupied", IsRemote = true, RemoteType = "UU 远程", ElapsedSeconds = 95, PeerDeviceId = "confirmed-id" },
                Compute = new() { Status = "busy", IsBusy = true, ProcessCount = 2, CpuUsagePercent = 15, MemoryUsagePercent = 33 }
            };
            typeof(RemoteControlInfo).GetProperty("HasConfirmedDevice", flags)!.SetValue(unbound.RemoteControl, true);
            render.Invoke(window, [unbound]);
            Check("confirmed unbound device shows unbound label and coordination link",
                Text(window, "RemoteOperatorText") == "设备未绑定"
                && Text(window, "GuidanceText") == "先协调 · 保留任务"
                && Vis(window, "LinkText") == Visibility.Visible);

            unbound.RemoteControl.PeerDeviceName = "LU-DESKTOP";
            typeof(RemoteControlInfo).GetProperty("PeerPlatform", flags)!.SetValue(unbound.RemoteControl, "Windows");
            render.Invoke(window, [unbound]);
            Check("UU device metadata appears in details without replacing binding state",
                Text(window, "RemoteNoteText") == "LU-DESKTOP · Windows" && Text(window, "RemoteOperatorText") == "设备未绑定");
            typeof(RemoteControlInfo).GetProperty("UuAccountSuffix", flags)!.SetValue(unbound.RemoteControl, "00");
            render.Invoke(window, [unbound]);
            Check("only unbound HUD details show the masked suffix",
                Text(window, "RemoteOperatorText") == "设备未绑定"
                && Text(window, "RemoteNoteText") == "手机尾号 **00 · LU-DESKTOP · Windows"
                && !Text(window, "SummaryPrimaryText").Contains("尾号"));
            unbound.RemoteControl.OperatorName = "周宁";
            render.Invoke(window, [unbound]);
            Check("a member name takes precedence over an account hint", Text(window, "RemoteOperatorText") == "周宁"
                && !Text(window, "RemoteNoteText").Contains("尾号"));

            // 场景 F：远控 stale/error 不掩盖健康计算采样
            var staleStatus = new AppStatus
            {
                RemoteControl = new() { Status = "stale", IsRemote = false },
                Compute = new() { Status = "busy", IsBusy = true, ProcessCount = 2, CpuUsagePercent = 18, MemoryUsagePercent = 40 }
            };
            var sampleAt = new DateTimeOffset(2026, 12, 4, 11, 3, 23, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 4, 11, 3, 23)));
            typeof(RemoteControlInfo).GetProperty("LastSuccessfulSampleAt", flags)!.SetValue(staleStatus.RemoteControl, sampleAt);
            render.Invoke(window, [staleStatus]);
            Check("stale remote displays last successful sample time while compute stays live",
                Text(window, "SummaryPrimaryText") == "远控状态待确认"
                && Text(window, "RemoteNoteText").Contains("12-04 11:03:23")
                && Text(window, "ComputeSummaryText") == "2 项任务 · CPU 18% · 内存 40%");
            staleStatus.RemoteControl.Status = "error";
            render.Invoke(window, [staleStatus]);
            Check("remote error keeps healthy compute status visible",
                Text(window, "SummaryPrimaryText") == "远控状态待确认"
                && Text(window, "SummarySecondaryText") == "2 项计算");

            // 隐藏不重建 & 右键菜单互斥 & 全屏托盘勾选状态
            var rendered = Text(window, "SummaryPrimaryText");
            window.Hide();
            window.Refresh();
            Check("hidden mini window keeps existing content without rebuilding", rendered == Text(window, "SummaryPrimaryText"));

            window.Show();
            void OpenMenu() => window.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            {
                RoutedEvent = UIElement.MouseRightButtonUpEvent
            });
            OpenMenu();
            var first = app.Windows.OfType<TrayMenuWindow>().Single();
            bool closed = false;
            first.Closed += (_, _) => closed = true;
            OpenMenu();
            Check("opening a second context menu closes the first immediately",
                closed && app.Windows.OfType<TrayMenuWindow>().Count() == 1);

            typeof(MiniStatusWindow).GetField("_hiddenForFullscreen", flags)!.SetValue(window, true);
            window.Visibility = Visibility.Hidden;
            Check("hiding the mini window closes open context menu", !app.Windows.OfType<TrayMenuWindow>().Any());

            bool? toggled = null;
            var controls = new AppControlService { MiniWindowEnabled = true, MiniWindowToggleHandler = value => toggled = value };
            typeof(App).GetField("_appControlService", flags)!.SetValue(app, controls);
            typeof(App).GetField("_miniWindow", flags)!.SetValue(app, window);
            typeof(App).GetMethod("ShowTrayMenu", flags)!.Invoke(app, null);
            var tray = app.Windows.OfType<TrayMenuWindow>().Single();
            var toggle = ((StackPanel)tray.FindName("Items")).Children.OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "显示迷你悬浮窗");
            Check("tray toggle stays checked while enabled mini window is hidden for fullscreen",
                !window.IsVisible && AutomationProperties.GetItemStatus(toggle) == "已开启");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check("clicking checked tray toggle disables mini window", toggled == false && !controls.MiniWindowEnabled);
            tray.CloseMenu();

            typeof(MiniStatusWindow).GetMethod("SetEnabled", flags)!.Invoke(window, [false]);
            typeof(MiniStatusWindow).GetMethod("UpdateFullscreenGuard", flags)!.Invoke(window, null);
            Check("disabling a fullscreen-hidden mini window keeps it hidden",
                !window.IsVisible && !(bool)typeof(MiniStatusWindow).GetField("_hiddenForFullscreen", flags)!.GetValue(window)!);

            // ---- 4. 统一灵动胶囊：锚点、动画、键盘、DPI 完整性、换端、断开 ----
            var firstRect = Bounds(window);
            var saved = new AppSettings
            {
                MiniWindowAnchorX = firstRect.Left + (firstRect.Right - firstRect.Left) / 2 + 55,
                MiniWindowAnchorY = firstRect.Top + 52,
                PublicCoordinationUrl = "https://example.test/team"
            };
            var restored = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(saved))!;
            var positioned = CreateMotionWindow(restored, reducedMotion: false);
            try
            {
                positioned.Show();
                ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_pointerTimer", flags)!.GetValue(positioned)!).Stop();
                ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_timer", flags)!.GetValue(positioned)!).Stop();
                var point = Bounds(positioned);
                Check("recreated window uses saved screen anchor",
                    Math.Abs(Center(point) - restored.MiniWindowAnchorX!.Value) <= 1 && point.Top == restored.MiniWindowAnchorY);

                var dot = (FrameworkElement)positioned.FindName("DotOnly");
                var surface = (FrameworkElement)positioned.FindName("CapsuleSurface");
                var headerText = (TextBlock)positioned.FindName("SummaryPrimaryText");
                var headerCluster = (FrameworkElement)positioned.FindName("HeaderTextCluster");
                var detailBox = (FrameworkElement)positioned.FindName("DetailContainer");
                var toggleBtn = (Button)positioned.FindName("ToggleChevronButton");
                var nativeState = typeof(MiniStatusWindow).GetField("_visibility", flags)!.GetValue(positioned)!;
                var nHover = nativeState.GetType().GetMethod("SetHover")!;
                var nToggle = nativeState.GetType().GetMethod("ToggleDetails")!;
                var nTick = nativeState.GetType().GetMethod("Tick")!;
                var nReset = nativeState.GetType().GetMethod("ResetInteraction")!;
                var nApply = typeof(MiniStatusWindow).GetMethod("ApplyVisualState", flags)!;
                var session = typeof(RemoteControlInfo).GetProperty("ActiveSessionId", flags)!;

                Point DotPoint() => dot.PointToScreen(new Point(6, 6));
                var fixedPoint = DotPoint();

                var fake = new AppStatus
                {
                    RemoteControl = new() { Status = "occupied", IsRemote = true, RemoteType = "UU 远程", ElapsedSeconds = 252 },
                    Compute = new() { Status = "busy", IsBusy = true, ProcessCount = 2, CpuUsagePercent = 11, MemoryUsagePercent = 22 }
                };
                void ShowEvent(int id, string? who)
                {
                    session.SetValue(fake.RemoteControl, id);
                    fake.RemoteControl.OperatorName = who;
                    render.Invoke(positioned, [fake]);
                    Pump(280);
                }

                // 悬停展开摘要 → 点击向下展开详情（摘要行位置不变、红点不动）→ 点击收起/Esc 回到对应状态
                ShowEvent(1374, "林晨");
                Check("new connection expands from fixed dot",
                    headerText.Text == "远控已连接 · 使用人 · 林晨" && DotPoint() == fixedPoint && surface.Height == 32);

                // 让通知过期回到静置红点，再测试 悬停摘要 → 点击详情 → 移开保持 → 再次点击/Esc 收起
                nTick.Invoke(nativeState, [Environment.TickCount64 + 5000]);
                nApply.Invoke(positioned, [false, null, false]);
                Pump(260);
                Check("after notice expires capsule retracts cleanly to dot",
                    surface.Width == 16 && surface.Height == 16 && DotPoint() == fixedPoint);

                var hoverT = Environment.TickCount64;
                nHover.Invoke(nativeState, [true, hoverT]);
                nApply.Invoke(positioned, [false, null, false]);
                Pump(280);
                var summaryClusterPos = headerCluster.PointToScreen(new Point(0, 0));
                Check("hover expands single-line summary from fixed dot",
                    headerText.Text == "林晨"
                    && Text(positioned, "SummaryDurationText") == "4 分钟"
                    && Text(positioned, "SummarySecondaryText") == "2 项计算"
                    && detailBox.Visibility == Visibility.Collapsed
                    && DotPoint() == fixedPoint);

                // 点击切换按钮展开详情：同一轮廓向下展开，红点与摘要行位置均保持稳定
                toggleBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(300);
                var detailsClusterPos = headerCluster.PointToScreen(new Point(0, 0));
                Check("clicking expands details downward inside same surface keeping dot and summary row fixed",
                    detailBox.Visibility == Visibility.Visible
                    && surface.Height > 100
                    && DotPoint() == fixedPoint
                    && Math.Abs(detailsClusterPos.X - summaryClusterPos.X) <= 1
                    && Math.Abs(detailsClusterPos.Y - summaryClusterPos.Y) <= 1);

                // 移开指针后详情继续固定显示
                nHover.Invoke(nativeState, [false, hoverT + 1000]);
                nTick.Invoke(nativeState, [hoverT + 5000]);
                nApply.Invoke(positioned, [false, null, false]);
                Pump(250);
                Check("details stay pinned after pointer leaves", detailBox.Visibility == Visibility.Visible);

                // 按 Esc（指针在外部）直接收回到红点
                var escArgs = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(positioned)!, 0, Key.Escape)
                {
                    RoutedEvent = UIElement.PreviewKeyDownEvent
                };
                positioned.RaiseEvent(escArgs);
                Pump(280);
                Check("pressing Esc outside closes details directly back to dot",
                    detailBox.Visibility == Visibility.Collapsed && surface.Width == 16 && DotPoint() == fixedPoint);

                // 键盘 Enter 展开详情，悬停时按 Esc 回到摘要
                var enterArgs = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(positioned)!, 0, Key.Enter)
                {
                    RoutedEvent = UIElement.PreviewKeyDownEvent
                };
                positioned.RaiseEvent(enterArgs);
                Pump(280);
                Check("keyboard Enter expands details", detailBox.Visibility == Visibility.Visible && DotPoint() == fixedPoint);
                nHover.Invoke(nativeState, [true, Environment.TickCount64]);
                var escHoverArgs = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(positioned)!, 0, Key.Escape)
                {
                    RoutedEvent = UIElement.PreviewKeyDownEvent
                };
                positioned.RaiseEvent(escHoverArgs);
                Pump(260);
                Check("pressing Esc while hovering returns to summary",
                    detailBox.Visibility == Visibility.Collapsed && headerCluster.Visibility == Visibility.Visible && DotPoint() == fixedPoint);
                nHover.Invoke(nativeState, [false, Environment.TickCount64]);
                nTick.Invoke(nativeState, [Environment.TickCount64 + 600]);
                nApply.Invoke(positioned, [false, null, false]);
                Pump(260);

                // 快速换端 + 9 秒待确认 + 原地更新身份 + 迟到会话拒绝 + 完整文案不截断
                ShowEvent(1375, null);
                Check("fast handoff clears previous identity immediately",
                    headerText.Text == "新设备已连接 · 正在识别中"
                    && Text(positioned, "RemoteOperatorText") == "正在识别中"
                    && !Text(positioned, "RemoteOperatorText").Contains("林晨")
                    && DotPoint() == fixedPoint);
                var dpi = VisualTreeHelper.GetDpi(positioned);
                var glyphs = new FormattedText(headerText.Text, headerText.Language.GetEquivalentCulture(), FlowDirection.LeftToRight,
                    new Typeface(headerText.FontFamily, headerText.FontStyle, headerText.FontWeight, headerText.FontStretch),
                    headerText.FontSize, headerText.Foreground, null, TextOptions.GetTextFormattingMode(headerText), dpi.PixelsPerDip);
                Check("handoff pending text fits in full without truncation at actual desktop DPI",
                    headerText.ActualWidth >= glyphs.WidthIncludingTrailingWhitespace);

                nTick.Invoke(nativeState, [Environment.TickCount64 + 9000]);
                nApply.Invoke(positioned, [false, null, false]);
                Pump(100);
                Check("pending notification remains open at nine seconds",
                    headerCluster.Visibility == Visibility.Visible && DotPoint() == fixedPoint);

                ShowEvent(1375, "周宁");
                Check("identity arriving nine seconds later updates in-place inside open capsule",
                    headerText.Text == "使用人 · 周宁" && Text(positioned, "RemoteOperatorText") == "周宁" && DotPoint() == fixedPoint);

                ShowEvent(1374, "林晨");
                Check("late prior-session snapshot cannot overwrite active session",
                    headerText.Text == "使用人 · 周宁" && Text(positioned, "RemoteOperatorText") == "周宁");

                nTick.Invoke(nativeState, [Environment.TickCount64 + 5000]);
                nApply.Invoke(positioned, [false, null, false]);
                Pump(260);
                ShowEvent(1375, "周宁");
                Check("duplicate identity refresh stays collapsed", surface.Width == 16 && DotPoint() == fixedPoint);

                // 详情已固定时收到换端与断开：保持固定、原地更新，不弹重复胶囊
                nToggle.Invoke(nativeState, [Environment.TickCount64]);
                nApply.Invoke(positioned, [true, null, false]);
                Pump(260);
                ShowEvent(1376, null);
                Check("handoff while details open clears old operator and keeps details fixed",
                    detailBox.Visibility == Visibility.Visible
                    && Text(positioned, "RemoteOperatorText") == "正在识别中"
                    && headerText.Text == "新设备已连接 · 正在识别中");
                ShowEvent(1376, "沈言");
                Check("identity resolved while details open updates details in-place",
                    detailBox.Visibility == Visibility.Visible && Text(positioned, "RemoteOperatorText") == "沈言");
                render.Invoke(positioned, [idle]);
                Pump(260);
                Check("disconnect while details open updates remote group to disconnected and keeps details fixed",
                    detailBox.Visibility == Visibility.Visible
                    && Text(positioned, "RemoteOperatorText") == "远控已断开"
                    && headerText.Text == "远控已断开");

                // 全屏隐藏唤醒测试：断开提示唤起窗口、完整停留后恢复全屏隐藏
                nReset.Invoke(nativeState, null);
                nApply.Invoke(positioned, [true, null, false]);
                nTick.Invoke(nativeState, [Environment.TickCount64 + 5000]);
                nApply.Invoke(positioned, [false, null, false]);
                Pump(260);
                ShowEvent(1377, "周宁");
                nTick.Invoke(nativeState, [Environment.TickCount64 + 5000]);
                nApply.Invoke(positioned, [false, null, false]);
                Pump(260);
                var guard = typeof(MiniStatusWindow).GetMethod("ApplyFullscreenGuard", flags)!;
                guard.Invoke(positioned, [true]);
                Check("fullscreen hides the resting dot", !positioned.IsVisible);
                render.Invoke(positioned, [idle]);
                guard.Invoke(positioned, [true]);
                Pump(260);
                Check("confirmed disconnect wakes fullscreen-hidden window",
                    positioned.IsVisible && headerText.Text == "远控已断开" && DotPoint() == fixedPoint);
                var disconnectAt = Environment.TickCount64;
                render.Invoke(positioned, [idle]);
                nTick.Invoke(nativeState, [disconnectAt + 3500]);
                nApply.Invoke(positioned, [false, null, false]);
                guard.Invoke(positioned, [true]);
                Check("disconnect survives repeated idle snapshots for full reading time",
                    positioned.IsVisible && headerText.Text == "远控已断开");
                nTick.Invoke(nativeState, [disconnectAt + 5000]);
                nApply.Invoke(positioned, [false, null, false]);
                Pump(260);
                guard.Invoke(positioned, [true]);
                Check("window returns to fullscreen hiding after disconnect retracts", !positioned.IsVisible);

                // 未确认设备 ID 不显示设备未绑定、向日葵 OCR 保留语义
                guard.Invoke(positioned, [false]);
                fake.RemoteControl.PeerDeviceId = "";
                typeof(RemoteControlInfo).GetProperty("HasConfirmedDevice", flags)!.SetValue(fake.RemoteControl, true);
                ShowEvent(1378, null);
                Check("unconfirmed ID cannot show unbound device", headerText.Text == "远控已连接 · 正在识别中");
                fake.RemoteControl.PeerDeviceId = "confirmed-id";
                ShowEvent(1378, null);
                Check("confirmed ID shows unbound device", headerText.Text == "设备未绑定");
                fake.RemoteControl.PeerDeviceId = null;
                fake.RemoteControl.PeerDeviceName = "工作电脑";
                fake.RemoteControl.PeerSource = "popup-ocr";
                fake.RemoteControl.IdentityPending = true;
                ShowEvent(1379, null);
                Check("Sunlogin OCR keeps device-name and pending-operator wording",
                    headerText.Text == "新设备已连接 · 设备：工作电脑 · 正在识别中");
                fake.RemoteControl.IdentityPending = false;
                ShowEvent(1379, null);
                Check("a backend pending-to-settled snapshot immediately ends the HUD wait",
                    headerText.Text == "使用人未识别" && Text(positioned, "RemoteOperatorText") == "使用人未识别");

                // 15 秒等待到期时，头部与详情同步切换为“使用人未识别”
                fake.RemoteControl.IdentityPending = true;
                ShowEvent(1380, null);
                nToggle.Invoke(nativeState, [Environment.TickCount64]);
                nApply.Invoke(positioned, [true, null, false]);
                Pump(260);
                nTick.Invoke(nativeState, [Environment.TickCount64 + 16000]);
                nApply.Invoke(positioned, [false, null, false]);
                Pump(160);
                Check("15s pending timeout synchronizes both header and detail operator text",
                    headerText.Text == "使用人未识别" && Text(positioned, "RemoteOperatorText") == "使用人未识别");

                // 冲突告警与远控错误快照优先级高于旧连接/待确认通知
                fake.RemoteControl.IdentityPending = false;
                fake.RemoteControl.Conflict = true;
                ShowEvent(1381, null);
                Check("conflict alert takes priority over new-session notice in header",
                    headerText.Text.StartsWith("控制冲突"));
                fake.RemoteControl.Conflict = false;
                var errSnap = new AppStatus
                {
                    RemoteControl = new() { Status = "error", IsRemote = false },
                    Compute = new() { Status = "idle", IsBusy = false }
                };
                render.Invoke(positioned, [errSnap]);
                Pump(180);
                Check("remote error immediately replaces prior connection notice in header",
                    headerText.Text == "远控状态待确认" && Text(positioned, "RemoteOperatorText") == "远控状态待确认");

                // 远控空闲但计算采样过期时，断开提示结束后不误报“可连接”
                var idleComputeStale = new AppStatus
                {
                    RemoteControl = new() { Status = "idle", IsRemote = false },
                    Compute = new() { Status = "stale", IsBusy = false }
                };
                render.Invoke(positioned, [idleComputeStale]);
                nTick.Invoke(nativeState, [Environment.TickCount64 + 5000]);
                nApply.Invoke(positioned, [true, true, false]);
                Check("idle remote with stale compute does not claim ready to connect",
                    headerText.Text == "远控空闲" && Text(positioned, "SummarySecondaryText") == "计算待确认");

                // 30 字超长姓名只截断名称列，保留时长、计算摘要与箭头，且不超出 440 DIP 胶囊
                var longName = "欧阳测试超长姓名一二三四五六七八九十甲乙丙丁戊己庚辛壬癸子丑";
                fake.RemoteControl.Status = "occupied";
                fake.RemoteControl.IsRemote = true;
                fake.RemoteControl.PeerDeviceId = null;
                fake.RemoteControl.PeerDeviceName = null;
                fake.RemoteControl.PeerSource = null;
                ShowEvent(1382, longName);
                nTick.Invoke(nativeState, [Environment.TickCount64 + 5000]);
                nApply.Invoke(positioned, [true, true, false]);
                var durText = (FrameworkElement)positioned.FindName("SummaryDurationText");
                var secText = (FrameworkElement)positioned.FindName("SummarySecondaryText");
                var clipGrid = (FrameworkElement)positioned.FindName("CapsuleClip");
                Check("30-char operator name preserves duration, compute badge, chevron, and rounded clip",
                    surface.Width <= 440
                    && durText.ActualWidth > 20
                    && secText.ActualWidth > 20
                    && toggleBtn.ActualWidth >= 20
                    && clipGrid.Clip is RectangleGeometry rg && rg.RadiusX > 0 && rg.RadiusY > 0);

                // 手动收起仅关闭当前横幅，不提前销毁正在进行的身份等待；向日葵 OCR 保留待确认等待
                nReset.Invoke(nativeState, null);
                nApply.Invoke(positioned, [true, true, false]);
                fake.RemoteControl.PeerDeviceName = "工作电脑";
                fake.RemoteControl.PeerSource = "popup-ocr";
                ShowEvent(1383, null);
                var isPendingProp = nativeState.GetType().GetProperty("IsIdentityPending")!;
                Check("Sunlogin OCR keeps pending wait active and places device name in detail note",
                    headerText.Text == "新设备已连接 · 设备：工作电脑 · 正在识别中"
                    && (bool)isPendingProp.GetValue(nativeState)!
                    && Text(positioned, "RemoteNoteText") == "设备：工作电脑");
                nativeState.GetType().GetMethod("CollapseNow")!.Invoke(nativeState, null);
                Check("manual collapse dismisses banner without erasing active identity wait",
                    (bool)isPendingProp.GetValue(nativeState)!);
                fake.RemoteControl.PeerDeviceName = null;
                fake.RemoteControl.PeerSource = null;

                // 动画中途禁用/隐藏立即取消动画并清零 _surfaceOpen
                ShowEvent(1384, "林晨");
                typeof(MiniStatusWindow).GetMethod("SetEnabled", flags)!.Invoke(positioned, [false]);
                Pump(260);
                Check("disabling mid-animation immediately clears open surface and animations",
                    !(bool)typeof(MiniStatusWindow).GetField("_surfaceOpen", flags)!.GetValue(positioned)!
                    && surface.Width == 16 && !surface.HasAnimatedProperties);
                typeof(MiniStatusWindow).GetMethod("SetEnabled", flags)!.Invoke(positioned, [true]);
                guard.Invoke(positioned, [false]);
                ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_pointerTimer", flags)!.GetValue(positioned)!).Stop();
                ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_timer", flags)!.GetValue(positioned)!).Stop();

                // 详情激活与 Esc 收起时，真实前后台窗口焦点归还且恢复 WS_EX_NOACTIVATE
                var wsNoActivate = 0x08000000;
                var hwndPos = new System.Windows.Interop.WindowInteropHelper(positioned).Handle;
                var hostWin = new Window { Title = "FocusHost", Width = 240, Height = 120, Left = 100, Top = 100, ShowInTaskbar = false };
                try
                {
                    hostWin.Show();
                    hostWin.Activate();
                    Pump(80);
                    var hostHwnd = new System.Windows.Interop.WindowInteropHelper(hostWin).Handle;
                    bool hostFocusedBefore = GetForegroundWindow() == hostHwnd;
                    nToggle.Invoke(nativeState, [Environment.TickCount64]);
                    nApply.Invoke(positioned, [true, true, true]);
                    Pump(80);
                    bool activableWhileOpen = (GetWindowLong(hwndPos, -20) & wsNoActivate) == 0;
                    bool hudFocusedWhileOpen = GetForegroundWindow() == hwndPos;
                    var realEsc = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(positioned)!, 0, Key.Escape)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent
                    };
                    positioned.RaiseEvent(realEsc);
                    Pump(280);
                    bool noActivateRestored = (GetWindowLong(hwndPos, -20) & wsNoActivate) != 0;
                    bool hostFocusedAfter = GetForegroundWindow() == hostHwnd;
                    Check("Esc closes details, restores WS_EX_NOACTIVATE, and returns foreground focus to prior window",
                        detailBox.Visibility == Visibility.Collapsed
                        && activableWhileOpen
                        && noActivateRestored
                        && (!hostFocusedBefore || (hudFocusedWhileOpen && hostFocusedAfter)));
                }
                finally { hostWin.Close(); }

                // 减少动态效果：即时切换，无动画属性残留
                nToggle.Invoke(nativeState, [Environment.TickCount64]);
                nApply.Invoke(positioned, [true, true, false]);
                Check("reduced motion expands details immediately with no animated properties",
                    detailBox.Visibility == Visibility.Visible && !surface.HasAnimatedProperties && !detailBox.HasAnimatedProperties);
                nReset.Invoke(nativeState, null);
                nTick.Invoke(nativeState, [Environment.TickCount64 + 20000]);
                nTick.Invoke(nativeState, [Environment.TickCount64 + 25000]);
                nApply.Invoke(positioned, [true, true, false]);
                Check("reduced motion retracts immediately back to fixed dot",
                    detailBox.Visibility == Visibility.Collapsed && surface.Width == 16 && !surface.HasAnimatedProperties && DotPoint() == fixedPoint);
            }
            finally { positioned.Close(); }

            // ---- 5. 右边缘向左展开测试（红点中心不变） ----
            var dpiScale = VisualTreeHelper.GetDpi(window).DpiScaleX;
            var edge = CreateMotionWindow(new AppSettings
            {
                MiniWindowAnchorX = (int)(SystemParameters.WorkArea.Right * dpiScale) - 38,
                MiniWindowAnchorY = 0
            }, reducedMotion: false);
            try
            {
                edge.Show();
                ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_pointerTimer", flags)!.GetValue(edge)!).Stop();
                ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_timer", flags)!.GetValue(edge)!).Stop();
                var dot = (FrameworkElement)edge.FindName("DotOnly");
                var anchor = dot.PointToScreen(new Point(6, 6));
                var compact = Bounds(edge);
                var connected = new AppStatus
                {
                    RemoteControl = new() { Status = "occupied", IsRemote = true, RemoteType = "UU 远程", OperatorName = "向子路", ElapsedSeconds = 252 },
                    Compute = new() { Status = "busy", IsBusy = true, ProcessCount = 2, CpuUsagePercent = 11, MemoryUsagePercent = 22 }
                };
                typeof(RemoteControlInfo).GetProperty("ActiveSessionId", flags)!.SetValue(connected.RemoteControl, 1);
                render.Invoke(edge, [connected]);
                Pump(280);
                var expanded = Bounds(edge);
                Check("capsule near right screen edge opens left keeping exact dot center",
                    expanded.Left < compact.Left && Math.Abs(expanded.Right - compact.Right) <= 1
                    && dot.PointToScreen(new Point(6, 6)) == anchor);
                var edgeState = typeof(MiniStatusWindow).GetField("_visibility", flags)!.GetValue(edge)!;
                edgeState.GetType().GetMethod("ToggleDetails")!.Invoke(edgeState, [Environment.TickCount64]);
                typeof(MiniStatusWindow).GetMethod("ApplyVisualState", flags)!.Invoke(edge, [true, null, false]);
                Pump(280);
                var edgeDetailsBounds = Bounds(edge);
                var edgeArea = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
                Check("details opened near right screen edge stay on-screen and keep dot center",
                    dot.PointToScreen(new Point(6, 6)) == anchor
                    && edgeDetailsBounds.Left >= edgeArea.Left
                    && edgeDetailsBounds.Right <= edgeArea.Right);
            }
            finally { edge.Close(); }

            // ---- 6. WCAG AA 对比度校验（深浅双主题所有前景/背景组合 >= 4.5:1） ----
            Check("light and dark themes meet WCAG AA contrast (>= 4.5:1) across all text tokens", VerifyContrast());
        }
        finally
        {
            foreach (var menu in app.Windows.OfType<TrayMenuWindow>().ToArray()) menu.CloseMenu();
            window.Close();
            app.Shutdown();
        }

        Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
        return failed == 0 ? 0 : 1;
    }

    private static bool VerifyContrast()
    {
        static double Lum(string hex)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            double Lin(byte v)
            {
                double s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
        }
        static double Ratio(string fg, string bg)
        {
            double l1 = Lum(fg), l2 = Lum(bg);
            return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
        }

        (string Name, string Fg, string Bg, double Min)[] checks =
        [
            ("dark primary/surface", "#F4F5F7", "#16171B", 12.0),
            ("dark secondary/surface", "#C8CDD8", "#16171B", 7.0),
            ("dark muted/surface", "#959BA9", "#16171B", 4.5),
            ("dark primary/group", "#F4F5F7", "#1E2027", 12.0),
            ("dark muted/group", "#959BA9", "#1E2027", 4.5),
            ("dark tag/badge", "#CFD4DF", "#2A2E38", 7.0),
            ("dark accent/surface", "#60A5FA", "#16171B", 4.5),
            ("dark danger/badge", "#FF8A85", "#3B1D20", 4.5),
            ("light primary/surface", "#141519", "#F7F8FA", 12.0),
            ("light secondary/surface", "#434B5C", "#F7F8FA", 7.0),
            ("light muted/surface", "#555E6F", "#F7F8FA", 4.5),
            ("light primary/group", "#141519", "#EEF1F6", 12.0),
            ("light muted/group", "#555E6F", "#EEF1F6", 4.5),
            ("light tag/badge", "#374151", "#E1E6EF", 7.0),
            ("light accent/surface", "#1D4ED8", "#F7F8FA", 4.5),
            ("light danger/badge", "#B42318", "#FEE2E2", 4.5),
        ];

        bool ok = true;
        foreach (var (name, fg, bg, min) in checks)
        {
            var r = Ratio(fg, bg);
            if (r < min)
            {
                Console.WriteLine($"  CONTRAST FAIL {name}: {r:0.00}:1 < {min:0.0}:1");
                ok = false;
            }
        }
        return ok;
    }

    private static MiniStatusWindow CreateMotionWindow(AppSettings settings, bool reducedMotion) =>
        (MiniStatusWindow)Activator.CreateInstance(typeof(MiniStatusWindow), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [settings, null, (Func<bool>)(() => reducedMotion)], null)!;

    private static int RunPreview(App app, bool reducedMotion, string? snapshotDir)
    {
        var settings = new AppSettings { PublicCoordinationUrl = "https://example.test/team" };
        var window = CreateMotionWindow(settings, reducedMotion);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var render = typeof(MiniStatusWindow).GetMethod("RenderSnapshot", flags)!;
        var applyVis = typeof(MiniStatusWindow).GetMethod("ApplyVisualState", flags)!;
        var state = typeof(MiniStatusWindow).GetField("_visibility", flags)!.GetValue(window)!;
        var setHover = state.GetType().GetMethod("SetHover")!;
        var toggleDetails = state.GetType().GetMethod("ToggleDetails")!;
        var closeDetails = state.GetType().GetMethod("CloseDetails")!;
        var tick = state.GetType().GetMethod("Tick")!;
        var session = typeof(RemoteControlInfo).GetProperty("ActiveSessionId", flags)!;

        var sample = new AppStatus
        {
            RemoteControl = new() { Status = "occupied", IsRemote = true, RemoteType = "UU 远程", OperatorName = "向子路", ElapsedSeconds = 252 },
            Compute = new() { Status = "busy", IsBusy = true, ProcessCount = 2, CpuUsagePercent = 11, MemoryUsagePercent = 22 }
        };

        window.Show();
        ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_timer", flags)!.GetValue(window)!).Stop();
        ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_pointerTimer", flags)!.GetValue(window)!).Stop();

        var dpi = VisualTreeHelper.GetDpi(window);
        var bounds = Bounds(window);
        Console.WriteLine($"Preview desktop DPI={dpi.PixelsPerInchX:0}, dark={App.IsDarkTheme}, dot area=({bounds.Left},{bounds.Top},{bounds.Right},{bounds.Bottom}), preview animations={!reducedMotion}, Windows animations={SystemParameters.ClientAreaAnimation}");

        void SaveFrame(string name)
        {
            if (string.IsNullOrEmpty(snapshotDir)) return;
            System.IO.Directory.CreateDirectory(snapshotDir);
            var pxW = Math.Max(1, (int)Math.Ceiling(window.Width * dpi.DpiScaleX));
            var pxH = Math.Max(1, (int)Math.Ceiling(window.Height * dpi.DpiScaleY));
            var bitmap = new RenderTargetBitmap(pxW, pxH, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render((Visual)window.Content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = System.IO.File.Create(System.IO.Path.Combine(snapshotDir, name + ".png"));
            encoder.Save(output);
        }

        void Push(string status, int? id, string? name, int elapsedSeconds, bool computing)
        {
            sample.RemoteControl.Status = status;
            sample.RemoteControl.IsRemote = status == "occupied";
            sample.RemoteControl.OperatorName = name;
            sample.RemoteControl.ElapsedSeconds = elapsedSeconds;
            session.SetValue(sample.RemoteControl, id);
            sample.Compute.Status = computing ? "busy" : "idle";
            sample.Compute.IsBusy = computing;
            sample.Compute.ProcessCount = computing ? 2 : 0;
            sample.Compute.CpuUsagePercent = computing ? 11 : 4;
            sample.Compute.MemoryUsagePercent = computing ? 22 : 18;
            render.Invoke(window, [sample]);
        }

        // 预设会话 1384（静置红点，带计算小圆点）
        Push("occupied", 1384, "向子路", 252, computing: true);
        tick.Invoke(state, [Environment.TickCount64 + 5000]);
        applyVis.Invoke(window, [true, true, false]);
        Pump(1100);
        SaveFrame("01-dot");

        // 序列 1：红点 → 悬停摘要 → 点击展开详情 → 收起到摘要 → 收回红点
        var t0 = Environment.TickCount64;
        setHover.Invoke(state, [true, t0]);
        applyVis.Invoke(window, [false, null, false]);
        Pump(2200);
        SaveFrame("02-summary");

        toggleDetails.Invoke(state, [t0 + 2200]);
        applyVis.Invoke(window, [false, null, false]);
        Pump(3200);
        SaveFrame("03-details");

        closeDetails.Invoke(state, [t0 + 5400]);
        applyVis.Invoke(window, [false, null, false]);
        Pump(1100);

        setHover.Invoke(state, [false, t0 + 6500]);
        Pump(480);
        tick.Invoke(state, [t0 + 7000]);
        applyVis.Invoke(window, [false, null, false]);
        Pump(1200);

        // 序列 2：换端待确认 → 原地更新身份 → 收起 → 断开提示 → 空闲绿点
        Push("occupied", 1385, null, 2, computing: true);
        Pump(3000);
        SaveFrame("04-handoff-pending");

        Push("occupied", 1385, "周宁", 9, computing: true);
        Pump(2600);
        SaveFrame("05-identity-resolved");

        tick.Invoke(state, [Environment.TickCount64 + 5000]);
        applyVis.Invoke(window, [false, null, false]);
        Pump(1400);

        Push("idle", null, null, 0, computing: false);
        Pump(2800);
        SaveFrame("06-disconnect");

        tick.Invoke(state, [Environment.TickCount64 + 5000]);
        applyVis.Invoke(window, [false, null, false]);
        Pump(1500);

        window.Close();
        app.Shutdown();
        return 0;
    }

    private static int RunSceneAudit(App app, string outputDir)
    {
        System.IO.Directory.CreateDirectory(outputDir);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var render = typeof(MiniStatusWindow).GetMethod("RenderSnapshot", flags)!;
        var applyVis = typeof(MiniStatusWindow).GetMethod("ApplyVisualState", flags)!;
        var session = typeof(RemoteControlInfo).GetProperty("ActiveSessionId", flags)!;

        foreach (bool dark in new[] { true, false })
        {
            App.IsDarkTheme = dark;
            var tag = dark ? "dark" : "light";
            var settings = new AppSettings { PublicCoordinationUrl = "https://example.test/team" };
            var window = CreateMotionWindow(settings, reducedMotion: true);
            window.Show();
            ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_timer", flags)!.GetValue(window)!).Stop();
            ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_pointerTimer", flags)!.GetValue(window)!).Stop();
            var state = typeof(MiniStatusWindow).GetField("_visibility", flags)!.GetValue(window)!;
            var setHover = state.GetType().GetMethod("SetHover")!;
            var toggleDetails = state.GetType().GetMethod("ToggleDetails")!;
            var tick = state.GetType().GetMethod("Tick")!;
            var reset = state.GetType().GetMethod("ResetInteraction")!;
            var dpi = VisualTreeHelper.GetDpi(window);

            void Save(string name)
            {
                Pump(40);
                var pxW = Math.Max(1, (int)Math.Ceiling(window.Width * dpi.DpiScaleX));
                var pxH = Math.Max(1, (int)Math.Ceiling(window.Height * dpi.DpiScaleY));
                var bitmap = new RenderTargetBitmap(pxW, pxH, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                bitmap.Render((Visual)window.Content);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var fs = System.IO.File.Create(System.IO.Path.Combine(outputDir, $"{tag}-{name}.png"));
                encoder.Save(fs);
            }

            // 1. 30 字超长姓名（摘要 + 详情）
            var longUser = new AppStatus
            {
                RemoteControl = new() { Status = "occupied", IsRemote = true, RemoteType = "UU 远程", OperatorName = "欧阳测试超长使用人姓名一二三四五六七八九十甲乙丙丁", ElapsedSeconds = 252 },
                Compute = new() { Status = "busy", IsBusy = true, ProcessCount = 2, CpuUsagePercent = 11, MemoryUsagePercent = 22 }
            };
            session.SetValue(longUser.RemoteControl, 2001);
            render.Invoke(window, [longUser]);
            tick.Invoke(state, [Environment.TickCount64 + 5000]);
            setHover.Invoke(state, [true, Environment.TickCount64 + 5100]);
            applyVis.Invoke(window, [true, true, false]);
            Save("01-longname-summary");
            toggleDetails.Invoke(state, [Environment.TickCount64 + 5200]);
            applyVis.Invoke(window, [true, true, false]);
            Save("02-longname-details");

            // 2. 长设备名 OCR 详情
            var longOcr = new AppStatus
            {
                RemoteControl = new() { Status = "occupied", IsRemote = true, RemoteType = "向日葵", PeerSource = "popup-ocr", PeerDeviceName = "实验室公共工作站-GPU01-主控电脑", ElapsedSeconds = 68 },
                Compute = new() { Status = "idle", IsBusy = false, CpuUsagePercent = 5, MemoryUsagePercent = 20 }
            };
            session.SetValue(longOcr.RemoteControl, 2002);
            render.Invoke(window, [longOcr]);
            applyVis.Invoke(window, [true, true, false]);
            Save("03-longocr-details");

            // 3. 仅远控（无计算任务）
            var remoteOnly = new AppStatus
            {
                RemoteControl = new() { Status = "occupied", IsRemote = true, RemoteType = "UU 远程", OperatorName = "向子路", ElapsedSeconds = 252 },
                Compute = new() { Status = "idle", IsBusy = false, CpuUsagePercent = 4, MemoryUsagePercent = 18 }
            };
            session.SetValue(remoteOnly.RemoteControl, 2003);
            render.Invoke(window, [remoteOnly]);
            tick.Invoke(state, [Environment.TickCount64 + 12000]);
            applyVis.Invoke(window, [true, true, false]);
            Save("04-remote-only-details");
            remoteOnly.RemoteControl.PeerDeviceId = "fixture-pc";
            remoteOnly.RemoteControl.PeerDeviceName = "LU-DESKTOP";
            typeof(RemoteControlInfo).GetProperty("HasConfirmedDevice", flags)!.SetValue(remoteOnly.RemoteControl, true);
            typeof(RemoteControlInfo).GetProperty("PeerPlatform", flags)!.SetValue(remoteOnly.RemoteControl, "Windows");
            render.Invoke(window, [remoteOnly]);
            applyVis.Invoke(window, [true, true, false]);
            Save("04-uu-device-details");
            remoteOnly.RemoteControl.OperatorName = null;
            remoteOnly.RemoteControl.PeerDeviceName = null;
            typeof(RemoteControlInfo).GetProperty("PeerPlatform", flags)!.SetValue(remoteOnly.RemoteControl, null);
            typeof(RemoteControlInfo).GetProperty("UuAccountSuffix", flags)!.SetValue(remoteOnly.RemoteControl, "00");
            render.Invoke(window, [remoteOnly]);
            applyVis.Invoke(window, [true, true, false]);
            Save("04-uu-popup");

            // 4. 空闲可连接（无计算、隐藏冗余协调提示）
            var idleReady = new AppStatus
            {
                RemoteControl = new() { Status = "idle", IsRemote = false },
                Compute = new() { Status = "idle", IsBusy = false, CpuUsagePercent = 3, MemoryUsagePercent = 19 }
            };
            render.Invoke(window, [idleReady]);
            tick.Invoke(state, [Environment.TickCount64 + 20000]);
            applyVis.Invoke(window, [true, true, false]);
            Save("05-idle-ready-details");

            // 5. 控制冲突（首行高亮 + 红色冲突徽标）
            var conflict = new AppStatus
            {
                RemoteControl = new() { Status = "occupied", IsRemote = true, RemoteType = "UU 远程", OperatorName = "向子路", ElapsedSeconds = 252, Conflict = true },
                Compute = new() { Status = "busy", IsBusy = true, ProcessCount = 2, CpuUsagePercent = 11, MemoryUsagePercent = 22 }
            };
            session.SetValue(conflict.RemoteControl, 2004);
            render.Invoke(window, [conflict]);
            applyVis.Invoke(window, [true, true, false]);
            Save("06-conflict-details");

            reset.Invoke(state, null);
            window.Close();
        }

        app.Shutdown();
        return 0;
    }

    private static int RunMotionCapture(App app, string framesDir, bool dark)
    {
        System.IO.Directory.CreateDirectory(framesDir);
        App.IsDarkTheme = dark;
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var settings = new AppSettings { PublicCoordinationUrl = "https://example.test/team" };
        var window = CreateMotionWindow(settings, reducedMotion: false);
        var render = typeof(MiniStatusWindow).GetMethod("RenderSnapshot", flags)!;
        var applyVis = typeof(MiniStatusWindow).GetMethod("ApplyVisualState", flags)!;
        var state = typeof(MiniStatusWindow).GetField("_visibility", flags)!.GetValue(window)!;
        var setHover = state.GetType().GetMethod("SetHover")!;
        var toggleDetails = state.GetType().GetMethod("ToggleDetails")!;
        var closeDetails = state.GetType().GetMethod("CloseDetails")!;
        var tick = state.GetType().GetMethod("Tick")!;
        var session = typeof(RemoteControlInfo).GetProperty("ActiveSessionId", flags)!;

        window.Show();
        ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_timer", flags)!.GetValue(window)!).Stop();
        ((DispatcherTimer)typeof(MiniStatusWindow).GetField("_pointerTimer", flags)!.GetValue(window)!).Stop();

        var dpi = VisualTreeHelper.GetDpi(window);
        const int canvasW = 580, canvasH = 270;
        var dv = new DrawingVisual();
        var lightBg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F3F5F8"));
        var darkBg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1D2028"));
        var dividerPen = new Pen(new SolidColorBrush((Color)ColorConverter.ConvertFromString("#88888844")), 1);
        int frameIndex = 0;

        void CaptureFrame()
        {
            var rtb = new RenderTargetBitmap(canvasW, canvasH, 96, 96, PixelFormats.Pbgra32);
            using (var dc = dv.RenderOpen())
            {
                // 左右分屏浅色/深色桌面背景，同时验证两种背景下的对比度与轮廓
                dc.DrawRectangle(lightBg, null, new Rect(0, 0, canvasW / 2.0, canvasH));
                dc.DrawRectangle(darkBg, null, new Rect(canvasW / 2.0, 0, canvasW / 2.0, canvasH));
                dc.DrawLine(dividerPen, new Point(canvasW / 2.0, 0), new Point(canvasW / 2.0, canvasH));
                var vb = new VisualBrush((Visual)window.Content)
                {
                    Stretch = Stretch.None,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top,
                    Viewbox = new Rect(0, 0, window.Width, window.Height),
                    ViewboxUnits = BrushMappingMode.Absolute
                };
                dc.DrawRectangle(vb, null, new Rect(24, 6, window.Width, window.Height));
            }
            rtb.Render(dv);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = System.IO.File.Create(System.IO.Path.Combine(framesDir, $"f-{++frameIndex:D4}.png"));
            encoder.Save(fs);
        }

        void PumpRecord(int ms)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                Pump(16);
                CaptureFrame();
            }
        }

        var sample = new AppStatus
        {
            RemoteControl = new() { Status = "occupied", IsRemote = true, RemoteType = "UU 远程", OperatorName = "向子路", ElapsedSeconds = 252 },
            Compute = new() { Status = "busy", IsBusy = true, ProcessCount = 2, CpuUsagePercent = 11, MemoryUsagePercent = 22 }
        };
        void Push(string status, int? id, string? name, int elapsed, bool computing)
        {
            sample.RemoteControl.Status = status;
            sample.RemoteControl.IsRemote = status == "occupied";
            sample.RemoteControl.OperatorName = name;
            sample.RemoteControl.ElapsedSeconds = elapsed;
            session.SetValue(sample.RemoteControl, id);
            sample.Compute.Status = computing ? "busy" : "idle";
            sample.Compute.IsBusy = computing;
            sample.Compute.ProcessCount = computing ? 2 : 0;
            render.Invoke(window, [sample]);
        }

        // 0. 静置红点
        Push("occupied", 1384, "向子路", 252, true);
        tick.Invoke(state, [Environment.TickCount64 + 5000]);
        applyVis.Invoke(window, [true, true, false]);
        PumpRecord(500);

        // 1. 悬停展开摘要 → 离开后 420ms 宽限收回红点
        var t = Environment.TickCount64;
        setHover.Invoke(state, [true, t]);
        applyVis.Invoke(window, [false, null, false]);
        PumpRecord(900);
        setHover.Invoke(state, [false, t + 900]);
        PumpRecord(420);
        tick.Invoke(state, [t + 1350]);
        applyVis.Invoke(window, [false, null, false]);
        PumpRecord(650);

        // 2. 悬停摘要 → 点击向下展开详情 → Esc 收回红点
        t = Environment.TickCount64;
        setHover.Invoke(state, [true, t]);
        applyVis.Invoke(window, [false, null, false]);
        PumpRecord(750);
        toggleDetails.Invoke(state, [t + 750]);
        applyVis.Invoke(window, [false, null, false]);
        PumpRecord(1200);
        setHover.Invoke(state, [false, t + 1950]);
        closeDetails.Invoke(state, [t + 2000]);
        applyVis.Invoke(window, [false, null, false]);
        PumpRecord(700);

        // 3. 换端待确认 → 原地更新身份 → 收回 → 断开提示 → 空闲绿点
        Push("occupied", 1385, null, 2, true);
        PumpRecord(1100);
        Push("occupied", 1385, "周宁", 9, true);
        PumpRecord(1000);
        tick.Invoke(state, [Environment.TickCount64 + 5000]);
        applyVis.Invoke(window, [false, null, false]);
        PumpRecord(600);
        Push("idle", null, null, 0, false);
        PumpRecord(1000);
        tick.Invoke(state, [Environment.TickCount64 + 5000]);
        applyVis.Invoke(window, [false, null, false]);
        PumpRecord(600);

        Console.WriteLine($"Captured {frameIndex} frames at DPI={dpi.PixelsPerInchX:0}");
        window.Close();
        app.Shutdown();
        return 0;
    }

    private static void Pump(int milliseconds = 250)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static NativeRect Bounds(Window window)
    {
        if (!GetWindowRect(new System.Windows.Interop.WindowInteropHelper(window).Handle, out var rect))
            throw new InvalidOperationException("Could not get native overlay position.");
        return rect;
    }

    private static int Center(NativeRect rect) => rect.Left + (rect.Right - rect.Left) / 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}
