#requires -Version 7.0
$ErrorActionPreference = 'Stop'

if (-not ('ToDeskSessionObservation' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public static class ToDeskSessionObservation
{
    private delegate bool WindowCallback(IntPtr window, IntPtr state);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(WindowCallback callback, IntPtr state);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    public static bool HasArgument(string commandLine, string argument)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return false;
        var argv = CommandLineToArgvW(commandLine, out int count);
        if (argv == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            for (int i = 1; i < count; i++)
            {
                var value = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size));
                if (string.Equals(value, argument, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        finally { LocalFree(argv); }
    }

    public static HashSet<uint> GetHiddenSessionWindowOwners()
    {
        var owners = new HashSet<uint>();
        var name = new StringBuilder(256);
        if (!EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window) || GetClassName(window, name, name.Capacity) == 0
                || !string.Equals(name.ToString(), "TODESK_CLIENT", StringComparison.OrdinalIgnoreCase))
                return true;
            if (GetWindowThreadProcessId(window, out uint pid) != 0) owners.Add(pid);
            return true;
        }, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return owners;
    }
}
'@
}

$processes = @(Get-CimInstance Win32_Process -Filter "Name='ToDesk.exe' OR Name='ToDesk_Service.exe'")
$byPid = @{}
foreach ($process in $processes) { $byPid[$process.ProcessId] = $process }
$currentSession = (Get-Process -Id $PID).SessionId
$windowOwners = [ToDeskSessionObservation]::GetHiddenSessionWindowOwners()
$rows = @(foreach ($process in $processes | Sort-Object ProcessId) {
    $parent = $byPid[$process.ParentProcessId]
    $serviceParent = $null -ne $parent -and $parent.SessionId -eq 0 -and
        $parent.CreationDate -le $process.CreationDate -and
        ($parent.Name -eq 'ToDesk_Service.exe' -or [ToDeskSessionObservation]::HasArgument($parent.CommandLine, '--runservice'))
    $sameSession = $process.SessionId -eq $currentSession
    $hasVideoArg = [ToDeskSessionObservation]::HasArgument($process.CommandLine, '--isVideoSession')
    $hasHiddenWindow = $sameSession -and $windowOwners.Contains($process.ProcessId)
    [ordered]@{
        name = $process.Name; pid = $process.ProcessId; session_id = $process.SessionId
        parent_pid = $process.ParentProcessId; service_parent = $serviceParent
        command_line_readable = -not [string]::IsNullOrWhiteSpace($process.CommandLine)
        window_session_matches = $sameSession; hidden_client_window = $hasHiddenWindow
        candidate = $serviceParent -and $hasVideoArg -and $hasHiddenWindow
        video_session_arg = $hasVideoArg
    }
})
[ordered]@{
    checked_at = [datetimeoffset]::Now.ToString('o')
    observer_session_id = $currentSession
    processes = $rows
} | ConvertTo-Json -Depth 4 -Compress
