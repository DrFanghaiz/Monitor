using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Monitor.App.Infrastructure.Security;

internal static class BootSecret
{
    private const string Key = "L$Sentinel.BootPublication";
    private const uint GetPrivateInformation = 0x00000004;
    private const uint CreateSecret = 0x00000020;
    private const int ObjectNameNotFound = unchecked((int)0xC0000034);

    public static string? Read()
    {
        var policy = Open(GetPrivateInformation);
        using var key = new NativeString(Key);
        try
        {
            int status = LsaRetrievePrivateData(policy, key.Pointer, out var buffer);
            if (status == ObjectNameNotFound) return null;
            Check(status);
            try
            {
                var value = Marshal.PtrToStructure<UnicodeString>(buffer);
                return Marshal.PtrToStringUni(value.Buffer, value.Length / 2);
            }
            finally { LsaFreeMemory(buffer); }
        }
        finally { LsaClose(policy); }
    }

    public static void Write(string? value)
    {
        var policy = Open(CreateSecret);
        using var key = new NativeString(Key);
        using var data = value is null ? null : new NativeString(value);
        try
        {
            int status = LsaStorePrivateData(policy, key.Pointer, data?.Pointer ?? IntPtr.Zero);
            if (value is not null || status != ObjectNameNotFound) Check(status);
        }
        finally { LsaClose(policy); }
    }

    private static IntPtr Open(uint access)
    {
        var attributes = new ObjectAttributes { Length = (uint)Marshal.SizeOf<ObjectAttributes>() };
        Check(LsaOpenPolicy(IntPtr.Zero, ref attributes, access, out var policy));
        return policy;
    }

    private static void Check(int status)
    {
        if (status != 0) throw new Win32Exception((int)LsaNtStatusToWinError(status));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    private sealed class NativeString : IDisposable
    {
        public IntPtr Pointer { get; }
        private readonly IntPtr _buffer;
        private readonly int _length;

        public NativeString(string value)
        {
            _length = checked(value.Length * 2);
            var size = checked((ushort)(_length + 2));
            Pointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            _buffer = Marshal.StringToHGlobalUni(value);
            Marshal.StructureToPtr(new UnicodeString { Length = (ushort)_length, MaximumLength = size, Buffer = _buffer }, Pointer, false);
        }

        public void Dispose()
        {
            Marshal.Copy(new byte[_length], 0, _buffer, _length);
            Marshal.FreeHGlobal(_buffer);
            Marshal.FreeHGlobal(Pointer);
        }
    }

    [DllImport("advapi32.dll")]
    private static extern int LsaOpenPolicy(IntPtr systemName, ref ObjectAttributes attributes, uint access, out IntPtr policy);
    [DllImport("advapi32.dll")]
    private static extern int LsaRetrievePrivateData(IntPtr policy, IntPtr key, out IntPtr data);
    [DllImport("advapi32.dll")]
    private static extern int LsaStorePrivateData(IntPtr policy, IntPtr key, IntPtr data);
    [DllImport("advapi32.dll")]
    private static extern int LsaClose(IntPtr handle);
    [DllImport("advapi32.dll")]
    private static extern int LsaFreeMemory(IntPtr buffer);
    [DllImport("advapi32.dll")]
    private static extern uint LsaNtStatusToWinError(int status);
}
