using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Monitor.App.Infrastructure.System;

/// <summary>
/// UU 远程的“当前控制端”目录。
///
/// 背景（4.7.14）：UU 被控时，客户端进程的界面能写出「当前有 N 台设备正在控制此电脑」和控制端名，
/// 但界面一旦收进托盘（窗口被隐藏），Qt 的窗口是空白的、UIA 一个子元素都读不到，
/// 于是“控制端是谁”整段丢失。实测发现 UU 客户端会在
///     &lt;安装目录&gt;\GameViewer\config\server\&lt;对端设备ID&gt;.ini
/// 为每个连接过的控制端写一份屏幕参数（[super_screen] width/height），文件 mtime 就是该设备
/// 最后一次连接/断开的时间。2026-10-31 的会话逐一核对：
///   会话 294/296（设备 ATOM-LU-DESKTOP = aeawuq6nwua4ed3h，2560×1440）→ ini mtime 12:32:34
///   会话 297（iPad，2746×1908）→ aeawuujeoqa44anx.ini mtime 12:50:14
///   22:46 起的会话（同一台桌面机再次控制，窗口 2048×1152 = 1.7778）→ 复用 aeawuq6nwua4ed3h.ini
/// 注意最后一条：**UU 不会为老设备重写 ini**，所以“mtime 是不是最近”不能作为判据
/// （4.7.14 第一版就是这么写的，结果桌面机控制时仍然显示「未知设备」）。
/// 可靠判据是**屏幕比例**：被控端采集窗口按控制端屏幕比例铺开，
/// 2560×1440 → 1.7778、2746×1908 → 1.4392、2560×1600 → 1.6，三者互不冲突。
///
/// 因此本类只负责**读取**这些 ini（设备号 + 对端屏幕尺寸），判定交给
/// <see cref="UuPeerFingerprint"/> 做多特征联合评分——单看比例会在两台同分辨率设备之间指错人，
/// 4.7.15 就是这么错的。
/// 已知局限：首次连接的新设备在本次会话结束前可能还没有 ini。只做只读解析，失败一律返回 null。
/// </summary>
public static class UuPeerCatalog
{
    public sealed record UuPeerRecord(string DeviceId, int Width, int Height, DateTime LastWrite, string Label);

    private static readonly string[] FallbackDirs =
    {
        @"D:\UUYC\GameViewer\config\server",
        @"C:\Program Files\UUYC\GameViewer\config\server",
        @"C:\Program Files (x86)\UUYC\GameViewer\config\server",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GameViewer", "config", "server")
    };

    /// <summary>读取 config\server 下所有有效条目（open=0 或没有尺寸的会被跳过）。</summary>
    public static List<UuPeerRecord> ReadAll()
    {
        var result = new List<UuPeerRecord>();
        try
        {
            var dir = FindConfigDir();
            if (dir == null) return result;

            string[] files;
            try { files = Directory.GetFiles(dir, "*.ini"); }
            catch { return result; }

            var now = DateTime.Now;
            foreach (var file in files)
            {
                DateTime mtime;
                try { mtime = File.GetLastWriteTime(file); }
                catch { continue; }
                if (mtime > now.AddMinutes(1)) continue;   // 时钟异常，忽略

                var id = Path.GetFileNameWithoutExtension(file);
                if (string.IsNullOrWhiteSpace(id) || id.StartsWith("plugins_setting_", StringComparison.OrdinalIgnoreCase)) continue;

                var (w, h, open) = ReadScreen(file);
                if (open == 0) continue;                    // open=0：该设备没有启用扩展屏，不代表控制中
                if (w <= 0 || h <= 0) continue;

                result.Add(new UuPeerRecord(id.Trim(), w, h, mtime, Label(w, h)));
            }
        }
        catch
        {
            // 目录不可读等：按“没有信息”处理。
        }
        return result;
    }

    /// <summary>从正在运行的 GameViewer 进程定位 config\server；找不到再看固定候选路径。</summary>
    private static string? FindConfigDir()
    {
        foreach (var name in new[] { "GameViewerServer", "GameViewer" })
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(name); }
            catch { continue; }

            try
            {
                foreach (var p in procs)
                {
                    string? exe = null;
                    try { exe = p.MainModule?.FileName; } catch { }
                    if (string.IsNullOrEmpty(exe)) continue;
                    var binDir = Path.GetDirectoryName(exe);
                    if (string.IsNullOrEmpty(binDir)) continue;
                    var root = Path.GetFullPath(Path.Combine(binDir, ".."));
                    var dir = Path.Combine(root, "config", "server");
                    if (Directory.Exists(dir)) return dir;
                }
            }
            finally
            {
                foreach (var p in procs) { try { p.Dispose(); } catch { } }
            }
        }

        foreach (var d in FallbackDirs)
            if (Directory.Exists(d)) return d;
        return null;
    }

    private static (int Width, int Height, int Open) ReadScreen(string path)
    {
        try
        {
            // 文件很小（通常 < 300 字节），整份读入即可。
            var text = File.ReadAllText(path);
            var w = MatchInt(text, @"^\s*width\s*=\s*(\d+)", RegexOptions.Multiline);
            var h = MatchInt(text, @"^\s*height\s*=\s*(\d+)", RegexOptions.Multiline);
            var open = MatchInt(text, @"^\s*open\s*=\s*(\d+)", RegexOptions.Multiline);
            // 没有 open 字段的老文件按“已启用”处理。
            if (open == 0 && !Regex.IsMatch(text, @"^\s*open\s*=", RegexOptions.Multiline)) open = 1;
            return (w, h, open);
        }
        catch
        {
            return (0, 0, 1);
        }
    }

    private static int MatchInt(string text, string pattern, RegexOptions options)
    {
        var m = Regex.Match(text, pattern, options);
        return m.Success && int.TryParse(m.Groups[1].Value, out var v) ? v : 0;
    }

    /// <summary>
    /// 按对端屏幕参数给出一个“能看懂”的设备描述。已知局限：这是**推断**，不是型号查询结果。
    /// 本机实测的对照：iPad → 2746×1908（宽高比 1.439，10.9/11 英寸 iPad 的 1.439 比例放大）；
    /// 桌面（GBOOKLU 2560×1600、ATOM-LU-DESKTOP 2560×1440）宽高比 1.6/1.78。
    /// </summary>
    private static string Label(int width, int height)
    {
        if (width <= 0 || height <= 0) return "";

        double aspect = (double)width / height;
        if (height <= 2300 && width <= 3300 && aspect is >= 1.30 and <= 1.50)
            return $"iPad（{width}×{height}）";
        if (aspect is >= 1.55 and <= 1.85)
            return $"桌面（{width}×{height}）";
        return $"{width}×{height}";
    }
}