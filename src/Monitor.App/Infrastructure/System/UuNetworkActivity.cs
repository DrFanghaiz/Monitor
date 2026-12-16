using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using Serilog;

namespace Monitor.App.Infrastructure.System;

internal sealed class UuNetworkActivity : IDisposable
{
    private static readonly Guid NetworkProvider = new("7dd42a49-5329-4832-8dfd-43d979153a88");
    private readonly object _gate = new();
    private readonly Dictionary<int, UuUdpWindow> _targets = new();
    private TraceEventSession? _session;
    private Task? _reader;
    private long _retryAt;
    private bool _unavailable;
    private bool _disposed;

    public bool Observe(int[] pids) => ObserveStatus(pids) == true;

    public bool? ObserveStatus(int[] pids) => ObserveSnapshot(pids).HasTraffic;

    public UuUdpProbeResult ObserveSnapshot(int[] pids, UuFlow? preferred = null)
    {
        if (pids.Length == 0)
        {
            Stop();
            return new UuUdpProbeResult(false, null);
        }

        lock (_gate)
        {
            if (_disposed) return new UuUdpProbeResult(false, null);

            foreach (int pid in _targets.Keys.ToArray())
                if (!pids.Contains(pid)) _targets.Remove(pid);
            foreach (int pid in pids)
                if (!_targets.ContainsKey(pid)) _targets.Add(pid, new UuUdpWindow());

            long now = Stopwatch.GetTimestamp();
            long nowSecond = now / Stopwatch.Frequency;
            EnsureReader(now);
            UuUdpSnapshot? best = null;
            int pairedChannels = 0;
            foreach (var window in _targets.Values)
            {
                var snap = window.Snapshot(nowSecond, preferred);
                pairedChannels += snap.PairedChannels;
                if (best is null || Rank(snap).CompareTo(Rank(best.Value)) > 0) best = snap;
            }
            if (best is { } selected) best = selected with { PairedChannels = pairedChannels };
            if (best is { HasTraffic: true })
                return new UuUdpProbeResult(true, best);
            return new UuUdpProbeResult(_unavailable || _session == null ? null : false, best);

            (bool, bool, bool, long, long) Rank(UuUdpSnapshot s) =>
                (s.HasTraffic, s.Paired && s.Flow == preferred, s.Paired, s.StreakEndSecond, s.LatestTrafficSecond);
        }
    }

    // 调用方持有 _gate；上个读线程完成 ETW 释放后才能启动下一个。
    private void EnsureReader(long now)
    {
        if (_disposed || _reader is { IsCompleted: false } || _targets.Count == 0 || now < _retryAt) return;
        _reader = Task.Factory.StartNew(ReadEvents, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void ReadEvents()
    {
        TraceEventSession? session = null;
        bool retry = false;
        try
        {
            using var current = Process.GetCurrentProcess();
            lock (_gate)
            {
                if (_disposed || _targets.Count == 0) return;
                session = new TraceEventSession($"Sentinel-UU-Network-{current.SessionId}") { BufferSizeMB = 8 };
                _session = session;
                session.EnableProvider(NetworkProvider, TraceEventLevel.Verbose, ulong.MaxValue);
                _unavailable = false;
                session.Source.AllEvents += data => Record(session, data);
            }

            session.Source.Process();
            lock (_gate)
            {
                if (_session == session)
                {
                    retry = true;
                    Log.Warning("UU network tracing stopped unexpectedly");
                }
            }
        }
        catch (Exception ex)
        {
            retry = true;
            Log.Warning(ex, "UU network tracing unavailable");
        }
        finally
        {
            session?.Dispose();
            lock (_gate)
            {
                long now = Stopwatch.GetTimestamp();
                if (_session == session)
                {
                    _session = null;
                    foreach (var window in _targets.Values) window.Clear();
                    if (retry)
                    {
                        _unavailable = true;
                        _retryAt = now + 30 * Stopwatch.Frequency;
                    }
                }
                else if (retry && _session == null)
                {
                    _unavailable = true;
                    _retryAt = now + 30 * Stopwatch.Frequency;
                }

                _reader = null;
                EnsureReader(now);
            }
        }
    }

    private void Record(TraceEventSession session, TraceEvent data)
    {
        int eventId = (int)data.ID;
        if (data.ProviderGuid != NetworkProvider || eventId is not (42 or 43 or 58 or 59)
            || data.Version != 0 || data.EventDataLength < 8)
            return;

        int pid = Marshal.ReadInt32(data.DataStart);
        lock (_gate)
        {
            if (_session == session && _targets.TryGetValue(pid, out var window))
            {
                // ETW 和 Stopwatch 使用同一个性能计数器，按事件产生时间分桶。
#pragma warning disable CS0618
                long eventTicks = data.TimeStampQPC;
#pragma warning restore CS0618
                bool receive = eventId is 43 or 59;
                int portOffset = eventId >= 58 ? 40 : 16;
                if (data.EventDataLength < portOffset + 4) return;
                var destination = (ushort)Marshal.ReadInt16(data.DataStart, portOffset);
                var source = (ushort)Marshal.ReadInt16(data.DataStart, portOffset + 2);
                var flow = new UuFlow(pid, eventId >= 58, receive ? destination : source, receive ? source : destination);
                window.AddEvent(eventTicks, Stopwatch.GetTimestamp(), Marshal.ReadInt32(data.DataStart, 4), receive, flow);
            }
        }
    }

    public void Stop()
    {
        TraceEventSession? session;
        lock (_gate)
        {
            _targets.Clear();
            _unavailable = false;
            session = _session;
            _session = null;
        }
        if (session != null && !session.Stop(noThrow: true))
            Log.Warning("Could not stop the UU network trace session");
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Stop();
    }
}

internal sealed class UuUdpWindow
{
    private const int CompleteSeconds = 5;
    // C 段有超过 2 秒的批量交付。保留上次判定用的两秒，跨一次 3 秒轮询再复核。
    private const int Capacity = CompleteSeconds + UuUdpSnapshot.DeliveryGraceSeconds + 1;
    private sealed class Channel
    {
        public readonly int Number = Interlocked.Increment(ref _nextChannel);
        public readonly UuSecond[] Samples = new UuSecond[Capacity];
        public long? EventTicks, ReceiptTicks;
    }
    private static int _nextChannel;
    private readonly UuSecond[] _samples = new UuSecond[Capacity];
    private readonly Dictionary<UuFlow, Channel> _flows = new();

    public void Clear()
    {
        Array.Clear(_samples);
        _flows.Clear();
    }

    public void Add(long second, int bytes, bool receive = false, UuFlow flow = default)
        => AddEvent(second * Stopwatch.Frequency, second * Stopwatch.Frequency, bytes, receive, flow);

    internal void AddEvent(long eventTicks, long receiptTicks, int bytes, bool receive, UuFlow flow)
    {
        if (eventTicks < 0 || bytes <= 0) return;
        long second = eventTicks / Stopwatch.Frequency;
        Count(_samples);
        if (!_flows.TryGetValue(flow, out var channel))
        {
            if (_flows.Count >= 128) return;
            _flows[flow] = channel = new Channel();
        }
        Count(channel.Samples);
        channel.EventTicks = eventTicks;
        channel.ReceiptTicks = receiptTicks;

        void Count(UuSecond[] buckets)
        {
            ref var sample = ref buckets[second % buckets.Length];
            if (sample.Second > second) return;
            if (sample.Second != second) sample = new UuSecond { Second = second };
            if (receive) { sample.Received += bytes; sample.Receives++; }
            else { sample.Sent += bytes; sample.Sends++; }
        }
    }

    public bool HasTraffic(long currentSecond) => Snapshot(currentSecond).HasTraffic;

    public UuUdpSnapshot Snapshot(long currentSecond, UuFlow? preferred = null)
    {
        // shortcut: calibrated on the server's UU 4.47 UDP samples, revisit with other transports or versions.
        if (currentSecond <= 0)
            return new UuUdpSnapshot(false, currentSecond, -1, -1, -1, 0, "");
        const long threshold = 64 * 1024;
        long oldest = currentSecond > CompleteSeconds ? currentSecond - CompleteSeconds : 0;
        long newest = currentSecond - 1;
        // 进程总量仅作诊断，不能拼接多个端口对的高流量或连续秒。
        (long Start, long End, long Latest, int Count) Burst(UuSecond[] samples)
        {
            long start = -1, end = -1, latest = -1;
            int count = 0, streak = 0;
            for (long at = oldest; at <= newest; at++)
            {
                var bucket = samples[at % Capacity];
                if (bucket.Second != at || bucket.Sent < threshold)
                {
                    streak = 0;
                    continue;
                }
                latest = at;
                count++;
                if (++streak >= 3) (start, end) = (at - streak + 1, at);
            }
            return (start, end, latest, count);
        }

        // 建连窗口不变。只在同一通道内回看，选择最新一对已达标的相邻事件秒。
        UuFlow? dominant = null;
        Channel? selected = null;
        int pairedChannels = 0;
        UuSecond first = default, last = default;
        (bool Preferred, bool High, bool Paired, long End, long Bytes) best = default;
        (long Start, long End, long Latest, int Count) burst = (-1, -1, -1, 0);
        foreach (var (flow, channel) in _flows)
        {
            var samples = channel.Samples;
            long sent = 0;
            bool recent = false;
            foreach (var sample in samples)
            {
                if (sample.Second < currentSecond - Capacity + 1) continue;
                recent = true;
                if (sample.Second >= oldest && sample.Second <= newest) sent += sample.Sent;
            }
            if (!recent) { _flows.Remove(flow); continue; }
            long end = newest;
            bool paired = false;
            for (long at = newest; at >= Math.Max(1, newest - UuUdpSnapshot.DeliveryGraceSeconds - 1); at--)
            {
                if (!At(at).Bidirectional || !At(at - 1).Bidirectional) continue;
                paired = true;
                pairedChannels++;
                end = at;
                break;
            }
            var high = Burst(samples);
            var rank = (flow == preferred && paired && end >= newest - UuUdpSnapshot.DeliveryGraceSeconds,
                high.End >= 0, paired, end, sent);
            if (selected != null && rank.CompareTo(best) <= 0) continue;
            best = rank;
            burst = high;
            dominant = flow;
            selected = channel;
            first = At(end - 1);
            last = At(end);

            UuSecond At(long at)
            {
                if (at < 0) return default;
                var bucket = samples[at % Capacity];
                return bucket.Second == at ? bucket : new UuSecond { Second = at };
            }
        }
        var summary = new List<string>(CompleteSeconds);
        var source = selected?.Samples ?? _samples;
        for (long at = oldest; at <= newest; at++)
        {
            var sample = source[at % Capacity];
            summary.Add($"t-{currentSecond - at}:{(sample.Second == at ? sample.Sent / 1024 : 0)}K");
        }
        var latest = _samples[newest % _samples.Length];
        if (latest.Second != newest) latest = default;
        return new UuUdpSnapshot(
            HasTraffic: burst.End >= 0,
            CurrentSecond: currentSecond,
            StreakStartSecond: burst.Start,
            StreakEndSecond: burst.End,
            LatestTrafficSecond: burst.Latest,
            QualifyingSeconds: burst.Count,
            SampleSummary: string.Join(",", summary))
        {
            Flow = dominant, Sustained = best.Paired && last.Second == newest,
            Channel = selected?.Number, First = first, Last = last, PairedChannels = pairedChannels,
            EventTicks = selected?.EventTicks, ReceiptTicks = selected?.ReceiptTicks,
            SendBytes = latest.Sent, ReceiveBytes = latest.Received,
            SendPackets = latest.Sends, ReceivePackets = latest.Receives
        };
    }
}
