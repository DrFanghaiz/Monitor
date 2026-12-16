using System.ComponentModel;
using System.ServiceProcess;
using Monitor.BootHost;
using Monitor.App.Infrastructure.Security;

const string serviceName = "SentinelBootStatus";
var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sentinel");
if (!string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), installed, StringComparison.OrdinalIgnoreCase))
    return 1;

if (args is ["--clear-boot-status"])
{
    try
    {
        if (BootSecret.Read() is not null) BootSecret.Write(null);
        return 0;
    }
    catch (Win32Exception) { return 1; }
}

var run = BootEntryPoint.Find(Path.Combine(installed, "Sentinel.App.dll"));

if (run is not null)
    return (int)run.Invoke(null, null)!;

// A legacy payload has no boot service entry point. Acknowledge SCM startup without ever invoking desktop startup.
using var inactive = new ServiceBase { ServiceName = serviceName, AutoLog = false, CanStop = true, CanShutdown = true };
ServiceBase.Run(inactive);
return inactive.ExitCode;
