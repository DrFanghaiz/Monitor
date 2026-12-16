using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Monitor.App.Infrastructure.System;

public sealed record PeerNetworkInfo(string? DeviceName, string? Ip);

/// <summary>
/// 采集“控制端来源”信息（尽力而为，只读，失败返回空）：
///  - 向日葵：服务日志提供控制端出口或 P2P IP。
///  - ToDesk：从实时 TCP 连接读取对端 IP，优先内网 P2P。
/// </summary>
public static class PeerNetworkResolver
{
    public static PeerNetworkInfo Resolve(IEnumerable<string> activeToolIds)
    {
        string? ip = null;
        foreach (var tool in activeToolIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                switch (tool)
                {
                    case "sunlogin":
                        ip ??= SunloginLogProbe.GetLastRemoteIp();
                        break;
                    case "todesk":
                        ip ??= TodeskLiveProbe.GetPeerIp();
                        break;
                }
            }
            catch { }
        }
        return new PeerNetworkInfo(null, ip);
    }
}

/// <summary>解析向日葵本地日志中的控制端设备名与 IP。</summary>
public static class SunloginLogProbe
{
    static SunloginLogProbe()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
    }

    private static Encoding Gb18030
    {
        get
        {
            try { return Encoding.GetEncoding("GB18030"); }
            catch { return Encoding.UTF8; }
        }
    }

    public static string? GetLastControllerName()
    {
        var dir = FindLogDir();
        if (dir == null) return null;
        var path = Path.Combine(dir, "history.log");
        if (!File.Exists(path)) return null;
        try
        {
            // 向日葵运行时会独占 history.log，必须用共享读方式打开
            string text;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Gb18030))
                text = sr.ReadToEnd();

            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                // 不依赖中文字段解码（日志可能是 GBK），只按“时间 + 设备名”取最近一条记录
                // 格式：2026-10-29 22:21:28    AT***op 开始远程控制(识别码方式)
                var m = Regex.Match(line, @"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\s+(\S+)\s+");
                if (!m.Success) continue;
                if (!DateTime.TryParse(m.Groups[1].Value, out var ts)) continue;
                if ((DateTime.Now - ts).TotalHours > 6) continue; // 只取近 6 小时，避免历史旧名
                return m.Groups[2].Value;
            }
        }
        catch { }
        return null;
    }

    public static string? GetLastRemoteIp()
    {
        var dir = FindLogDir();
        if (dir == null) return null;
        string? latest = null;
        try
        {
            var files = Directory.GetFiles(dir, "awesun_service.*.log");
            if (files.Length == 0) return null;
            latest = files.OrderByDescending(File.GetLastWriteTime).First();
        }
        catch { return null; }
        if (latest == null) return null;

        try
        {
            var text = ReadTail(latest, 300 * 1024);
            string? ip = null;
            foreach (Match m in Regex.Matches(text, @"remote ip (\d{1,3}(?:\.\d{1,3}){3}):(\d+)"))
            {
                var port = m.Groups[2].Value;
                if (port == "4118") continue;      // 向日葵官方中转，忽略
                var addr = m.Groups[1].Value;
                if (addr == "127.0.0.1" || addr == "0.0.0.0") continue;
                ip = addr;
            }
            return ip;
        }
        catch { return null; }
    }

    private static string? FindLogDir()
    {
        try
        {
            foreach (var name in new[] { "AweSun", "awesun_guard", "AweSunService" })
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var dir = Path.GetDirectoryName(p.MainModule?.FileName);
                    if (string.IsNullOrEmpty(dir)) continue;
                    var log = Path.Combine(dir, "log");
                    if (Directory.Exists(log)) return log;
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        catch { }

        foreach (var d in new[] { @"D:\Software\xiangrikui\SunloginClient\log",
                                  @"C:\Program Files\Oray\AweSun\log" })
            if (Directory.Exists(d)) return d;
        return null;
    }

    private static string ReadTail(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var len = (int)Math.Min(fs.Length, maxBytes);
        if (len <= 0) return "";
        fs.Seek(-len, SeekOrigin.End);
        var buf = new byte[len];
        var read = fs.Read(buf, 0, len);
        return Encoding.UTF8.GetString(buf, 0, read);
    }
}

/// <summary>从 ToDesk 实时 TCP 连接中取对端 IP（优先内网 P2P）。</summary>
public static class TodeskLiveProbe
{
    public static string? GetPeerIp()
    {
        Process[] procs;
        try { procs = Process.GetProcessesByName("ToDesk"); }
        catch { return null; }

        try
        {
            var pids = new HashSet<uint>();
            foreach (var p in procs) { try { pids.Add((uint)p.Id); } catch { } }
            if (pids.Count == 0) return null;

            var privateIps = new List<string>();
            var publicIps = new List<string>();
            foreach (var row in GetTcpRows())
            {
                if (row.State != MibTcpStateEstab) continue;
                if (!pids.Contains(row.Pid)) continue;
                if (row.RemotePort == 443) continue; // 云端控制通道
                IPAddress ip;
                try { ip = new IPAddress((long)row.RemoteAddr); } catch { continue; }
                if (IPAddress.IsLoopback(ip)) continue;
                var s = ip.ToString();
                if (IsPrivate(ip)) privateIps.Add(s);
                else publicIps.Add(s);
            }
            if (privateIps.Count > 0)
                return privateIps.GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key;
            if (publicIps.Count > 0)
                return publicIps.GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key;
        }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }
        return null;
    }

    private static bool IsPrivate(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        if (b[0] == 10) return true;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        return false;
    }

    private const int AfInet = 2;
    private const int TcpTableOwnerPidConnections = 4;
    private const uint MibTcpStateEstab = 5;

#pragma warning disable CS0649 // 字段由非托管内存反序列化填充
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }
#pragma warning restore CS0649

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder,
        int ulAf, int tableClass, uint reserved);

    private static IEnumerable<(uint State, uint RemoteAddr, int RemotePort, uint Pid)> GetTcpRows()
    {
        var result = new List<(uint, uint, int, uint)>();
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
        if (size <= 0) return result;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidConnections, 0) != 0)
                return result;
            int count = Marshal.ReadInt32(buffer);
            var rowPtr = IntPtr.Add(buffer, 4);
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(IntPtr.Add(rowPtr, i * rowSize));
                var remotePort = (int)(((row.RemotePort & 0xFF) << 8) | ((row.RemotePort >> 8) & 0xFF));
                result.Add((row.State, row.RemoteAddr, remotePort, row.OwningPid));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }
}
