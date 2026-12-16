namespace Monitor.App.Infrastructure.Config;

/// <summary>
/// 成员与远控设备的绑定：把某个远控工具的对端设备 ID 映射到具体成员，
/// 连接时即可自动识别操作人（识别不到再走网页登记兜底）。
/// </summary>
public class MemberDeviceBinding
{
    public const string LegacySelfRegistrationNote = "登记时记住此设备";

    /// <summary>成员姓名（2-30 字）。</summary>
    public string MemberName { get; set; } = "";

    /// <summary>工具 id：sunlogin / todesk / uuremote。</summary>
    public string Tool { get; set; } = "";

    /// <summary>对端设备 ID（向日葵 fastcode / ToDesk 设备号 / UU 设备号）。</summary>
    public string DeviceId { get; set; } = "";

    /// <summary>备注，例如“实验楼 302 的笔记本”。</summary>
    public string? Note { get; set; }
}
