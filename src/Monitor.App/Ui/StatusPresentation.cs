using System;

namespace Monitor.App.Ui;

/// <summary>
/// 侧栏底部状态与标题栏状态胶囊共用的“文案 + 配色”映射。
///
/// 4.7.19：这两处以前各写一份 if-else，而且都把 initializing/unknown 映射成「疑似占用」（红色）——
/// 开机头一两秒、或远程检测刚启动、尚未拿到第一次结果时，界面必然先闪一次红色告警，
/// 明明什么都还没检测。现在未知就是未知：灰色「正在检测」，只有真的检测到占用才红。
/// </summary>
public static class StatusPresentation
{
    public readonly record struct Style(string Text, string Kind, string Dot, string? Note);

    public static Style For(
        string? status,
        bool computeBusy,
        bool isRemote,
        bool conflict,
        bool isTiming,
        string? currentUser = null,
        string? errorMessage = null,
        string? computeSummary = null,
        string? computeStatus = null)
    {
        if (status is null)
            return new Style("启动中", "unknown", "#6E6E73", "正在初始化监控服务");

        var connection = Models.ConnectionState.Evaluate(status, isRemote, computeStatus, computeBusy, isTiming);
        if (connection == "remote_and_compute")
            return new Style(conflict ? "控制冲突 · 有计算任务" : "远程占用 · 有计算任务",
                "remote_controlled", "#C0271E", computeSummary);

        if (status == "stale" || (computeStatus == "stale" && connection != "remote"))
            return new Style("状态待确认", "unknown", "#6E6E73", "监测数据已过期");

        if (status == "error")
            return new Style("检测异常", "error", "#C0271E", errorMessage);

        if (connection == "compute")
            return new Style("正在计算", "computing", "#8A5A00", computeSummary);

        if (status == "disabled")
            return new Style("检测已关闭", "unknown", "#6E6E73", "远程检测未开启");

        if (status == "initializing")
            return new Style("正在检测", "unknown", "#6E6E73", "远程检测刚刚启动，还没有第一次结果");

        if (status == "unknown")
            return new Style("状态无法确认", "unknown", "#6E6E73", "部分远控探针不可用，暂无法确认是否空闲");

        if (connection == "remote")
            return new Style(conflict ? "控制冲突" : "远程占用", "remote_controlled", "#C0271E", null);

        if (connection == "local")
            return new Style($"使用中 · {currentUser}", "in_use", "#0066CC", null);

        return computeStatus switch
        {
            "disabled" => new Style("计算监测已关闭", "unknown", "#6E6E73", "暂无法确认是否有计算任务"),
            "error" => new Style("计算监测异常", "error", "#C0271E", "暂无法确认是否有计算任务"),
            _ when connection == "ready" => new Style("空闲", "idle", "#248A3D", null),
            _ => new Style("正在检测", "unknown", "#6E6E73", "正在等待计算监测结果")
        };
    }

    public static string ComputeLabel(string status) => status switch
    {
        "idle" => "空闲",
        "busy" => "运行中",
        "disabled" => "已关闭",
        "error" => "异常",
        "stale" => "待确认",
        _ => "检测中"
    };
}
