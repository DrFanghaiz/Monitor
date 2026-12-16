using Monitor.App.Models;
using Monitor.App.Repositories;

namespace Monitor.App.Services;

/// <summary>
/// 统计服务：改为只基于“远程会话记录”统计（本地手动计时已移除）。
/// 操作人 = operator_name；未绑定时用“工具·未绑定”归并，便于看出占用分布。
/// </summary>
public class StatisticsService
{
    private readonly IRemoteSessionRepository _repo;

    public StatisticsService(IRemoteSessionRepository repo) => _repo = repo;

    public List<UserStat> GetUserStats(string filterMode = "all")
    {
        var sessions = _repo.GetRemoteSessions(filterMode, "");
        return sessions
            .GroupBy(Key)
            .Select(g => new UserStat
            {
                UserName = g.Key,
                TotalSeconds = g.Sum(Duration),
                LastSeen = g.Max(x => x.StartTime) ?? ""
            })
            .OrderByDescending(x => x.TotalSeconds)
            .ToList();
    }

    private readonly record struct Interval(RemoteSession Session, DateTime Begin, DateTime End);

    private List<Interval> ReadIntervals(int days, DateTime now)
    {
        var from = now.Date.AddDays(1 - Math.Max(1, days));
        var until = now.Date.AddDays(1);
        var rows = _repo.GetStatisticsSessions(from, until);
        var intervals = new List<Interval>(rows.Count);
        foreach (var row in rows)
        {
            var begin = Parse(row.StartTime);
            if (begin == DateTime.MinValue) continue;
            var end = row.IsActive || string.IsNullOrEmpty(row.EndTime) ? now : Parse(row.EndTime);
            if (begin < from) begin = from;
            if (end > until) end = until;
            if (end > begin) intervals.Add(new(row, begin, end));
        }
        return intervals;
    }

    internal sealed record Overview(List<UserStat> Users, List<DailyStat> Daily, List<HourlyStat> Hourly,
        int OperatorCount, int TodayCount);

    internal Overview GetOverview(int days)
    {
        var now = DateTime.Now;
        var intervals = ReadIntervals(days, now);
        return new(Users(intervals), Daily(intervals), Hourly(intervals, now.Date.AddDays(-6)),
            CountOperators(intervals, DateTime.MinValue), CountOperators(intervals, now.Date));
    }

    public List<HourlyStat> GetHourlyStats(int days = 7)
        => Hourly(ReadIntervals(days, DateTime.Now), DateTime.MinValue);

    private static List<HourlyStat> Hourly(List<Interval> intervals, DateTime start)
    {
        var map = new Dictionary<(string Date, int Hour), double>();
        foreach (var (_, begin, end) in intervals)
        {
            var cursor = begin < start ? start : begin;
            while (cursor < end)
            {
                var hourStart = new DateTime(cursor.Year, cursor.Month, cursor.Day, cursor.Hour, 0, 0);
                var next = hourStart.AddHours(1);
                var segEnd = end < next ? end : next;
                var hours = (segEnd - cursor).TotalHours;
                if (hours > 0)
                {
                    var key = (hourStart.ToString("yyyy-MM-dd"), hourStart.Hour);
                    map[key] = map.TryGetValue(key, out var old) ? old + hours : hours;
                }
                cursor = segEnd;
            }
        }

        return map.Select(kv => new HourlyStat
        {
            Date = kv.Key.Date,
            Hour = kv.Key.Hour,
            Hours = Math.Round(kv.Value, 2)
        }).ToList();
    }

    public List<DailyStat> GetDailyStats(int days = 30)
        => Daily(ReadIntervals(days, DateTime.Now));

    private static List<DailyStat> Daily(List<Interval> intervals)
    {
        var map = new Dictionary<string, (double Seconds, HashSet<string> Users)>();
        foreach (var (session, start, end) in intervals)
        {
            var begin = start;
            while (begin < end)
            {
                var segmentEnd = end < begin.Date.AddDays(1) ? end : begin.Date.AddDays(1);
                var key = begin.ToString("yyyy-MM-dd");
                if (!map.TryGetValue(key, out var total))
                    total = (0, new HashSet<string>());
                total.Seconds += (segmentEnd - begin).TotalSeconds;
                total.Users.Add(Key(session));
                map[key] = total;
                begin = segmentEnd;
            }
        }
        return map.OrderBy(kv => kv.Key).Select(kv => new DailyStat
        {
            Date = kv.Key,
            Hours = Math.Round(kv.Value.Seconds / 3600, 2),
            Users = kv.Value.Users.Count
        }).ToList();
    }

    public List<UserStat> GetUserStatsByDays(int days = 30)
        => Users(ReadIntervals(days, DateTime.Now));

    private static List<UserStat> Users(List<Interval> intervals)
    {
        var map = new Dictionary<string, (int Seconds, string LastSeen)>(StringComparer.Ordinal);
        foreach (var (session, begin, end) in intervals)
        {
            var secs = (int)Math.Round((end - begin).TotalSeconds);
            if (secs <= 0) continue;
            var key = Key(session);
            var start = session.StartTime ?? "";
            if (!map.TryGetValue(key, out var existing))
                map[key] = (secs, start);
            else
                map[key] = (existing.Seconds + secs,
                    string.CompareOrdinal(start, existing.LastSeen) > 0 ? start : existing.LastSeen);
        }
        return map.Select(kv => new UserStat
        {
            UserName = kv.Key,
            TotalSeconds = kv.Value.Seconds,
            LastSeen = kv.Value.LastSeen
        }).OrderByDescending(x => x.TotalSeconds).ToList();
    }

    public int CountActiveOperatorsByDays(int days = 30)
        => CountOperators(ReadIntervals(days, DateTime.Now), DateTime.MinValue);

    private static int CountOperators(List<Interval> intervals, DateTime start)
    {
        var operators = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (session, _, end) in intervals)
        {
            if (end <= start || string.IsNullOrWhiteSpace(session.OperatorName)) continue;
            operators.Add(session.OperatorName.Trim());
        }
        return operators.Count;
    }

    public List<UserStat> GetUserDistribution(string filterMode = "all") => GetUserStats(filterMode);

    private static string Key(RemoteSession s)
    {
        if (!string.IsNullOrWhiteSpace(s.OperatorName)) return s.OperatorName!.Trim();
        return string.IsNullOrWhiteSpace(s.RemoteType) ? "未绑定" : s.RemoteType + "·未绑定";
    }

    private static int Duration(RemoteSession s)
    {
        if ((s.IsActive || string.IsNullOrEmpty(s.EndTime)) && DateTime.TryParse(s.StartTime, out var st))
            return Math.Max(0, (int)(DateTime.Now - st).TotalSeconds);
        return Math.Max(0, s.DurationSeconds);
    }

    private static DateTime Parse(string? value)
        => string.IsNullOrEmpty(value) ? DateTime.MinValue : DateTime.TryParse(value, out var d) ? d : DateTime.MinValue;
}
