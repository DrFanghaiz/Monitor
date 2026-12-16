using System.Runtime.InteropServices;

namespace Monitor.App.Infrastructure.System;

// DXCore supplies the integrated/discrete classification that LibreHardwareMonitor's vendor type lacks.
internal static class WindowsGpuAdapters
{
    internal sealed record Adapter(string Name, string HardwareId, bool? Integrated);

    internal static List<Adapter> Read()
    {
        var result = new List<Adapter>();
        var factoryId = typeof(IAdapterFactory).GUID;
        Marshal.ThrowExceptionForHR(DXCoreCreateAdapterFactory(in factoryId, out var factory));
        try
        {
            var attribute = new Guid("0c9ece4d-2f6e-4f01-8c96-e89e331b47b1"); // D3D12 graphics
            var listId = typeof(IAdapterList).GUID;
            Marshal.ThrowExceptionForHR(factory.CreateAdapterList(1, in attribute, in listId, out var list));
            try
            {
                var adapterId = typeof(IAdapter).GUID;
                for (uint i = 0; i < list.GetAdapterCount(); i++)
                {
                    Marshal.ThrowExceptionForHR(list.GetAdapter(i, in adapterId, out var adapter));
                    try
                    {
                        if (!adapter.IsPropertySupported(11) || ReadBytes(adapter, 11)[0] == 0) continue;
                        var name = global::System.Text.Encoding.UTF8.GetString(ReadBytes(adapter, 2)).TrimEnd('\0');
                        var id = ReadBytes(adapter, 3);
                        var vendor = BitConverter.ToUInt32(id, 0);
                        var device = BitConverter.ToUInt32(id, 4);
                        var subsystem = BitConverter.ToUInt32(id, 8);
                        var revision = BitConverter.ToUInt32(id, 12);
                        bool? integrated = adapter.IsPropertySupported(12) ? ReadBytes(adapter, 12)[0] != 0 : null;
                        result.Add(new Adapter(name, $"VEN_{vendor:X4}&DEV_{device:X4}&SUBSYS_{subsystem:X8}&REV_{revision:X2}", integrated));
                    }
                    finally { Marshal.ReleaseComObject(adapter); }
                }
            }
            finally { Marshal.ReleaseComObject(list); }
        }
        finally { Marshal.ReleaseComObject(factory); }
        return result;
    }

    internal static (Adapter? Adapter, int SensorIndex) Select(IReadOnlyList<Adapter> adapters, IReadOnlyList<(string? DeviceId, bool IsIntel)> sensors)
    {
        // Unknown classifications are not treated as proof of an integrated GPU.
        var candidates = adapters.Where(a => a.Integrated == false).ToList();
        if (candidates.Count == 0) candidates = adapters.Where(a => a.Integrated == null).ToList();
        if (candidates.Count == 0) candidates = adapters.Where(a => a.Integrated == true).ToList();
        if (candidates.Count == 0) return (null, -1);

        foreach (var candidate in candidates)
        {
            // The same PCI identity with different classifications is ambiguous.
            if (adapters.Any(a => a.HardwareId.Equals(candidate.HardwareId, StringComparison.OrdinalIgnoreCase)
                                  && a.Integrated != candidate.Integrated)) continue;
            for (var i = 0; i < sensors.Count; i++)
            {
                var id = sensors[i].DeviceId;
                if (id?.Contains(candidate.HardwareId, StringComparison.OrdinalIgnoreCase) == true)
                    return (candidate, i);
                // Intel GCL exposes only the PCI device ID; use it only when it uniquely identifies both sides.
                if (sensors[i].IsIntel && id is { Length: 6 } && id.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    var prefix = "VEN_8086&DEV_" + id[2..];
                    if (candidate.HardwareId.StartsWith(prefix + "&", StringComparison.OrdinalIgnoreCase)
                        && adapters.Count(a => a.HardwareId.StartsWith(prefix + "&", StringComparison.OrdinalIgnoreCase)) == 1
                        && sensors.Count(sensor => sensor.IsIntel && string.Equals(sensor.DeviceId, id, StringComparison.OrdinalIgnoreCase)) == 1)
                        return (candidate, i);
                }
            }
        }
        return (candidates[0], -1);
    }

    private static byte[] ReadBytes(IAdapter adapter, int property)
    {
        Marshal.ThrowExceptionForHR(adapter.GetPropertySize(property, out var size));
        var length = checked((int)size);
        var memory = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.ThrowExceptionForHR(adapter.GetProperty(property, size, memory));
            var bytes = new byte[length];
            Marshal.Copy(memory, bytes, 0, length);
            return bytes;
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    [DllImport("dxcore.dll", ExactSpelling = true)]
    private static extern int DXCoreCreateAdapterFactory(in Guid riid, [MarshalAs(UnmanagedType.Interface)] out IAdapterFactory factory);

    [ComImport, Guid("78ee5945-c36e-4b13-a669-005dd11c0f06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAdapterFactory
    {
        [PreserveSig] int CreateAdapterList(uint count, in Guid attributes, in Guid riid, [MarshalAs(UnmanagedType.Interface)] out IAdapterList list);
    }

    [ComImport, Guid("526c7776-40e9-459b-b711-f32ad76dfc28"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAdapterList
    {
        [PreserveSig] int GetAdapter(uint index, in Guid riid, [MarshalAs(UnmanagedType.Interface)] out IAdapter adapter);
        [PreserveSig] uint GetAdapterCount();
    }

    [ComImport, Guid("f0db4c7f-fe5a-42a2-bd62-f2a6cf6fc83e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAdapter
    {
        [PreserveSig] [return: MarshalAs(UnmanagedType.U1)] bool IsValid();
        [PreserveSig] [return: MarshalAs(UnmanagedType.U1)] bool IsAttributeSupported(in Guid attribute);
        [PreserveSig] [return: MarshalAs(UnmanagedType.U1)] bool IsPropertySupported(int property);
        [PreserveSig] int GetProperty(int property, nuint size, IntPtr value);
        [PreserveSig] int GetPropertySize(int property, out nuint size);
    }
}
