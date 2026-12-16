namespace Monitor.App.Models;

public class RemoteSession
{
    public int Id { get; set; }
    public string RemoteType { get; set; } = "";
    public string StartTime { get; set; } = "";
    public string? EndTime { get; set; }
    public int DurationSeconds { get; set; }
    public bool IsActive { get; set; }
    public string CreatedAt { get; set; } = "";

    // Phase 2: new fields
    public string? OperatorName { get; set; }
    public string Source { get; set; } = "process";
    public string? EndReason { get; set; }
    public string? LastSeenAt { get; set; }

    // Phase 4: 身份自动识别
    /// <summary>对端设备号（向日葵 fastcode / ToDesk 设备号 / UU 设备号），识别不到为空。</summary>
    public string? PeerDeviceId { get; set; }
    /// <summary>对端设备备注名（若能读到）。</summary>
    public string? PeerDeviceName { get; set; }
    /// <summary>操作人来源：auto=设备绑定自动识别 / manual=手动或网页登记 / 空=未登记。</summary>
    public string? OperatorSource { get; set; }
    public string? ConfirmedDeviceTool { get; set; }
    public string? ConfirmedDeviceId { get; set; }
}
