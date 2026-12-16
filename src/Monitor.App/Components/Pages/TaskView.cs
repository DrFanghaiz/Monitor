using Monitor.App.Models;

namespace Monitor.App.Components.Pages;

/// <summary>
/// 计算任务的界面呈现规则：谁在跑、用哪个 IDE、项目名、IDE 配色。
/// 控制台（Dashboard）和历史记录页共用一份，避免两处文案/配色漂移。
/// </summary>
public static class TaskView
{
    /// <summary>归属文案：远程要具体到人/设备，本机要具体到本机用户名。</summary>
    public static string WhoText(string? attribution, string? operatorName, string? localUserName) => attribution switch
    {
        "remote" => "远程 · " + (string.IsNullOrWhiteSpace(operatorName) ? "未绑定" : operatorName!.Trim()),
        "local" => "本机" + (string.IsNullOrWhiteSpace(localUserName) ? "" : " · " + localUserName!.Trim()),
        "unknown" => "归属未确认",
        _ => "无归属"
    };

    /// <summary>责任人：远程优先操作人名，本机优先登录用户名；缺值如实写“未绑定”，不能假装有人。</summary>
    /// <summary>归属短标签，用在任务行里责任人后面。</summary>
    public static string OwnerShort(string? attribution) => attribution switch
    {
        "remote" => "远程",
        "local" => "本机",
        "unknown" => "未确认",
        _ => string.Empty,
    };

    /// <summary>身份识别置信度标签：≥0.8 自动确定，0.4–0.8 待确认，更低只标“自动”。</summary>
    public static string PeerConfidenceTag(double confidence)
        => confidence >= 0.8 ? "（自动确定）"
         : confidence >= 0.4 ? "（待确认）"
         : "（自动）";

    public static string PersonText(string? attribution, string? operatorName, string? localUserName) => attribution switch
    {
        "remote" => string.IsNullOrWhiteSpace(operatorName) ? "未绑定" : operatorName!.Trim(),
        "local" => string.IsNullOrWhiteSpace(localUserName) ? "本机用户" : localUserName!.Trim(),
        "unknown" => "归属未确认",
        _ => "暂无归属"
    };

    /// <summary>责任人后面的归属补充：远程显示来源设备，本机显示“本机”。</summary>
    public static string OwnerMeta(string? attribution, string? peerDeviceName) => attribution switch
    {
        "remote" => "远程" + (string.IsNullOrWhiteSpace(peerDeviceName)
            ? " · <em>设备未识别</em>"
            : " · " + System.Net.WebUtility.HtmlEncode(peerDeviceName!.Trim())),
        "local" => "本机",
        _ => ""
    };

    /// <summary>活动状态只描述采样能证明的事实，不推断完成度或卡死。</summary>
    public static (string Text, string Tone) Status(int processCount, int longestSeconds, double cpuPercent)
    {
        if (processCount <= 0) return ("未检测到进程", "muted");
        if (longestSeconds < 10) return ("刚启动", "accent");
        return cpuPercent > 0 ? ("有 CPU 活动", "success") : ("暂未见 CPU 活动", "muted");
    }

    /// <summary>CPU 占比文案：有活动但四舍五入为 0 时显示 &lt;0.1%，避免“说有活动却写 0%”。</summary>
    public static string CpuText(double cpuPercent)
    {
        if (cpuPercent <= 0) return "0%";
        if (cpuPercent < 0.1) return "<0.1%";
        return cpuPercent.ToString(cpuPercent < 1 ? "F1" : "F0") + "%";
    }

    /// <summary>运行时长：一分钟内用秒，达到 99 小时用天和小时，其余 HH:MM:SS。</summary>
    public static string DurText(int seconds)
    {
        if (seconds < 0) seconds = 0;
        if (seconds < 60) return seconds + "s";
        return Services.TimeFormat.FormatCompactDuration(seconds);
    }

    /// <summary>进程摘要：多进程时点出最忙的那个，单进程时只报名字，不重复合计 CPU。</summary>
    public static string PeakText(List<JobProcessInfo> jobs)
    {
        var list = jobs ?? new List<JobProcessInfo>();
        if (list.Count == 0) return "";
        var top = list.OrderByDescending(x => x.CpuPercent).First();
        if (list.Count == 1) return "1 个进程 · " + System.Net.WebUtility.HtmlEncode(top.Name);
        if (top.CpuPercent <= 0) return "";
        return "CPU 最高：<b>" + System.Net.WebUtility.HtmlEncode(top.Name) + "</b> · " + CpuText(top.CpuPercent);
    }

    public static string WhoDot(string? attribution) => attribution switch
    {
        "remote" => "remote",
        "local" => "local",
        "unknown" => "unknown",
        _ => "none"
    };

    /// <summary>
    /// 真实品牌图标（wwwroot/icons，从本机安装的 IDE 可执行文件里提取）。
    /// 没有内置图标的返回 null，界面退回字母方块，不伪造别家 logo。
    /// </summary>
    public static string? IdeIcon(string? editor) => Ui.EditorIcons.GetPath(editor);

    /// <summary>
    /// 单色图标（如 OpenAI 花瓣）用 CSS mask 上色：图标本身只有黑色/白色两版，
    /// 直接当图片放会与主题同色而看不见，mask 之后可以用 currentColor 跟着主题走。
    /// </summary>
    public static bool IdeIconMasked(string? editor)
        => string.Equals((editor ?? "").Trim(), "Codex", StringComparison.OrdinalIgnoreCase);

    public static string IdeText(string? editor)
        => string.IsNullOrWhiteSpace(editor) ? "未知 IDE" : editor!.Trim();

    public static string ProjectText(string? project)
        => string.IsNullOrWhiteSpace(project) ? "未识别项目" : project!.Trim();

    /// <summary>IDE 图标方块里的字母标记（2 字符，替代真实品牌 logo）。</summary>
    public static string IdeBadge(string? editor) => (editor ?? "").Trim().ToLowerInvariant() switch
    {
        "pycharm" => "PC",
        "intellij idea" => "IJ",
        "goland" => "GO",
        "webstorm" => "WS",
        "clion" => "CL",
        "rider" => "RD",
        "android studio" => "AS",
        "rubymine" => "RM",
        "phpstorm" => "PS",
        "datagrip" => "DG",
        "vs code" => "VS",
        "visual studio" => "VS",
        "cursor" => "CU",
        "antigravity" => "AG",
        "codex" => "CX",
        "windsurf" => "WD",
        "zed" => "ZD",
        "sublime text" => "ST",
        "notepad++" => "N+",
        "vim" => "VI",
        _ => "··"
    };

    /// <summary>图标方块上的字色：亮底配深字，暗底配白字。</summary>
    public static string IdeInk(string? editor)
    {
        var hex = IdeColor(editor).TrimStart('#');
        if (hex.Length != 6) return "#FFFFFF";
        double r = Convert.ToInt32(hex[..2], 16) / 255.0;
        double g = Convert.ToInt32(hex.Substring(2, 2), 16) / 255.0;
        double b = Convert.ToInt32(hex.Substring(4, 2), 16) / 255.0;
        return 0.2126 * r + 0.7152 * g + 0.0722 * b > 0.68 ? "#1D1D1F" : "#FFFFFF";
    }

    /// <summary>IDE 徽标上的小圆点颜色，取自各家品牌色；容器目录等无法识别的给中性色。</summary>
    public static string IdeColor(string? editor) => (editor ?? "").Trim().ToLowerInvariant() switch
    {
        "pycharm" => "#21D789",
        "intellij idea" => "#FE315D",
        "goland" => "#3D9BE9",
        "webstorm" => "#07C3F2",
        "clion" => "#21D789",
        "rider" => "#F74B4B",
        "android studio" => "#3DDC84",
        "rubymine" => "#FF5B5B",
        "phpstorm" => "#B45CFF",
        "datagrip" => "#5B9BD5",
        "vs code" => "#0098FF",
        "cursor" => "#8E8E93",
        "visual studio" => "#B96BE0",
        "sublime text" => "#FF9800",
        "notepad++" => "#90C24A",
        "vim" => "#019733",
        "antigravity" => "#6C63FF",
        "codex" => "#10A37F",
        "windsurf" => "#12B5A6",
        "zed" => "#FFB300",
        _ => "#8E8E93"
    };
}
