using System.Net;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Http;
using Monitor.App.Services;
using Serilog;

namespace Monitor.App.Infrastructure.Networking;

public static class ClientAddress
{
    public static string? From(HttpRequest request, TunnelService tunnel)
        => From(request, tunnel.ProxyProcessId, tunnel.Mode);

    public static string? From(HttpRequest request, int? proxyProcessId, string mode)
    {
        var connection = request.HttpContext.Connection;
        var peer = connection.RemoteIpAddress;
        if (peer == null || !IPAddress.IsLoopback(peer) || proxyProcessId == null
            || connection.LocalIpAddress == null
            || !IsOwnedLoopbackConnection(peer, connection.LocalIpAddress, connection.RemotePort, connection.LocalPort, proxyProcessId.Value))
            return peer?.ToString();

        return FromVerifiedForwarder(request, mode);
    }

    internal static string? FromVerifiedForwarder(HttpRequest request, string mode)
    {
        var peer = request.HttpContext.Connection.RemoteIpAddress;
        var header = mode == "ngrok" ? "X-Forwarded-For" : "CF-Connecting-IP";
        var value = request.Headers[header].ToString().Split(',').LastOrDefault()?.Trim();
        return IPAddress.TryParse(value, out var ip) ? ip.ToString() : peer?.ToString();
    }

    private static bool IsOwnedLoopbackConnection(IPAddress sourceAddress, IPAddress destinationAddress, int sourcePort, int destinationPort, int processId)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var size = 0;
        var status = GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 4, 0);
        if ((status != 0 && status != 122) || size <= 0)
        {
            Log.Warning("Cannot verify tunnel connection owner (TCP table error {Error})", status);
            return false;
        }
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            status = GetExtendedTcpTable(buffer, ref size, false, 2, 4, 0);
            if (status != 0)
            {
                Log.Warning("Cannot read tunnel connection owners (TCP table error {Error})", status);
                return false;
            }
            var count = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<TcpRow>();
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<TcpRow>(IntPtr.Add(buffer, 4 + i * rowSize));
                if (MatchesOwnedConnection(row, sourceAddress, destinationAddress, sourcePort, destinationPort, processId)) return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static int Port(uint value) => ((int)(value & 0xff) << 8) | (int)((value >> 8) & 0xff);

    internal static bool MatchesOwnedConnection(TcpRow row, IPAddress sourceAddress, IPAddress destinationAddress, int sourcePort, int destinationPort, int processId)
        => row.State == 5 && row.ProcessId == (uint)processId
           && Port(row.LocalPort) == sourcePort && Port(row.RemotePort) == destinationPort
           && new IPAddress(row.LocalAddress).Equals(sourceAddress.MapToIPv4())
           && new IPAddress(row.RemoteAddress).Equals(destinationAddress.MapToIPv4());

    [StructLayout(LayoutKind.Sequential)]
    internal struct TcpRow
    {
        public uint State, LocalAddress, LocalPort, RemoteAddress, RemotePort, ProcessId;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool ordered, int family, int tableClass, uint reserved);
}
