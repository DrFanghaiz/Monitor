namespace Monitor.App.Infrastructure.System;

internal readonly record struct UuUdpSnapshot(
    bool HasTraffic,
    long CurrentSecond,
    long StreakStartSecond,
    long StreakEndSecond,
    long LatestTrafficSecond,
    int QualifyingSeconds,
    string SampleSummary)
{
    internal const int DeliveryGraceSeconds = 3;
    internal int PairedChannels { get; init; }
    internal UuFlow? Flow { get; init; }
    internal bool Sustained { get; init; }
    internal long SendBytes { get; init; }
    internal long ReceiveBytes { get; init; }
    internal int SendPackets { get; init; }
    internal int ReceivePackets { get; init; }
    internal int? Channel { get; init; }
    internal UuSecond First { get; init; }
    internal UuSecond Last { get; init; }
    internal long? EventTicks { get; init; }
    internal long? ReceiptTicks { get; init; }
    internal bool Paired => First.Bidirectional && Last.Bidirectional;
    internal string Evidence => Paired ? (Sustained ? "current-pair" : "late-pair")
        : "awaiting-delivery";
}

internal struct UuSecond
{
    public long Second, Sent, Received;
    public int Sends, Receives;
    public readonly bool Bidirectional => Sent >= 8 * 1024 && Received >= 256 && Sends >= 4 && Receives >= 2;
    public override readonly string ToString() => $"{Second}:{Sent}/{Received}B,{Sends}/{Receives}pk";
}

// 仅用于内存中的连续性比对，不采集地址，也不序列化到状态或日志。
internal readonly record struct UuFlow(int Pid, bool IPv6, ushort LocalPort, ushort PeerPort);

internal readonly record struct UuUdpProbeResult(bool? HasTraffic, UuUdpSnapshot? Snapshot);
