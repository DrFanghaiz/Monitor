using Dapper;
using Monitor.App.Infrastructure.Database;
using Monitor.App.Models;

namespace Monitor.App.Services;

/// <summary>记录已观察到的计算进程；远控时间重叠仅产生待确认的候选人。</summary>
public sealed class ComputeProcessTracker
{
    private readonly DbConnectionFactory _factory;
    private readonly object _lock = new();
    private Dictionary<(int Pid, long Start), ProcessRecord> _active = new();
    private DateTime? _previousObservationUtc;
    private RemoteObservation? _previousRemote;
    private DateTime _lastPersistedUtc;
    private bool _initialized;

    private sealed record ProcessRecord
    {
        public int Pid { get; init; }
        public long Start { get; init; }
        public string Name { get; init; } = "";
        public string StartTime { get; init; } = "";
        public string FirstSeen { get; init; } = "";
        public string LastSeen { get; init; } = "";
        public string? Candidate { get; init; }
        public int? RemoteSessionId { get; init; }
        public string? Tool { get; init; }
        public string? CandidateFrom { get; init; }
        public string? CandidateTo { get; init; }
        public string? Confirmed { get; init; }
    }

    private sealed record RemoteObservation(int SessionId, string Name, string Tool);

    public ComputeProcessTracker(DbConnectionFactory factory) => _factory = factory;

    public void Observe(List<JobProcessInfo> jobs, DateTime observedUtc, RemoteControlStatus remote)
    {
        lock (_lock)
        {
            var currentRemote = remote.IsRemote && remote.Status == "occupied" && !remote.Conflict
                && remote.ActiveToolCount == 1 && remote.ActiveSessionId.HasValue
                && !string.IsNullOrWhiteSpace(remote.OperatorName) && !string.IsNullOrWhiteSpace(remote.RemoteType)
                ? new RemoteObservation(remote.ActiveSessionId.Value, remote.OperatorName.Trim(), remote.RemoteType)
                : null;
            var now = observedUtc.ToUniversalTime().ToString("O");
            var keys = jobs.Where(p => p.StartTimeUtcTicks.HasValue)
                .Select(p => (p.Pid, p.StartTimeUtcTicks!.Value)).ToHashSet();
            var membershipChanged = !_initialized || keys.Count != _active.Count || keys.Any(k => !_active.ContainsKey(k));
            var persist = membershipChanged || (_active.Count > 0 && (observedUtc - _lastPersistedUtc).TotalSeconds >= 20);
            var next = new Dictionary<(int, long), ProcessRecord>();

            if (persist)
            {
                using var db = _factory.CreateConnection();
                using var tx = db.BeginTransaction();
                if (!_initialized)
                    db.Execute("UPDATE compute_processes SET is_observed=0 WHERE is_observed=1", transaction: tx);

                foreach (var p in jobs.Where(p => p.StartTimeUtcTicks.HasValue))
                {
                    var key = (Pid: p.Pid, Start: p.StartTimeUtcTicks!.Value);
                    if (!_active.TryGetValue(key, out var record))
                    {
                        record = db.QuerySingleOrDefault<ProcessRecord>(@"SELECT pid AS Pid, start_utc_ticks AS Start,
                            process_name AS Name, start_time AS StartTime, first_seen_at AS FirstSeen,
                            last_seen_at AS LastSeen, candidate_name AS Candidate,
                            candidate_remote_session_id AS RemoteSessionId, candidate_tool AS Tool,
                            candidate_observed_from AS CandidateFrom, candidate_observed_to AS CandidateTo, confirmed_name AS Confirmed
                            FROM compute_processes WHERE pid=@Pid AND start_utc_ticks=@Start", new { key.Pid, key.Start }, tx);
                        if (record == null)
                        {
                            var start = new DateTime(key.Start, DateTimeKind.Utc);
                            var candidate = _previousObservationUtc.HasValue && start > _previousObservationUtc.Value
                                && start <= observedUtc && currentRemote != null && currentRemote == _previousRemote
                                ? currentRemote : null;
                            record = new ProcessRecord { Pid = p.Pid, Start = key.Start, Name = p.Name,
                                StartTime = p.StartTime ?? "", FirstSeen = now, LastSeen = now,
                                Candidate = candidate?.Name, RemoteSessionId = candidate?.SessionId, Tool = candidate?.Tool,
                                CandidateFrom = candidate != null ? _previousObservationUtc!.Value.ToString("O") : null,
                                CandidateTo = candidate != null ? now : null };
                            db.Execute(@"INSERT INTO compute_processes(pid, start_utc_ticks, process_name, start_time,
                                first_seen_at, last_seen_at, is_observed, candidate_name, candidate_remote_session_id,
                                candidate_tool, candidate_observed_from, candidate_observed_to)
                                VALUES(@Pid,@Start,@Name,@StartTime,@FirstSeen,@LastSeen,1,@Candidate,@RemoteSessionId,
                                @Tool,@CandidateFrom,@CandidateTo)", record, tx);
                        }
                    }
                    record = record with { LastSeen = now };
                    db.Execute(@"UPDATE compute_processes SET last_seen_at=@LastSeen, is_observed=1
                        WHERE pid=@Pid AND start_utc_ticks=@Start", record, tx);
                    next[key] = record;
                }
                foreach (var (key, record) in _active)
                    if (!keys.Contains(key))
                        db.Execute(@"UPDATE compute_processes SET last_seen_at=@LastSeen, is_observed=0
                            WHERE pid=@Pid AND start_utc_ticks=@Start", record, tx);
                tx.Commit();
                _initialized = true;
                _lastPersistedUtc = observedUtc;
            }
            else
            {
                foreach (var (key, record) in _active) next[key] = record with { LastSeen = now };
            }

            _active = next;
            _previousObservationUtc = observedUtc;
            _previousRemote = currentRemote;
            ApplyOwners(jobs);
        }
    }

    public void ApplyOwners(List<JobProcessInfo> jobs)
    {
        lock (_lock)
        {
            foreach (var p in jobs)
            {
                p.OwnerName = null;
                p.OwnerStatus = "unknown";
                if (!p.StartTimeUtcTicks.HasValue || !_active.TryGetValue((p.Pid, p.StartTimeUtcTicks.Value), out var row)) continue;
                if (!string.IsNullOrWhiteSpace(row.Confirmed)) { p.OwnerName = row.Confirmed; p.OwnerStatus = "confirmed"; }
                else if (!string.IsNullOrWhiteSpace(row.Candidate)) { p.OwnerName = row.Candidate; p.OwnerStatus = "candidate"; }
            }
        }
    }

    /// <summary>空名称清除归属；只允许修改仍被观察到且启动时间一致的进程。</summary>
    public bool TrySetOwner(int pid, long startTicks, string? name, out string error)
    {
        lock (_lock)
        {
            if (!_active.TryGetValue((pid, startTicks), out var row)) { error = "该进程已不在当前列表，请刷新后重试"; return false; }
            var trimmed = name?.Trim();
            if (trimmed?.Length > 40) { error = "姓名不能超过 40 个字符"; return false; }
            var clear = string.IsNullOrEmpty(trimmed);
            var updated = row with { Confirmed = clear ? null : trimmed,
                Candidate = clear ? null : row.Candidate, RemoteSessionId = clear ? null : row.RemoteSessionId,
                Tool = clear ? null : row.Tool, CandidateFrom = clear ? null : row.CandidateFrom,
                CandidateTo = clear ? null : row.CandidateTo };
            using var db = _factory.CreateConnection();
            var count = db.Execute(@"UPDATE compute_processes SET confirmed_name=@Confirmed, candidate_name=@Candidate,
                candidate_remote_session_id=@RemoteSessionId, candidate_tool=@Tool,
                candidate_observed_from=@CandidateFrom, candidate_observed_to=@CandidateTo
                WHERE pid=@Pid AND start_utc_ticks=@Start AND is_observed=1", updated);
            if (count != 1) { error = "该进程已不在当前列表，请刷新后重试"; return false; }
            _active[(pid, startTicks)] = updated;
            error = "";
            return true;
        }
    }
}
