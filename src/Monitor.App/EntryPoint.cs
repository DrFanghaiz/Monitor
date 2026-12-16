using Monitor.App.Infrastructure.System;
using Monitor.App.Services;

namespace Monitor.App;

internal static class EntryPoint
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--boot-status-service"])
            return BootStatusService.Run();
        if (args is ["--clear-boot-status"])
            return BootPublication.Clear();
        if (args is ["--prepare-upgrade", var installedExecutable] && !InstallerDesktopExit.TryClose(installedExecutable))
            return 2;
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
