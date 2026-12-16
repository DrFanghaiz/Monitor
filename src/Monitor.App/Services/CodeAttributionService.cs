namespace Monitor.App.Services;

/// <summary>
/// 记录“正在运行的计算任务”当前归属：远程某人 / 本地使用 / 未知。
/// 正常情况由计算监控在任务起点根据“是否有远程会话 + 是否有计算任务”自动推断；
/// 用户可在控制台一键改签（覆盖自动推断），计算任务结束后自动清除覆盖。
/// </summary>
public class CodeAttributionService
{
    private readonly object _lock = new();
    private string? _attribution; // remote / local
    private string? _operator;

    public void Set(string attribution, string? operatorName = null)
    {
        lock (_lock)
        {
            _attribution = attribution;
            _operator = operatorName;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _attribution = null;
            _operator = null;
        }
    }

    public (string? Attribution, string? Operator) Get()
    {
        lock (_lock) return (_attribution, _operator);
    }
}
