using System.Runtime.InteropServices;

namespace Monitor.App.Infrastructure.System;

internal static class WindowsCommandLine
{
    public static string[] Split(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return [];
        var arguments = CommandLineToArgvW(commandLine, out int count);
        if (arguments == IntPtr.Zero) return [];
        try
        {
            var result = new string[count];
            for (int i = 0; i < count; i++)
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(arguments, i * IntPtr.Size))!;
            return result;
        }
        finally
        {
            LocalFree(arguments);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);
}
