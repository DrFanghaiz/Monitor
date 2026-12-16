using System.Windows;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Monitor.App.Api;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.Database;
using Monitor.App.Infrastructure.Diagnostics;
using Monitor.App.Infrastructure.System;
using Monitor.App.Repositories;
using Monitor.App.Services;
using Serilog;

namespace Monitor.App;

public partial class App : Application
{
    private const string FactoryResetFailedArgument = "--factory-reset-failed";
    private const string BackupRestoreFailedArgument = "--backup-restore-failed";
    private readonly CancellationTokenSource _maintenanceCancellation = new();
    private Task? _maintenance;
    private ServiceProvider? _services;
    private CancellationTokenSource? _webCts;
    private Task? _webHostTask;
    private RemoteMonitorService? _remoteMonitorService;
    private ComputeMonitorService? _computeMonitorService;
    private TunnelService? _tunnelService;
    private AppControlService? _appControlService;
    private AdminUnlockSession? _adminUnlockSession;
    private WebServerInfo? _webServerInfo;
    private ServiceCollection? _serviceDescriptors;
    private readonly SemaphoreSlim _webConfigLock = new(1, 1);
    private volatile bool _lifecycleStopping;
    private bool _resetInProgress;
    private MainWindow? _mainWindow;
    private MiniStatusWindow? _miniWindow;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    // NotifyIcon 只保存 HICON，图标本体必须自己留着并在退出时释放，否则每次运行泄漏一个 GDI 句柄
    private System.Drawing.Icon? _trayIconImage;
    private System.IO.Stream? _trayIconStream;
    private AppSettings? _settings;
    private bool _trayTipShown;
    private static Mutex? _singleInstanceMutex;
    private FileStream? _bootOrigin;

    private static volatile bool _shutdownGuardEnabled = true;
    /// <summary>是否启用关机/注销保护（来自配置）。</summary>
    public static bool ShutdownGuardEnabled
    {
        get => _shutdownGuardEnabled;
        set => _shutdownGuardEnabled = value;
    }

    /// <summary>供迷你悬浮窗等访问的当前状态服务。</summary>
    public static StatusService? StatusService { get; private set; }

    private void Application_Startup(object sender, StartupEventArgs e)
    {
        var prepareUpgrade = e.Args.Contains("--prepare-upgrade", StringComparer.OrdinalIgnoreCase);
        var startInTray = e.Args.Contains("--startup", StringComparer.OrdinalIgnoreCase);
        // 单实例：已有 Sentinel 在运行时，激活它的窗口并退出本进程
        _singleInstanceMutex = CreateInstanceMutex(out var createdNew);
        if (!createdNew)
        {
            if (!startInTray && !prepareUpgrade) ActivateExistingInstance();
            Shutdown(prepareUpgrade ? 2 : 0);
            return;
        }

        if (prepareUpgrade)
        {
            try
            {
                var backup = BackupService.CreateUpgradeBackup(AppPaths.DatabasePath, AppPaths.ConfigPath);
                if (backup is not null) Console.WriteLine(backup);
                Shutdown(0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
            {
                Console.Error.WriteLine(ex.Message);
                Shutdown(3);
            }
            return;
        }

        AppPaths.EnsureDataDirectory();
        var dbPath = AppPaths.DatabasePath;
        var configPath = AppPaths.ConfigPath;

        // ---- Config ----
        var settings = AppSettings.Load();
        ShutdownGuardEnabled = settings.ShutdownGuardEnabled;
        IsDarkTheme = string.Equals(settings.Theme, "dark", StringComparison.OrdinalIgnoreCase);
        _settings = settings;
        // UI 追踪：环境变量或配置项任一打开即生效
        UiTrace.Enabled |= settings.UiTraceEnabled;

        // ---- Logging ----
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Is(UiTrace.Enabled ? Serilog.Events.LogEventLevel.Debug : Serilog.Events.LogEventLevel.Information)
            .WriteTo.Console()
            .WriteTo.File(AppPaths.LogPath,
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 5 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss} | {Level:u} | {Message}{NewLine}{Exception}")
            .CreateLogger();

        // 兜底：把未处理异常写进日志，避免进程静默消失
        AppDomain.CurrentDomain.UnhandledException += (_, a) =>
            Log.Error(a.ExceptionObject as Exception, "未处理的进程异常");
        DispatcherUnhandledException += (_, a) =>
        {
            Log.Error(a.Exception, "未处理的界面异常");
            UiTrace.Write("Fatal.Dispatcher", a.Exception.GetType().Name + ": " + a.Exception.Message);
        };
        TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            Log.Error(a.Exception, "未观察的任务异常");
            a.SetObserved();
        };

        Log.Information("Sentinel started; UI trace enabled={Enabled}", UiTrace.Enabled);
        settings.ConfigurationSaved = () => settings.BootPublicationStatus = BootPublication.Refresh(settings);
        settings.ConfigurationSaved();

        // ---- Database ----
        var dbFactory = new DbConnectionFactory(dbPath);
        SchemaInitializer.Initialize(dbFactory);

        // ---- Repositories ----
        var remoteSessionRepo = new RemoteSessionRepository(dbFactory);
        var computeSessionRepo = new ComputeSessionRepository(dbFactory);

        // ---- Services ----
        var statisticsService = new StatisticsService(remoteSessionRepo);
        var remoteMonitorService = new RemoteMonitorService(settings, remoteSessionRepo);
        var codeAttributionService = new CodeAttributionService();
        var computeProcessTracker = new ComputeProcessTracker(dbFactory);
        var computeMonitorService = new ComputeMonitorService(settings, computeSessionRepo, remoteMonitorService, codeAttributionService, computeProcessTracker);
        var webServerInfo = new WebServerInfo();
        var tunnelService = new TunnelService(settings, webServerInfo);
        var statusService = new StatusService(remoteMonitorService, computeMonitorService, settings);
        var webAccessService = new WebAccessService(settings);
        var backupService = new BackupService(settings, dbPath, configPath);
        var appControlService = new AppControlService();
        var adminUnlockSession = new AdminUnlockSession();

        // ---- DI Container ----
        var sc = new ServiceCollection();
        sc.AddWpfBlazorWebView();
#if DEBUG
        sc.AddBlazorWebViewDeveloperTools();
#endif

        sc.AddSingleton(settings);
        sc.AddSingleton(dbFactory);

        sc.AddSingleton<IRemoteSessionRepository>(remoteSessionRepo);
        sc.AddSingleton<IComputeSessionRepository>(computeSessionRepo);

        sc.AddSingleton(statisticsService);
        sc.AddSingleton(statusService);
        sc.AddSingleton(codeAttributionService);
        sc.AddSingleton(webAccessService);
        sc.AddSingleton(backupService);
        sc.AddSingleton(remoteMonitorService);
        sc.AddSingleton(computeMonitorService);
        sc.AddSingleton(tunnelService);
        sc.AddSingleton(webServerInfo);
        sc.AddSingleton(appControlService);
        sc.AddSingleton(adminUnlockSession);

        _services = sc.BuildServiceProvider();
        Resources.Add("services", _services);
        _remoteMonitorService = remoteMonitorService;
        _computeMonitorService = computeMonitorService;
        StatusService = statusService;
        _tunnelService = tunnelService;
        _appControlService = appControlService;
        _adminUnlockSession = adminUnlockSession;
        _webServerInfo = webServerInfo;
        _serviceDescriptors = sc;
        _appControlService.FactoryResetHandler = ResetToFactoryAsync;
        _appControlService.RestoreBackupHandler = name => RestoreBackupAsync(backupService, name);
        _appControlService.WebServerConfigHandler = UpdateWebServerConfigAsync;

        // ---- Background tasks ----
        var shutdownGuard = new ShutdownGuardWindow(() => ShutdownGuardEnabled && computeMonitorService.HasBusySnapshot);
        var maintenanceToken = _maintenanceCancellation.Token;
        var webhook = new MonitorWebhook(settings, statusService.GetSummaryStatus);
        _maintenance = Task.WhenAll(Task.Run(() => backupService.RunAutomaticBackupsAsync(maintenanceToken)),
            Task.Run(() => webhook.RunAsync(maintenanceToken)));
        _ = remoteMonitorService.StartAsync(CancellationToken.None);
        computeMonitorService.StartAsync(CancellationToken.None);

        // ---- Web API ----
        if (settings.WebServerEnabled)
        {
            StartWebHost(settings, sc, webServerInfo);
        }
        else
        {
            webServerInfo.MarkStopped("Web 发布未开启");
            Log.Information("Web server not started (disabled in config)");
        }

        // ---- Show window ----
        var window = new MainWindow(startInTray);
        _mainWindow = window;
        var installerExitSignal = InstallerDesktopExit.CreateSignal();
        var installerExitWait = ThreadPool.RegisterWaitForSingleObject(installerExitSignal,
            (_, _) => window.Dispatcher.BeginInvoke(new Action(ExitApplication)), null,
            Timeout.Infinite, executeOnlyOnce: false);
        window.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is false) adminUnlockSession.Lock();
        };
        window.StateChanged += (_, _) =>
        {
            if (window.WindowState == WindowState.Minimized) adminUnlockSession.Lock();
        };
        window.Closed += (_, _) =>
        {
            installerExitWait.Unregister(null);
            installerExitSignal.Dispose();
            shutdownGuard.Dispose();
            _maintenanceCancellation.Cancel();
            _lifecycleStopping = true;
            adminUnlockSession.Lock();
            try { _singleInstanceMutex?.Dispose(); } catch { }
            _webCts?.Cancel();
            try { _trayIcon?.Dispose(); } catch { }
            _trayIcon = null;
            try { _trayIconImage?.Dispose(); } catch { }
            _trayIconImage = null;
            try { _trayIconStream?.Dispose(); } catch { }
            _trayIconStream = null;
            try { _miniWindow?.Close(); } catch { }
            if (!_resetInProgress)
            {
                remoteMonitorService.Shutdown("app_exit");
                computeMonitorService.Shutdown("app_exit");
            }
            remoteMonitorService.Dispose();
            computeMonitorService.Dispose();
            tunnelService.Dispose();
            _services?.Dispose();
            Log.CloseAndFlush();
            Shutdown();
        };
        if (startInTray)
        {
            // 创建隐藏主窗口的句柄，以接收托盘和单实例激活消息。
            new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            Log.Information("Sentinel started in tray at Windows logon");
        }
        else
            window.Show();

        // ---- Mini overlay & tray ----
        _appControlService!.MiniWindowToggleHandler = enabled => SetMiniWindowEnabled(enabled, persist: true);
        _appControlService.MiniWindowEnabled = settings.MiniWindowEnabled;
        InitMiniWindow();
        InitTrayIcon();

        if (e.Args.Contains(FactoryResetFailedArgument, StringComparer.OrdinalIgnoreCase))
            MessageBox.Show(window, "恢复出厂未完成。Sentinel 已重新启动，详情请查看应用日志。",
                "恢复出厂未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (e.Args.Contains(BackupRestoreFailedArgument, StringComparer.OrdinalIgnoreCase))
            MessageBox.Show(window, "备份恢复未完成。Sentinel 已重新启动，详情请查看应用日志。",
                "备份恢复未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (e.Args.Contains("--verify-upgrade", StringComparer.OrdinalIgnoreCase))
            _ = ReportUpgradeHealthAsync(window, settings, statusService, webServerInfo, tunnelService);
    }

    private async Task ReportUpgradeHealthAsync(MainWindow window, AppSettings settings, StatusService status,
        WebServerInfo web, TunnelService tunnel)
    {
        var deadline = Environment.TickCount64 + 30_000;
        bool remoteReady, computeReady, webReady, publicReady;
        do
        {
            var current = status.GetFullStatus();
            remoteReady = !settings.RemoteMonitorEnabled || current.RemoteControl.Status is "idle" or "occupied";
            computeReady = !settings.ComputeMonitorEnabled || current.Compute.Status is "idle" or "busy";
            webReady = !settings.WebServerEnabled || web.Enabled;
            publicReady = !settings.TunnelEnabled || !settings.WebServerEnabled || tunnel.GetStatus().PublicReady;
            if (remoteReady && computeReady && webReady && publicReady) break;
            await Task.Delay(1000);
        }
        while (!_lifecycleStopping && Environment.TickCount64 < deadline);

        if (_lifecycleStopping) return;
        (string Label, bool Enabled, bool Ready)[] checks =
        [
            ("远控监测", settings.RemoteMonitorEnabled, remoteReady),
            ("计算监测", settings.ComputeMonitorEnabled, computeReady),
            ("本地 Web", settings.WebServerEnabled, webReady),
            ("公网访问", settings.TunnelEnabled && settings.WebServerEnabled, publicReady)
        ];
        var rollback = BootPublication.IsRegistered()
            ? "先卸载当前版本并保留数据，以移除开机状态服务。\n安装上一版后，在「备份管理」中恢复升级前备份。"
            : "用上一版安装程序重装，并选择保留数据。\n在「备份管理」中恢复本次升级前的备份。";
        new Ui.UpgradeHealthWindow(checks, rollback, IsDarkTheme) { Owner = window }.ShowDialog();
    }

    public void ShowMainWindow()
    {
        UiTrace.Write("Tray.ShowMainWindow.enter", UiTrace.Describe(_mainWindow, "main"));
        if (_mainWindow == null) return;
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        if (_miniWindow == null)
        {
            InitMiniWindow();
            _appControlService!.MiniWindowEnabled = _settings!.MiniWindowEnabled;
        }
        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        UiTrace.Write("Tray.ShowMainWindow.exit", UiTrace.Describe(_mainWindow, "main"));
    }

    public void SetMiniWindowEnabled(bool enabled, bool persist)
    {
        _miniWindow ??= new MiniStatusWindow(_settings!, StatusService);
        _miniWindow.SetEnabled(enabled);

        if (_appControlService != null) _appControlService.MiniWindowEnabled = enabled;
        if (persist && _settings != null)
        {
            _settings.MiniWindowEnabled = enabled;
            try { _settings.Save(); } catch { }
        }
    }

    /// <summary>当前界面主题；托盘菜单等混合界面据此取色（由 MainWindow.ApplyTitleBarTheme 维护）。</summary>
    public static bool IsDarkTheme { get; set; }

    /// <summary>用户正在拖动窗口/拖边框缩放。期间暂停定时刷新，避免和 WebView2 重绘抢主线程。</summary>
    public static bool IsUserResizing { get; set; }

    public bool IsExiting { get; private set; }

    public async void ExitApplication()
    {
        if (IsExiting || _resetInProgress) return;
        UiTrace.Write("Tray.ExitApplication", UiTrace.Describe(_mainWindow, "main"));
        IsExiting = true;
        _lifecycleStopping = true;
        _adminUnlockSession?.Lock();
        try { _miniWindow?.Close(); } catch { }
        await ShutdownBackgroundServicesForExitAsync();
        _mainWindow?.Close();
    }

    private async Task ShutdownBackgroundServicesForExitAsync()
    {
        var tasks = new List<Task> { StopWebHostPermanentlyAsync(), StopMaintenanceAsync() };
        if (_tunnelService != null)
            tasks.Add(_tunnelService.ShutdownAsync(CancellationToken.None));
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Background service shutdown failed during exit");
        }
    }

    /// <summary>关闭按钮：隐藏到托盘，保持监控/HUD 继续运行。</summary>
    public void HideToTray()
    {
        UiTrace.Write("Tray.HideToTray.enter", UiTrace.Describe(_mainWindow, "main"));
        if (_mainWindow == null)
        {
            UiTrace.Write("Tray.HideToTray.abort", "main window is null");
            return;
        }

        _adminUnlockSession?.Lock();
        _mainWindow.Hide();
        UiTrace.Write("Tray.HideToTray.exit", UiTrace.Describe(_mainWindow, "main"));

        if (!_trayTipShown && _trayIcon != null)
        {
            _trayTipShown = true;
            try
            {
                _trayIcon.ShowBalloonTip(2500, "Sentinel",
                    "Sentinel 仍在后台运行，可从托盘图标打开控制台或退出。",
                    System.Windows.Forms.ToolTipIcon.Info);
            }
            catch { }
        }
    }

    public void SaveThemePreference(string theme)
    {
        var normalized = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light";
        if (_settings == null || string.Equals(_settings.Theme, normalized, StringComparison.OrdinalIgnoreCase))
            return;
        _settings.Theme = normalized;
        try { _settings.Save(); } catch { }
    }

    public void RefreshMiniWindowTheme()
    {
        _miniWindow?.ApplyTheme();
    }

    private void InitMiniWindow()
    {
        if (_settings == null) return;
        _miniWindow = new MiniStatusWindow(_settings, StatusService);
        _miniWindow.SetEnabled(_settings.MiniWindowEnabled);
    }

    private void InitTrayIcon()
    {
        try
        {
            var stream = GetResourceStream(new Uri("pack://application:,,,/Assets/monitor-icon.ico"))?.Stream;
            _trayIconStream = stream;
            _trayIconImage = stream != null ? new System.Drawing.Icon(stream) : null;
            var icon = _trayIconImage ?? System.Drawing.SystemIcons.Application;

            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = icon,
                Text = "Sentinel 公用机管理系统",
                Visible = true
            };
            _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
            _trayIcon.MouseUp += (_, e) =>
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Right)
                    ShowTrayMenu();
            };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Tray icon init failed");
        }
    }

    private Ui.TrayMenuWindow? _trayMenu;

    /// <summary>托盘右键菜单：与主界面同一套视觉（圆角卡片、13px、跟随深浅色）。</summary>
    private void ShowTrayMenu()
    {
        try
        {
            // 同一时刻只允许一个菜单：窗口实例关掉后不能再 Show，所以每次新建，但要先关掉上一个，
            // 否则连续右键会一层层叠出多个菜单（4.7.20 修复）。
            _trayMenu?.CloseMenu();

            // 用图标真实矩形定位（右缘对齐 + 底边贴图标上沿）。图标宽度随缩放变化，
            // 用「光标 x + 16」总会略微探出图标右缘，看起来像没对齐。
            var icon = TryGetTrayIconRect();
            var anchor = icon.HasValue
                ? new System.Drawing.Point((icon.Value.Left + icon.Value.Right) / 2, (icon.Value.Top + icon.Value.Bottom) / 2)
                : System.Windows.Forms.Cursor.Position;
            var alignRight = icon.HasValue ? icon.Value.Right + 4 : (int?)null;

            // 悬停提示会和菜单叠在一起（「Sentinel 公用机管理系统」压在菜单底边），
            // 菜单打开期间临时清空，关掉后恢复。
            var savedTip = _trayIcon?.Text;
            try { if (_trayIcon != null) _trayIcon.Text = string.Empty; } catch { }

            var menu = new Ui.TrayMenuWindow();
            _trayMenu = menu;
            menu.Closed += (_, _) =>
            {
                try { if (_trayIcon != null && savedTip != null) _trayIcon.Text = savedTip; } catch { }
                if (ReferenceEquals(_trayMenu, menu)) _trayMenu = null;
            };

            UiTrace.Write("Tray.ShowMenu", $"anchor=({anchor.X},{anchor.Y}) icon={(icon.HasValue ? icon.Value.ToString() : "n/a")} dark={IsDarkTheme}");
            var controls = _appControlService!;
            menu.ShowItems(anchor, "Sentinel 托盘菜单", new[]
            {
                Ui.MenuItemSpec.Action("打开控制台", () => ShowMainWindow()),
                Ui.MenuItemSpec.Toggle("显示迷你悬浮窗", controls.MiniWindowEnabled,
                    () => controls.SetMiniWindowEnabled(!controls.MiniWindowEnabled)),
                Ui.MenuItemSpec.Divider(),
                Ui.MenuItemSpec.Action("退出 Sentinel", () => ExitApplication(), danger: true)
            }, alignRight);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Tray menu failed");
        }
    }

    /// <summary>
    /// 取托盘图标的真实窗口矩形（物理像素）。NotifyIcon 不暴露 hwnd/uID，
    /// 只能按 WinForms 宿主窗口类名前缀找到它，再试 uID 0..8；失败返回 null 由调用方退回光标定位。
    /// </summary>
    private static System.Drawing.Rectangle? TryGetTrayIconRect()
    {
        try
        {
            var host = IntPtr.Zero;
            var pid = (uint)Environment.ProcessId;
            NativeMethods.EnumWindows((h, _) =>
            {
                NativeMethods.GetWindowThreadProcessId(h, out var owner);
                if (owner != pid) return true;
                var cls = new System.Text.StringBuilder(256);
                NativeMethods.GetClassName(h, cls, cls.Capacity);
                if (cls.ToString().StartsWith("WindowsForms10.Window.0.app", StringComparison.Ordinal))
                {
                    host = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            if (host == IntPtr.Zero) return null;

            for (uint uid = 0; uid <= 8; uid++)
            {
                var data = new NativeMethods.NotifyIconData
                {
                    Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.NotifyIconData>(),
                    Window = host,
                    Id = uid
                };
                if (NativeMethods.Shell_NotifyIconGetRect(ref data, out var rc) == 0 && rc.Right > rc.Left)
                    return System.Drawing.Rectangle.FromLTRB(rc.Left, rc.Top, rc.Right, rc.Bottom);
            }
        }
        catch { }
        return null;
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        internal struct Rect { public int Left, Top, Right, Bottom; }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        internal struct NotifyIconData
        {
            public uint Size;
            public IntPtr Window;
            public uint Id;
            public Guid Guid;
        }

        internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        internal static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        internal static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int maxCount);

        [System.Runtime.InteropServices.DllImport("shell32.dll")]
        internal static extern int Shell_NotifyIconGetRect(ref NotifyIconData data, out Rect rect);
    }

    private async Task ResetToFactoryAsync()
    {
        if (_resetInProgress || IsExiting)
            return;

        string exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定 Sentinel 的启动路径。");
        _resetInProgress = true;
        _adminUnlockSession?.Lock();
        Log.Information("Factory reset requested");

        await AppControlService.ResetAndRestartAsync(async () =>
        {
            await AppControlService.DeleteFactoryDataAsync(StopForDataChangeAsync("factory_reset"),
                AppPaths.DatabasePath, AppPaths.ConfigPath, AppPaths.BackupDirectory);
            AppPaths.EnsureDataDirectory();
        }, failure => RestartAfterDataChange(exePath, failure, FactoryResetFailedArgument));
    }

    private async Task RestoreBackupAsync(BackupService backupService, string backupName)
    {
        if (_resetInProgress || IsExiting)
            throw new InvalidOperationException("Sentinel 正在退出或更换数据。");

        string exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定 Sentinel 的启动路径。");
        _resetInProgress = true;
        var restart = false;
        Exception? failure = null;
        try
        {
            await backupService.RestoreAsync(backupName, () =>
            {
                if (!_adminUnlockSession!.IsUnlocked(_settings!))
                    throw new InvalidOperationException("管理员会话已锁定，请重新解锁后再恢复。");
                restart = true;
                _adminUnlockSession.Lock();
                return StopForDataChangeAsync("backup_restore");
            });
        }
        catch (Exception ex) when (restart)
        {
            failure = ex;
        }
        finally
        {
            if (restart) RestartAfterDataChange(exePath, failure, BackupRestoreFailedArgument);
            else _resetInProgress = false;
        }
    }

    private void RestartAfterDataChange(string exePath, Exception? failure, string failureArgument)
    {
        if (failure != null)
            Log.Error(failure, "Sentinel data operation failed ({Operation}); restarting", failureArgument);

        try
        {
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            var start = new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exePath)!
            };
            if (failure != null) start.ArgumentList.Add(failureArgument);
            using var restarted = Process.Start(start)
                ?? throw new InvalidOperationException("Sentinel did not start.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to restart Sentinel after a data operation");
            MessageBox.Show("无法自动重新启动。Sentinel 将退出，请重新打开程序以恢复监控。",
                "Sentinel 重新启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Shutdown();
        }
    }

    private async Task StopForDataChangeAsync(string reason)
    {
        await Task.WhenAll(
            StopWebHostPermanentlyAsync(),
            StopMaintenanceAsync(),
            _computeMonitorService!.StopAsync(),
            _remoteMonitorService!.StopAsync(CancellationToken.None),
            _tunnelService!.ShutdownAsync(CancellationToken.None));
        _computeMonitorService.Shutdown(reason);
        _remoteMonitorService.Shutdown(reason);
        _remoteMonitorService.Dispose();
        if (BootPublication.IsRegistered() && BootPublication.Clear() != 0)
            throw new IOException("未能清除开机服务的公网发布凭据。");
    }

    private Task StopMaintenanceAsync()
    {
        _maintenanceCancellation.Cancel();
        return _maintenance ?? Task.CompletedTask;
    }

    private async Task StopWebHostPermanentlyAsync()
    {
        await _webConfigLock.WaitAsync();
        CancellationTokenSource? cts;
        Task? task;
        try
        {
            _lifecycleStopping = true;
            cts = _webCts;
            task = _webHostTask;
            _webCts = null;
            _webHostTask = null;
        }
        finally
        {
            _webConfigLock.Release();
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (task != null)
        {
            try { await task; } catch { }
        }
        cts?.Dispose();
        _webServerInfo?.MarkStopped();
        ReleaseBootOrigin();
    }

    private void ReleaseBootOrigin() => Interlocked.Exchange(ref _bootOrigin, null)?.Dispose();

    protected override void OnExit(ExitEventArgs e)
    {
        ReleaseBootOrigin();
        base.OnExit(e);
    }

    /// <summary>
    /// 单实例互斥体。4.7.6 之前是 Local\（会话级）：公用机上第二个登录会话（例如第二个 RDP 会话）
    /// 会各自跑一份 Sentinel，抢同一个 8080 端口和同一个 SQLite 文件。改为 Global\ 全机器唯一；
    /// 已存在的全局互斥体可能由另一个账户或卸载器持有。
    /// </summary>
    private static Mutex? CreateInstanceMutex(out bool createdNew)
    {
        try
        {
            return new Mutex(true, BootPublication.DesktopMutex, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            createdNew = false;
            return null;
        }
        catch (IOException)
        {
            return new Mutex(true, @"Local\Sentinel.App.SingleInstance", out createdNew);
        }
    }

    private static void ActivateExistingInstance()
    {
        var message = ShowConsoleMessage;
        if (message == 0) return;
        var windows = Process.GetProcessesByName("Sentinel.App");
        try
        {
            var hwnd = IntPtr.Zero;
            while ((hwnd = FindWindowEx(IntPtr.Zero, hwnd, null, "Sentinel")) != IntPtr.Zero)
            {
                GetWindowThreadProcessId(hwnd, out var pid);
                if (pid == Environment.ProcessId || !windows.Any(process => process.Id == pid)) continue;
                AllowSetForegroundWindow(pid);
                PostMessage(hwnd, message, IntPtr.Zero, IntPtr.Zero);
                break;
            }
        }
        finally
        {
            foreach (var process in windows) process.Dispose();
        }
    }

    internal static readonly int ShowConsoleMessage = RegisterWindowMessage("Sentinel.App.ShowConsole");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string title);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int pid);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    private void StartWebHost(AppSettings settings, ServiceCollection sc, WebServerInfo webServerInfo)
    {
        _ = Task.Run(async () =>
        {
            await _webConfigLock.WaitAsync();
            try
            {
                if (_lifecycleStopping) return;
                var (cts, runTask) = await StartWebHostInstanceAsync(sc, webServerInfo, settings.WebServerPort);
                _webCts = cts;
                _webHostTask = runTask;
                webServerInfo.MarkStarted(settings.WebServerPort);
                if (settings.TunnelEnabled && Infrastructure.Security.PasswordManager.IsPasswordSet(settings))
                    await _tunnelService!.StartAsync(CancellationToken.None);
                Log.Information("Web API listening on http://127.0.0.1:{Port}", settings.WebServerPort);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (_webHostTask is not { IsCompleted: false })
                    ReleaseBootOrigin();
                webServerInfo.MarkStopped($"Web 服务启动失败: {ex.Message}");
                Log.Error(ex, "Web API failed to start on port {Port}", settings.WebServerPort);
            }
            finally
            {
                _webConfigLock.Release();
            }
        });
    }

    private async Task<(CancellationTokenSource Cts, Task RunTask)> StartWebHostInstanceAsync(
        ServiceCollection sc, WebServerInfo webServerInfo, int port)
    {
        if (_bootOrigin == null && BootPublication.IsRegistered())
        {
            var deadline = Environment.TickCount64 + 15_000;
            while ((_bootOrigin = BootPublication.TryAcquireOrigin(BootPublication.InstallDirectory)) == null)
            {
                if (_lifecycleStopping) throw new OperationCanceledException();
                if (Environment.TickCount64 >= deadline)
                    throw new IOException("等待开机状态服务交接端口超时。");
                await Task.Delay(250);
            }
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Host.UseSerilog();

        foreach (var sd in sc)
            if (sd.ImplementationInstance != null)
                builder.Services.Add(sd);

        // 4.7.19：只信任本机来源。旧实现 AllowAnyOrigin + AllowAnyMethod + AllowAnyHeader，
        // 任何网页都能带着用户浏览器读取本机接口；生产页面全部同源（WebView 与本机 Kestrel），
        // 公网页面也由本机服务自己渲染，因此不需要放开跨源。
        builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
            .SetIsOriginAllowed(origin => Uri.TryCreate(origin, UriKind.Absolute, out var u) && u.IsLoopback)
            .AllowAnyHeader()
            .AllowAnyMethod()));
        builder.Services.ConfigureHttpJsonOptions(opts =>
        {
            opts.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower;
        });

        var app = builder.Build();
        app.UseWebSecurityHeaders();
        app.UseCors();

        app.MapAuthEndpoints();
        app.MapStatusEndpoints();
        app.MapStatisticsEndpoints();
        app.MapSettingsEndpoints();
        app.MapWebStatusPages();
        app.MapRemoteEndpoints();
        app.MapDeviceAdmin();

        try
        {
            await app.StartAsync(token);
        }
        catch
        {
            try { await app.DisposeAsync(); } catch { }
            cts.Dispose();
            throw;
        }

        var runTask = Task.Run(async () =>
        {
            try
            {
                await app.WaitForShutdownAsync(token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error(ex, "Web API stopped unexpectedly on port {Port}", port);
            }
            finally
            {
                try { await app.DisposeAsync(); } catch { }
                if (ReferenceEquals(_webCts, cts) && webServerInfo.Enabled)
                    webServerInfo.MarkStopped();
            }
        }, CancellationToken.None);

        return (cts, runTask);
    }

    private async Task<string?> UpdateWebServerConfigAsync(bool enabled, int port)
    {
        if (_settings == null || _webServerInfo == null || _serviceDescriptors == null)
            return "应用尚未初始化完成。";
        if (port is < 1024 or > 65535)
            return "端口必须在 1024 到 65535 之间。";

        await _webConfigLock.WaitAsync();
        try
        {
            if (_lifecycleStopping || _resetInProgress || IsExiting)
                return "程序正在退出或重置，无法修改 Web 服务设置。";

            var prevEnabled = _settings.WebServerEnabled;
            var prevPort = _settings.WebServerPort;
            var running = _webServerInfo.Enabled && _webHostTask is { IsCompleted: false };
            if (enabled == prevEnabled && port == prevPort && (!enabled || running))
                return null;

            if (!enabled)
            {
                _settings.WebServerEnabled = false;
                _settings.WebServerPort = port;
                try
                {
                    _settings.Save();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _settings.WebServerEnabled = prevEnabled;
                    _settings.WebServerPort = prevPort;
                    return "无法保存配置文件，请检查设置目录的写入权限。";
                }

                if (_settings.TunnelEnabled || (_tunnelService?.IsRunning ?? false) || (_tunnelService?.GetStatus().Configuring ?? false))
                    await _tunnelService!.DisableTunnelAsync();

                var oldCts = _webCts;
                var oldTask = _webHostTask;
                _webCts = null;
                _webHostTask = null;
                _webServerInfo.MarkStopped("Web 发布未开启");
                if (oldCts != null)
                {
                    try { oldCts.Cancel(); } catch { }
                }
                if (oldTask != null)
                {
                    try { await oldTask; } catch { }
                }
                oldCts?.Dispose();
                ReleaseBootOrigin();
                return null;
            }

            if (running && port == prevPort)
            {
                _settings.WebServerEnabled = true;
                try
                {
                    _settings.Save();
                    return null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _settings.WebServerEnabled = prevEnabled;
                    return "无法保存配置文件，请检查设置目录的写入权限。";
                }
            }

            CancellationTokenSource newCts;
            Task newTask;
            try
            {
                (newCts, newTask) = await StartWebHostInstanceAsync(_serviceDescriptors, _webServerInfo, port);
            }
            catch (Exception ex)
            {
                if (!running) ReleaseBootOrigin();
                Log.Error(ex, "Web API failed to bind port {Port}", port);
                return $"Web 服务启动失败（端口 {port} 可能被占用）: {ex.Message}";
            }

            _settings.WebServerEnabled = true;
            _settings.WebServerPort = port;
            try
            {
                _settings.Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _settings.WebServerEnabled = prevEnabled;
                _settings.WebServerPort = prevPort;
                try { newCts.Cancel(); } catch { }
                try { await newTask; } catch { }
                newCts.Dispose();
                if (!running) ReleaseBootOrigin();
                return "无法保存配置文件，请检查设置目录的写入权限。";
            }

            if (port != prevPort && _tunnelService != null)
            {
                await _tunnelService.CancelInFlightConfigAsync(permanentShutdown: false);
                await _tunnelService.StopAsync(CancellationToken.None);
            }

            var staleCts = _webCts;
            var staleTask = _webHostTask;
            _webCts = newCts;
            _webHostTask = newTask;
            _webServerInfo.ResetForStartup();
            _webServerInfo.MarkStarted(port);
            if (_settings.TunnelEnabled && Infrastructure.Security.PasswordManager.IsPasswordSet(_settings))
                await _tunnelService!.StartAsync(CancellationToken.None);
            Log.Information("Web API listening on http://127.0.0.1:{Port}", port);

            if (staleCts != null)
            {
                try { staleCts.Cancel(); } catch { }
            }
            if (staleTask != null)
            {
                try { await staleTask; } catch { }
            }
            staleCts?.Dispose();
            return null;
        }
        finally
        {
            _webConfigLock.Release();
        }
    }
}
