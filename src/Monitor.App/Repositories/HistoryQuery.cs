using Dapper;
using Microsoft.Data.Sqlite;

using Monitor.App.Models;

namespace Monitor.App.Repositories;

internal static class HistoryQuery
{
    public static HistoryPage<T> Read<T>(SqliteConnection db, string select, string searchCondition,
        string range, string search, int pageIndex, int pageSize)
    {
        var parameters = new DynamicParameters();
        var query = select + Filter(db, parameters, range, search, searchCondition);
        using var snapshot = db.BeginTransaction(deferred: true);
        var total = db.ExecuteScalar<int>("SELECT COUNT(*) FROM (" + query + ")", parameters, snapshot);
        var index = Math.Clamp(pageIndex, 0, Math.Max(0, (total - 1) / pageSize));
        parameters.Add("Limit", pageSize);
        parameters.Add("Offset", index * pageSize);
        var items = db.Query<T>(query + " ORDER BY datetime(start_time) DESC, id DESC LIMIT @Limit OFFSET @Offset",
            parameters, snapshot).AsList();
        snapshot.Commit();
        return new HistoryPage<T>(items, total, index);
    }

    private static string Filter(SqliteConnection db, DynamicParameters parameters, string range,
        string search, string searchCondition)
    {
        var today = DateTime.Today;
        var dates = range switch
        {
            "week" => (today.AddDays(-6), today.AddDays(1)),
            "today" => (today, today.AddDays(1)),
            "this month" => (today.AddDays(1 - today.Day), today.AddDays(1 - today.Day).AddMonths(1)),
            _ => ((DateTime?)null, (DateTime?)null)
        };
        var where = new List<string>();
        if (dates.Item1 is { } from && dates.Item2 is { } until)
        {
            where.Add("start_time >= @From AND start_time < @Until");
            parameters.Add("From", from.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            parameters.Add("Until", until.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            // 汉字和 ASCII 非字母没有大小写差异，直接用 SQLite 的字面子串匹配，避免逐字段回调 .NET。
            if (term.All(c => c is >= '\u4e00' and <= '\u9fff' || (char.IsAscii(c) && !char.IsAsciiLetter(c))))
                searchCondition = searchCondition.Replace("history_contains(", "instr(");
            else
                db.CreateFunction<string?, string, bool>("history_contains",
                    (value, keyword) => value?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true,
                    isDeterministic: true);
            where.Add("(" + searchCondition + ")");
            parameters.Add("Search", term);
            parameters.Add("LocalUser", Environment.UserName);
        }
        return where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);
    }

    internal enum Kind { All, Remote, Compute }

    internal sealed record Entry(RemoteSession? Remote, ComputeSession? Compute)
    {
        public int Id => Remote?.Id ?? Compute!.Id;
        public string Start => Remote?.StartTime ?? Compute!.StartTime;
        public string? End => Remote is not null ? Remote.EndTime : Compute!.EndTime;
        public (bool IsRemote, int Id) Key => (Remote is not null, Id);
    }

    // 先在同一读事务中合并两张表的键，再按页取详情。各自分页后再排序会遗漏或错放跨页记录。
    internal sealed record TimelinePage(List<Entry> Items, int TotalCount, int PageIndex, int RemoteCount);

    internal static TimelinePage Timeline(SqliteConnection db, Kind kind, string range, string search,
        int pageIndex, int pageSize, int? focusRemoteId = null)
    {
        var parameters = new DynamicParameters();
        var remoteKeys = kind == Kind.Compute ? null : "SELECT 1 AS remote, id, start_time FROM remote_sessions"
            + Filter(db, parameters, range, search, RemoteSessionRepository.HistorySearch);
        var computeKeys = kind == Kind.Remote ? null : "SELECT 0 AS remote, id, start_time FROM compute_sessions"
            + Filter(db, parameters, range, search, ComputeSessionRepository.HistorySearch);
        using var snapshot = db.BeginTransaction(deferred: true);

        // 分表计数，避免为未筛选的总数遍历整个联合结果。定位时只计入排在目标之前的键。
        int Count(string? keys, string condition = "") => keys == null ? 0 :
            db.ExecuteScalar<int>($"SELECT COUNT(*) FROM ({keys}){condition}", parameters, snapshot);
        var remoteCount = Count(remoteKeys);
        var computeCount = Count(computeKeys);
        var total = remoteCount + computeCount;
        if (total == 0) return new TimelinePage([], 0, 0, 0);
        if (remoteCount > 0 && focusRemoteId is { } target)
        {
            parameters.Add("Target", target);
            var start = db.ExecuteScalar<string?>($"SELECT start_time FROM ({remoteKeys}) WHERE id = @Target",
                parameters, snapshot);
            if (start != null)
            {
                // 同一秒且 ID 相同，远控在计算之前，故两张表都用严格大于。
                parameters.Add("Start", start);
                const string before = " WHERE (start_time, id) > (@Start, @Target)";
                pageIndex = (Count(remoteKeys, before) + Count(computeKeys, before)) / pageSize;
            }
        }
        // ORDER BY 直接作用于 UNION ALL，让 SQLite 按两个 start_time 索引归并，避免外层全量排序。
        var source = remoteCount == 0 ? computeKeys : computeCount == 0 ? remoteKeys : $"{remoteKeys} UNION ALL {computeKeys}";
        const string order = "ORDER BY start_time DESC, id DESC, remote DESC";
        var index = Math.Clamp(pageIndex, 0, Math.Max(0, (total - 1) / pageSize));
        parameters.Add("Limit", pageSize);
        parameters.Add("Offset", index * pageSize);
        var keys = db.Query<(bool Remote, int Id)>($"{source} {order} LIMIT @Limit OFFSET @Offset",
            parameters, snapshot).AsList();
        var remoteIds = keys.Where(k => k.Remote).Select(k => k.Id).ToArray();
        var computeIds = keys.Where(k => !k.Remote).Select(k => k.Id).ToArray();
        Dictionary<int, RemoteSession> remote = remoteIds.Length == 0 ? [] :
            db.Query<RemoteSession>(RemoteSessionRepository.SelectColumns + " WHERE id IN @Ids",
                new { Ids = remoteIds }, snapshot).ToDictionary(r => r.Id);
        Dictionary<int, ComputeSession> compute = computeIds.Length == 0 ? [] :
            db.Query<ComputeSession>(ComputeSessionRepository.SelectColumns + " WHERE id IN @Ids",
                new { Ids = computeIds }, snapshot).ToDictionary(c => c.Id);
        var items = keys.Select(k => k.Remote
            ? new Entry(remote[k.Id], null) : new Entry(null, compute[k.Id])).ToList();
        snapshot.Commit();
        return new TimelinePage(items, total, index, remoteCount);
    }
}
