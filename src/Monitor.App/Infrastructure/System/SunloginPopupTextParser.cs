using System.Text.RegularExpressions;

namespace Monitor.App.Infrastructure.System;

internal static class SunloginPopupTextParser
{
    private const string Connection = @"远程(?:控制|协助|连接|桌面)|桌面(?:控制|观看)|(?:正在|开始|请求|已开始|已)(?:进行)?(?:远程|远控|控制|观看|桌面|操作|连接)|远控|控制端|主控端|对方设备|会话已连接|连接成功|连接请求|已连接到|remote\s+(?:control|connection|desktop)|\bcontroller\b";
    private const string Brand = @"向日葵|sunlogin|awesun";
    private static readonly Regex CjkSpacing = new(@"(?<=\p{IsCJKUnifiedIdeographs})\s+(?=\p{IsCJKUnifiedIdeographs})");
    private static readonly Regex HyphenSpacing = new(@"(?<=[A-Za-z0-9])\s*-\s*(?=[A-Za-z0-9])");
    private static readonly Regex Context = new(Connection, RegexOptions.IgnoreCase);
    private static readonly Regex Disconnected = new(@"(?:远程|会话).*(?:已断开|已结束|连接失败)|remote.*\b(?:disconnected|ended|failed)\b",
        RegexOptions.IgnoreCase);
    private static readonly Regex Boilerplate = new($@"{Brand}|{Connection}|断开|拒绝|允许|接受|已连接|正在连接|设备名称|本机|通知|确定|取消|关闭|详情|设置|贝锐|桌面控制|桌面观看|远程桌面|远控|锁定|黑屏|聊天|结束控制|安全提示|您的电脑|此电脑|知道了|不再提示|主控端|对方设备|观看|文件传输|摄像头|\b(?:disconnect|connected|accept|reject|notification)\b", RegexOptions.IgnoreCase);
    private static readonly Regex[] Inline =
    [
        new(@"^(?:来自|收到来自)\s*(?<name>.+?)\s*的\s*(?:远程|远控|桌面|控制)"),
        new(@"(?:控制端(?:设备)?|主控端|对方设备|设备名称|来自|controller)\s*[:：]\s*(?<name>.+)$", RegexOptions.IgnoreCase),
        new(@"^(?<name>.+?)\s*(?:正在|开始|请求|已开始|已)\s*(?:进行)?(?:远程(?:控制|协助|连接|桌面)?|远控|桌面(?:控制|观看)|控制|观看|连接)"),
    ];

    public static string? TryExtractDeviceName(IReadOnlyList<string> lines, bool requireSunloginContext)
    {
        var normalized = lines.Select(line => HyphenSpacing.Replace(CjkSpacing.Replace(line.Trim(), ""), "-")).ToArray();
        if (normalized.Any(Disconnected.IsMatch)) return null;
        bool hasContext = normalized.Any(Context.IsMatch);
        if (!hasContext)
        {
            if (requireSunloginContext) return null;
            var cleanLines = normalized.Select(CleanName).Where(name => name != null)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            return cleanLines.Length == 1 ? cleanLines[0] : null;
        }

        var inline = normalized.SelectMany(line => Inline.Select(pattern => pattern.Match(line)))
            .Where(match => match.Success).Select(match => CleanName(match.Groups["name"].Value))
            .Where(name => name != null).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (inline.Length > 0) return inline.Length == 1 ? inline[0] : null;

        // When OCR splits the toast into separate lines, only consider a name next
        // to its connection status. A screenshot can contain unrelated desktop text.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < normalized.Length; i++)
        {
            if (Context.IsMatch(normalized[i]) && CleanName(normalized[i - 1]) is { } above) names.Add(above);
            if (Context.IsMatch(normalized[i - 1]) && CleanName(normalized[i]) is { } below) names.Add(below);
        }
        return names.Count == 1 ? names.First() : null;
    }

    private static string? CleanName(string value)
    {
        var name = Regex.Replace(value.Trim().Trim('“', '”', '"', '「', '」').Trim(), @"\s+", " ");
        if (name.Length is < 2 or > 80 || Boilerplate.IsMatch(name)
            || name.Count(char.IsLetterOrDigit) < 2 || !name.Any(char.IsLetter)
            || name.Any(c => !char.IsLetterOrDigit(c) && c is not (' ' or '-' or '_' or '.' or '\'' or '(' or ')' or '（' or '）')))
            return null;
        return name;
    }
}
