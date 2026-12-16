using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Monitor.App.Infrastructure.Config;

namespace Monitor.App.Infrastructure.System;

/// <summary>
/// UU 远程控制端的“多特征联合指纹”。
///
/// 背景：单一特征都不足以唯一确定控制端——
///   * config\server\&lt;设备ID&gt;.ini 有对端屏幕尺寸，但两台 2560×1440 的机器比例完全一样；
///   * 会话窗口只是对端屏幕乘上一个缩放系数（实测 2560×1440 → 2048×1152，系数 0.8）；
///   * 客户端界面能给出名字，但 UU 收进托盘后界面被销毁，读不到。
///
/// 做法：把每个候选设备在本地留下的**全部**特征合起来打分，只有“明显领先”才认：
///   1. 该设备历史上被观测到过的会话窗口尺寸（最高权重，下次同一台机器连入几乎必然命中）；
///   2. 会话窗口尺寸 = 对端屏幕尺寸 × 一个“干净”缩放系数（分母 ≤ 12，如 4/5）；
///   3. 该设备是否在 security.ini 里留有 connection_seen（说明确实连入过）；
///   4. 是否已有已知设备名（账号设备名 / 界面读到过的名字）；
///   5. 宽高比的近似程度（仅作兜底，权重最低）。
///
/// 只有“最高分 ≥ 阈值且领先第二名足够多”才返回设备号；否则返回 null，
/// 让上层显示“待确认”，等会话结束用 ini 的 mtime 回填真正的设备号。
/// 全部只读 + 一个本地几何缓存，失败一律降级为“没有信息”。
/// </summary>
public static class UuPeerFingerprint
{
    public sealed record Profile(
        string DeviceId,
        int ScreenWidth,
        int ScreenHeight,
        int FrameRate,
        bool SeenBefore,
        string? KnownName,
        List<(int Width, int Height)> Observed);

    public sealed record Score(string DeviceId, double Value, string Why);

    public sealed record Match(string DeviceId, string? Name, double Confidence, string Reason, IReadOnlyList<Score> Tops);

    private const double MinTopScore = 40;
    private const double MinLead = 15;

    /// <summary>
    /// UU 实际使用的画质档位（窗口 = 对端屏幕 × 该系数）。用固定档位比“任意分母 ≤12”稳得多：
    /// 后者会让 2194×1234 这类窗口尺寸凑出 7/8 的假匹配。
    /// </summary>
    private static readonly (int Num, int Den)[] ScaleLadder =
    {
        (1, 1), (9, 10), (4, 5), (3, 4), (2, 3), (3, 5), (1, 2)
    };

    /// <summary>识别当前会话的控制端。会话窗口尺寸来自 GameViewerPrivateWindowClass。</summary>
    public static Match? Identify(int sessionWidth, int sessionHeight)
    {
        if (sessionWidth <= 0 || sessionHeight <= 0) return null;

        var profiles = ReadProfiles();
        if (profiles.Count == 0) return null;

        var scores = new List<Score>(profiles.Count);
        foreach (var p in profiles)
        {
            var (value, why) = ScoreOf(p, sessionWidth, sessionHeight);
            if (value > 0) scores.Add(new Score(p.DeviceId, value, why));
        }
        if (scores.Count == 0) return null;

        scores.Sort((a, b) => b.Value.CompareTo(a.Value));
        var best = scores[0];
        var second = scores.Count > 1 ? scores[1].Value : 0;

        if (best.Value < MinTopScore) return null;
        if (best.Value - second < MinLead) return null;   // 撞车：宁可“待确认”，不要指错人

        var profile = profiles.First(p => p.DeviceId == best.DeviceId);
        var confidence = Math.Min(0.99, best.Value / 120.0);
        return new Match(profile.DeviceId, profile.KnownName, confidence, best.Why, scores.Take(3).ToList());
    }

    /// <summary>诊断用：返回所有候选的得分明细（不参与筛选）。</summary>
    public static IReadOnlyList<Score> Explain(int sessionWidth, int sessionHeight)
    {
        var scores = new List<Score>();
        foreach (var p in ReadProfiles())
        {
            var (value, why) = ScoreOf(p, sessionWidth, sessionHeight);
            if (value > 0) scores.Add(new Score(p.DeviceId, value, why));
        }
        scores.Sort((a, b) => b.Value.CompareTo(a.Value));
        return scores;
    }

    /// <summary>记住“这台设备的会话窗口是多大”，用于下次直接命中。</summary>
    public static void RememberSession(string? deviceId, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || width <= 0 || height <= 0) return;
        var id = deviceId!.Trim();
        try
        {
            var store = LoadGeometry();
            if (!store.TryGetValue(id, out var list))
            {
                list = new List<int[]>();
                store[id] = list;
            }
            if (list.Any(x => x.Length == 2 && x[0] == width && x[1] == height)) return;
            list.Insert(0, new[] { width, height });
            while (list.Count > 6) list.RemoveAt(list.Count - 1);
            SaveGeometry(store);
        }
        catch
        {
            // 缓存失败不影响本次识别。
        }
    }

    private static (double Value, string Why) ScoreOf(Profile p, int w, int h)
    {
        // 1) 历史观测：同一台机器连入时窗口尺寸高度稳定。
        if (p.Observed.Any(o => o.Width == w && o.Height == h))
            return (100, $"历史会话尺寸 {w}×{h}");

        double value = 0;
        var reasons = new List<string>();

        // 2) 窗口 = 屏幕 × 干净缩放系数（同时校验宽和高，比单纯比例严格得多）。
        if (p.ScreenWidth > 0 && p.ScreenHeight > 0)
        {
            var fit = ScaleFit(p.ScreenWidth, p.ScreenHeight, w, h);
            if (fit is > 0)
            {
                value += 40 + fit.Value * 10;
                reasons.Add($"屏幕 {p.ScreenWidth}×{p.ScreenHeight} × {FormatScale(p.ScreenWidth, p.ScreenHeight, w, h)}");
            }
            else
            {
                var aspectDelta = Math.Abs((double)p.ScreenWidth / p.ScreenHeight - (double)w / h);
                if (aspectDelta <= 0.005)
                {
                    value += 8;
                    reasons.Add("比例吻合");
                }
                // 屏幕尺寸存在但对不上缩放：说明多半不是这台，给负分压掉。
                else if (p.Observed.Count > 0)
                {
                    value -= 10;
                }
            }
        }

        // 3) security.ini 里留有“首次连入”记录，说明这台确实控制过本机。
        if (p.SeenBefore)
        {
            value += 4;
            reasons.Add("曾连入");
        }

        // 4) 已知道设备名（账号设备名或界面读到过的名字）。
        if (!string.IsNullOrWhiteSpace(p.KnownName))
        {
            value += 3;
            reasons.Add($"已知名称 {p.KnownName}");
        }

        return value > 0 ? (value, string.Join(" · ", reasons)) : (0, "");
    }

    /// <summary>
    /// 判断会话窗口是否等于“屏幕 × 档位系数”。返回 1（精确）/0.5（差 ≤1 像素）/null（不匹配）。
    /// </summary>
    private static double? ScaleFit(int sw, int sh, int w, int h)
    {
        double sx = (double)w / sw;
        double sy = (double)h / sh;
        if (sx is < 0.4 or > 1.02) return null;
        if (Math.Abs(sx - sy) > 0.004) return null;

        foreach (var (num, den) in ScaleLadder)
        {
            var s = (double)num / den;
            var dw = Math.Abs(sw * s - w);
            var dh = Math.Abs(sh * s - h);
            if (dw <= 0.51 && dh <= 0.51) return 1;
            if (dw <= 1.51 && dh <= 1.51) return 0.5;
        }
        return null;
    }

    private static string FormatScale(int sw, int sh, int w, int h)
    {
        double sx = (double)w / sw;
        foreach (var (num, den) in ScaleLadder)
        {
            var s = (double)num / den;
            if (Math.Abs(sw * s - w) <= 1.51 && Math.Abs(sh * s - h) <= 1.51)
                return $"{num}/{den}";
        }
        return sx.ToString("0.###", CultureInfo.InvariantCulture);
    }

    /// <summary>合并本地所有能提供设备特征的来源。</summary>
    private static List<Profile> ReadProfiles()
    {
        var map = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase);

        Profile Get(string id)
        {
            if (!map.TryGetValue(id, out var p))
            {
                p = new Profile(id, 0, 0, 0, false, null, new List<(int, int)>());
                map[id] = p;
            }
            return p;
        }

        // 1) config\server\<设备ID>.ini：[super_screen] width/height
        foreach (var rec in UuPeerCatalog.ReadAll())
        {
            var p = Get(rec.DeviceId);
            if (p.ScreenWidth <= 0)
                map[rec.DeviceId] = p with { ScreenWidth = rec.Width, ScreenHeight = rec.Height };
        }

        // 2) %LOCALAPPDATA%\GameViewer\setting_*.ini：按设备号分节，sr/sb 是对端屏幕右/下边界。
        //    注意：sr/sb 并不可靠（实测 GBOOKLU 的 sr/sb = 2193/1233，而它真实屏幕是 2560×1600），
        //    只在没有 server ini 时才拿来兜底。
        foreach (var (id, sr, sb, fr) in ReadSettingIni())
        {
            var p = Get(id);
            var updated = p;
            if (updated.ScreenWidth <= 0 && sr > 0 && sb > 0)
                updated = updated with { ScreenWidth = sr + 1, ScreenHeight = sb + 1 };
            if (fr > 0) updated = updated with { FrameRate = fr };
            map[id] = updated;
        }

        // 3) security.ini：connection_seen 说明该设备连入过
        foreach (var id in ReadSecurityIni())
            map[id] = Get(id) with { SeenBefore = true };

        // 4) 已知名字 + 5) 历史观测尺寸
        var geometry = LoadGeometry();
        foreach (var id in map.Keys.ToList())
        {
            var p = map[id];
            var name = UuPeerNameCache.TryGet(id);
            var observed = new List<(int, int)>();
            if (geometry.TryGetValue(id, out var arr))
                foreach (var a in arr)
                    if (a.Length == 2 && a[0] > 0 && a[1] > 0) observed.Add((a[0], a[1]));

            map[id] = p with { KnownName = name, Observed = observed };
        }

        // 只有几何缓存的设备（server ini 被清掉过）也算候选。
        foreach (var id in geometry.Keys)
            if (!map.ContainsKey(id))
            {
                var observed = geometry[id]
                    .Where(a => a.Length == 2 && a[0] > 0 && a[1] > 0)
                    .Select(a => (a[0], a[1])).ToList();
                map[id] = new Profile(id, 0, 0, 0, false, UuPeerNameCache.TryGet(id), observed);
            }

        return map.Values.Where(p => p.ScreenWidth > 0 || p.Observed.Count > 0).ToList();
    }

    private static IEnumerable<(string Id, int Sr, int Sb, int FrameRate)> ReadSettingIni()
    {
        var result = new List<(string, int, int, int)>();
        string[] candidates;
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameViewer");
            if (!Directory.Exists(dir)) return result;
            candidates = Directory.GetFiles(dir, "setting_*.ini");
        }
        catch
        {
            return result;
        }

        foreach (var file in candidates)
        {
            foreach (var (section, values) in ReadIni(file))
            {
                if (section.Length < 8 || !section.StartsWith("aeaw", StringComparison.OrdinalIgnoreCase)) continue;
                var sr = values.TryGetValue("sr", out var s) ? ParseInt(s) : 0;
                var sb = values.TryGetValue("sb", out var b) ? ParseInt(b) : 0;
                var fr = values.TryGetValue("frame_rate", out var f) ? ParseInt(f) : 0;
                if (sr <= 0 && sb <= 0 && fr <= 0) continue;
                result.Add((section, sr, sb, fr));
            }
        }
        return result;
    }

    private static IEnumerable<string> ReadSecurityIni()
    {
        var ids = new List<string>();
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GameViewer", "security.ini");
            if (!File.Exists(path)) return ids;

            foreach (var (section, values) in ReadIni(path))
            {
                const string prefix = "privacy_screen_not_set_prompt_";
                if (section.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var id = section[prefix.Length..].Trim();
                    if (id.Length >= 8) ids.Add(id);
                    continue;
                }
                // 有的版本直接把设备号做节名
                if (section.StartsWith("aeaw", StringComparison.OrdinalIgnoreCase) && section.Length >= 12)
                    ids.Add(section);
                _ = values;
            }
        }
        catch
        {
            // 忽略
        }
        return ids;
    }

    /// <summary>极简 INI 解析：只认 [节] 与 key=value，忽略注释。</summary>
    private static List<(string Section, Dictionary<string, string> Values)> ReadIni(string path)
    {
        var result = new List<(string, Dictionary<string, string>)>();
        try
        {
            var section = "";
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    if (section.Length > 0) result.Add((section, values));
                    section = line[1..^1].Trim();
                    values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    continue;
                }
                if (line.StartsWith(';') || line.StartsWith('#')) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
            if (section.Length > 0) result.Add((section, values));
        }
        catch
        {
            // 忽略
        }
        return result;
    }

    private static int ParseInt(string? s) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static string GeometryPath => Path.Combine(AppPaths.DataDirectory, "uu_peer_geometry.json");

    private static Dictionary<string, List<int[]>> LoadGeometry()
    {
        var result = new Dictionary<string, List<int[]>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(GeometryPath)) return result;
            var parsed = JsonSerializer.Deserialize<Dictionary<string, List<int[]>>>(File.ReadAllText(GeometryPath));
            if (parsed == null) return result;
            foreach (var kv in parsed)
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    result[kv.Key.Trim()] = kv.Value;
        }
        catch
        {
            // 损坏按空处理
        }
        return result;
    }

    private static void SaveGeometry(Dictionary<string, List<int[]>> store)
    {
        try
        {
            AppPaths.EnsureDataDirectory();
            File.WriteAllText(GeometryPath,
                JsonSerializer.Serialize(store, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 忽略
        }
    }
}