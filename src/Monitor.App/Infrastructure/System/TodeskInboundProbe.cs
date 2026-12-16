using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using Serilog;

namespace Monitor.App.Infrastructure.System;

internal static class TodeskInboundProbe
{
    internal sealed record ProcessInfo(int Pid, int ParentPid, int Session, DateTime? Started, string Name, string? CommandLine);

    internal static bool HasSessionWorker(IReadOnlySet<int> windowOwners)
        => ProbeSessionWorker(windowOwners) == true;

    internal static bool? ProbeSessionWorker(IReadOnlySet<int> windowOwners)
    {
        try
        {
            using var search = new ManagementObjectSearcher
            {
                Query = new ObjectQuery("SELECT Name, ProcessId, ParentProcessId, SessionId, CreationDate, CommandLine "
                    + "FROM Win32_Process WHERE Name='ToDesk.exe' OR Name='ToDesk_Service.exe'"),
                Options = new global::System.Management.EnumerationOptions
                {
                    Rewindable = false,
                    Timeout = TimeSpan.FromSeconds(1)
                }
            };
            using var results = search.Get();
            var processes = new Dictionary<int, ProcessInfo>();
            foreach (ManagementObject row in results)
            {
                using (row)
                {
                    int pid = (int)(uint)row["ProcessId"];
                    var started = (string?)row["CreationDate"];
                    processes[pid] = new(pid, (int)(uint)row["ParentProcessId"], (int)(uint)row["SessionId"],
                        started == null ? null : ManagementDateTimeConverter.ToDateTime(started),
                        (string)row["Name"], (string?)row["CommandLine"]);
                }
            }

            using var current = Process.GetCurrentProcess();
            return Matches(processes, windowOwners, current.SessionId);
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or Win32Exception)
        {
            Log.Debug("ToDesk session process query unavailable: {Error}", ex.GetType().Name);
            return null;
        }
    }

    internal static bool Matches(IReadOnlyDictionary<int, ProcessInfo> processes, IReadOnlySet<int> windowOwners, int session)
    {
        foreach (int pid in windowOwners)
        {
            if (!processes.TryGetValue(pid, out var child) || child.Session != session
                || !string.Equals(child.Name, "ToDesk.exe", StringComparison.OrdinalIgnoreCase)
                || !processes.TryGetValue(child.ParentPid, out var parent) || parent.Session != 0
                || parent.Started is not DateTime parentStart || child.Started is not DateTime childStart
                || parentStart > childStart)
                continue;

            if (HasArgument(child.CommandLine, "--isVideoSession")
                && (string.Equals(parent.Name, "ToDesk_Service.exe", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(parent.Name, "ToDesk.exe", StringComparison.OrdinalIgnoreCase)
                        && HasArgument(parent.CommandLine, "--runservice"))))
                return true;
        }
        return false;
    }

    private static bool HasArgument(string? commandLine, string argument)
        => WindowsCommandLine.Split(commandLine).Skip(1).Contains(argument, StringComparer.OrdinalIgnoreCase);
}
