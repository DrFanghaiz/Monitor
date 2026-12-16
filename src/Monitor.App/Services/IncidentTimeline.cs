using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Security;
using System.Xml;
using System.Xml.Linq;

namespace Monitor.App.Services;

public sealed record Incident(DateTime Time, string Source, string Detail);

public sealed record IncidentTimeline(IReadOnlyList<Incident> Entries, IReadOnlyList<string> Warnings)
{
    internal const string TunnelRecovered = "公网隧道健康检查已恢复";
    internal const string ConsoleRecovered = "桌面界面已重新初始化";

    public static IncidentTimeline Read(string logDirectory, DateTime from, string? bootLogDirectory = null)
    {
        var entries = new List<Incident>();
        var warnings = new List<string>();
        AddLogFiles(logDirectory, "app*.log", from, false, entries, warnings);
        if (bootLogDirectory is not null && Directory.Exists(bootLogDirectory))
            AddLogFiles(bootLogDirectory, "boot-status*.log", from, true, entries, warnings);

        AddWindowsEvents("System", "(EventID=1074 and Provider[@Name='User32']) or (Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=109 or EventID=41))",
            from, entries, warnings);
        AddWindowsEvents("Application", "(EventID=1000 and Provider[@Name='Application Error']) or (EventID=1026 and Provider[@Name='.NET Runtime'])",
            from, entries, warnings);

        var latest = entries.OrderByDescending(entry => entry.Time).Take(200).ToArray();
        if (entries.Count > latest.Length) warnings.Add("仅显示并导出最近 200 条事件。");
        return new IncidentTimeline(latest, warnings);
    }

    private static void AddLogFiles(string directory, string pattern, DateTime from, bool boot,
        List<Incident> entries, List<string> warnings)
    {
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(pattern).Where(file => file.LastWriteTime >= from))
            {
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (ReadSentinelLine(line, boot) is { } entry && entry.Time >= from) entries.Add(entry);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add(boot ? "部分开机状态服务日志无法读取。" : "部分 Sentinel 日志无法读取。");
        }
    }

    internal static Incident? ReadSentinelLine(string line, bool boot = false)
    {
        if (line.Length < 23 || line[19..22] != " | "
            || !DateTime.TryParseExact(line.AsSpan(0, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time)) return null;
        int separator = line.IndexOf(" | ", 22, StringComparison.Ordinal);
        if (separator < 0) return null;
        string message = line[(separator + 3)..];
        string? detail = message switch
        {
            _ when message.StartsWith("Sentinel started", StringComparison.Ordinal) => "Sentinel 启动",
            _ when message.StartsWith("WebView2 console process failed", StringComparison.Ordinal) => "桌面界面进程异常",
            "WebView2 console recovered" => ConsoleRecovered,
            _ when message.StartsWith("Could not initialize the Sentinel console", StringComparison.Ordinal) => "桌面界面初始化失败",
            _ when message.StartsWith("未处理的", StringComparison.Ordinal) => "Sentinel 出现未处理异常",
            _ when message.StartsWith("RemoteMonitorService detection failed", StringComparison.Ordinal)
                || message.StartsWith("RemoteMonitorService tick failed", StringComparison.Ordinal) => "远控监测异常",
            _ when message.StartsWith("ComputeMonitorService tick failed", StringComparison.Ordinal)
                || message.StartsWith("Compute monitoring sampling failed", StringComparison.Ordinal) => "计算监测异常",
            "Remote monitoring sample expired" => "远控监测数据已过期",
            "Compute monitoring sample expired" => "计算监测数据已过期",
            _ when message.StartsWith("Public tunnel health recovered:", StringComparison.Ordinal) => TunnelRecovered,
            _ when message.StartsWith("Public tunnel health lost:", StringComparison.Ordinal) => "公网隧道健康检查失败",
            "Public tunnel health lost" => "公网隧道健康检查失败",
            _ when message.StartsWith("Public tunnel health verified:", StringComparison.Ordinal) => "公网隧道健康检查通过",
            "Public tunnel health verified" => "公网隧道健康检查通过",
            "Unattended tunnel will retry" when boot => "开机服务将重试公网连接",
            _ when boot && message.StartsWith("Unattended status retry", StringComparison.Ordinal) => "开机状态服务异常，等待重试",
            _ when boot && message.StartsWith("Unattended status stopped", StringComparison.Ordinal) => "开机状态服务异常停止",
            _ when message.StartsWith("Failed to start cloudflared", StringComparison.Ordinal)
                || message.StartsWith("Failed to start ngrok", StringComparison.Ordinal) => "公网隧道启动失败",
            _ => null
        };
        return detail == null ? null : new Incident(time, boot ? "开机状态服务" : "Sentinel", detail);
    }

    private static void AddWindowsEvents(string channel, string match, DateTime from, List<Incident> entries, List<string> warnings)
    {
        var milliseconds = Math.Max(0, (long)(DateTime.Now - from).TotalMilliseconds);
        var query = new EventLogQuery(channel, PathType.LogName,
            $"*[System[({match}) and TimeCreated[timediff(@SystemTime) <= {milliseconds}]]]")
        { ReverseDirection = true };
        try
        {
            using var reader = new EventLogReader(query);
            int matched = 0;
            while (matched < 201 && reader.ReadEvent() is { } record)
            {
                using (record)
                {
                    if (record.TimeCreated is not DateTime time) continue;
                    if (DescribeWindows(record.Id, record.ToXml()) is not { } detail) continue;
                    entries.Add(new Incident(time, $"Windows {record.Id}", detail));
                    matched++;
                }
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or SecurityException)
        {
            warnings.Add($"Windows {channel} 日志无法读取。");
        }
    }

    internal static string? DescribeWindows(int id, string xml)
    {
        if (id == 109) return "Windows 电源管理记录了关机请求，发起方未确认";
        if (id == 41) return "Windows 记录了上次未正常关机";
        XElement[] eventData;
        try { eventData = XDocument.Parse(xml).Descendants().Where(node => node.Name.LocalName == "Data").ToArray(); }
        catch (XmlException) { return null; }
        if (id == 1074)
        {
            var application = eventData.FirstOrDefault(node => (string?)node.Attribute("Name") == "param1")?.Value;
            var executable = Path.GetFileName(application?.Split(" (", 2, StringSplitOptions.None)[0]);
            return !string.IsNullOrEmpty(executable) && executable.Length <= 64
                && executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && executable.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-')
                ? $"Windows 收到关机或重启请求，事件记录进程为 {executable}"
                : "Windows 收到关机或重启请求，发起方未确认";
        }
        return (id is 1000 or 1026) && eventData.Any(node =>
            node.Value.Equals("Sentinel.App.exe", StringComparison.OrdinalIgnoreCase)
            || node.Value.Contains("Application: Sentinel.App.exe", StringComparison.OrdinalIgnoreCase))
            ? "Windows 记录了 Sentinel 应用程序崩溃" : null;
    }

    public string ExportText() => string.Join(Environment.NewLine,
        Warnings.Concat(Entries.Select(entry => $"{entry.Time:yyyy-MM-dd HH:mm:ss}  [{entry.Source}]  {entry.Detail}")));
}
