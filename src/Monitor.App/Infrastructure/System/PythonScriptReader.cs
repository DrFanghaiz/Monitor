using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Monitor.App.Infrastructure.System;

internal static class PythonScriptReader
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);

    public static bool IsPython(string processName) =>
        processName.Equals("python", StringComparison.OrdinalIgnoreCase)
        || processName.Equals("pythonw", StringComparison.OrdinalIgnoreCase);

    internal sealed record Entry(string? Script = null, string? Module = null)
    {
        public bool IsLanguageService => Module is "pylsp" or "jedi_language_server" or "debugpy.adapter";
        public bool NeedsConfirmation => Script is null && (Module is null or "ipykernel" or "ipykernel_launcher");
    }

    public static Entry? Read(int pid, long startTimeUtcTicks)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process.IsInvalid || !GetProcessTimes(process, out var creationTime, out _, out _, out _)
            || DateTime.FromFileTimeUtc(creationTime).Ticks != startTimeUtcTicks)
            return null;

        var probe = NtQueryInformationProcess(process, ProcessCommandLineInformation, IntPtr.Zero, 0, out int size);
        var headerSize = Marshal.SizeOf<UnicodeString>();
        if (probe is not (StatusInfoLengthMismatch or StatusBufferTooSmall) || size < headerSize)
            return null;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQueryInformationProcess(process, ProcessCommandLineInformation, buffer, size, out _) != 0)
                return null;
            var commandLine = Marshal.PtrToStructure<UnicodeString>(buffer);
            var offset = commandLine.Buffer.ToInt64() - buffer.ToInt64();
            if (offset < headerSize || offset > size - commandLine.Length || commandLine.Length % 2 != 0)
                return null;
            return ParseEntry(Marshal.PtrToStringUni(commandLine.Buffer, commandLine.Length / 2));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static string? FromCommandLine(string? commandLine) => ParseEntry(commandLine)?.Script;

    internal static Entry? ParseEntry(string? commandLine)
    {
        var arguments = WindowsCommandLine.Split(commandLine);
        for (int i = 1; i < arguments.Length; i++)
        {
            var argument = arguments[i];
            if (argument == "--")
                return i + 1 < arguments.Length ? ResolveTarget(arguments, i + 1) : null;
            if (argument == "--check-hash-based-pycs")
            {
                i++;
                continue;
            }
            if (argument == "-" || argument.StartsWith("--", StringComparison.Ordinal)) return null;
            if (!argument.StartsWith('-')) return ResolveTarget(arguments, i);

            for (int option = 1; option < argument.Length; option++)
            {
                var flag = argument[option];
                if (flag == 'm')
                {
                    var module = option + 1 < argument.Length ? argument[(option + 1)..]
                        : ++i < arguments.Length ? arguments[i] : null;
                    return module == "debugpy" ? DebugpyTarget(arguments, i + 1) : ModuleEntry(module);
                }
                if (flag is 'X' or 'W')
                {
                    if (option + 1 == argument.Length) i++;
                    break;
                }
                if (!"bBdEiIOPqRsSuvx".Contains(flag)) return null;
            }
        }
        return null;
    }

    private static Entry? ResolveTarget(string[] arguments, int index)
    {
        var target = arguments[index].Replace('\\', '/');
        if (target.EndsWith("/debugpy/launcher", StringComparison.OrdinalIgnoreCase)
            || target.EndsWith("/debugpy/launcher/__main__.py", StringComparison.OrdinalIgnoreCase))
        {
            var separator = Array.IndexOf(arguments, "--", index + 1);
            return separator >= 0 && separator + 1 < arguments.Length ? ScriptName(arguments[separator + 1]) : null;
        }
        if (target.EndsWith("/debugpy", StringComparison.OrdinalIgnoreCase)
            || target.EndsWith("/debugpy/__main__.py", StringComparison.OrdinalIgnoreCase))
            return DebugpyTarget(arguments, index + 1);
        if (target.EndsWith("/pydev/pydevd.py", StringComparison.OrdinalIgnoreCase))
        {
            for (int i = index + 1; i < arguments.Length; i++)
            {
                if (arguments[i] == "--file" && i + 1 < arguments.Length)
                    return Array.IndexOf(arguments, "--module", index + 1, i - index - 1) >= 0
                        ? ModuleEntry(arguments[i + 1]) : ScriptName(arguments[i + 1]);
            }
            return null;
        }
        return ScriptName(target);
    }

    private static Entry? DebugpyTarget(string[] arguments, int start)
    {
        for (int i = start; i < arguments.Length; i++)
        {
            var option = arguments[i];
            if (!option.StartsWith('-')) return ScriptName(option);
            if (option == "-m") return i + 1 < arguments.Length ? ModuleEntry(arguments[i + 1]) : null;
            if (option is "--wait-for-client" or "--log-to-stderr") continue;
            if (option is "--listen" or "--connect" or "--log-to" or "--parent-session-pid" or "--adapter-access-token"
                || option.StartsWith("--configure-", StringComparison.Ordinal))
                i++;
            else
                return null;
        }
        return null;
    }

    private static Entry? ModuleEntry(string? module) =>
        module is { Length: > 0 and <= 200 } && module.Split('.').All(segment =>
            segment.Length > 0 && (char.IsLetter(segment[0]) || segment[0] == '_')
            && segment.All(ch => char.IsLetterOrDigit(ch) || ch == '_'))
            ? new Entry(Module: module) : null;

    private static Entry? ScriptName(string argument)
    {
        if (argument.StartsWith('-')) return null;
        var name = Path.GetFileName(argument.Replace('\\', '/'));
        return Path.GetExtension(name).ToLowerInvariant() is ".py" or ".pyw" or ".pyz" or ".pyc" ? new Entry(Script: name) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
        out long kernelTime, out long userTime);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int informationClass,
        IntPtr information, int size, out int returnLength);
}
