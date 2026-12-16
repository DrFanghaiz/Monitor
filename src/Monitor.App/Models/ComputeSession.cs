namespace Monitor.App.Models;

/// <summary>一次“计算任务会话”的落库记录（有重任务进程/高负载的连续时间段）。</summary>
public class ComputeSession
{
    public int Id { get; set; }
    public string StartTime { get; set; } = "";
    public string? EndTime { get; set; }
    public int DurationSeconds { get; set; }
    public bool IsActive { get; set; }
    public int ProcessCount { get; set; }
    public string? TopProcess { get; set; }
    /// <summary>remote / local / unknown / none</summary>
    public string Attribution { get; set; } = "";
    public string? OperatorName { get; set; }
    public string? PeerDeviceName { get; set; }
    public string? PeerIp { get; set; }
    /// <summary>触发该任务时所在的那次远程会话 id；本机运行时为空。</summary>
    public int? RemoteSessionId { get; set; }
    /// <summary>启动该任务的 IDE 显示名（PyCharm、VS Code、Antigravity 等）。</summary>
    public string? Editor { get; set; }
    /// <summary>IDE 当时打开的项目名。</summary>
    public string? Project { get; set; }
    public string CreatedAt { get; set; } = "";
}

public class ComputeSummary
{
    public int Count { get; set; }
    public long TotalSeconds { get; set; }
    public IReadOnlyList<ComputeUsage> Usage { get; set; } = [];
}

public sealed record ComputeUsage(string Dimension, string Value, int Count, long TotalSeconds);
