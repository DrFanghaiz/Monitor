namespace Monitor.App.Services;

/// <summary>
/// Tracks the web server health for StatusService and Settings UI.
/// </summary>
public class WebServerInfo
{
    private readonly object _lock = new();
    private TaskCompletionSource<bool> _startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource _lifetime = new();

    private volatile bool _enabled;
    public bool Enabled { get => _enabled; set => _enabled = value; }
    public int Port { get; set; }
    public string? Error { get; set; }
    public string? PublicUrl { get; set; }
    public string InstanceId { get; } = Guid.NewGuid().ToString("N");
    public CancellationToken Stopped { get { lock (_lock) return _lifetime.Token; } }

    public Task<bool> WaitForStartupAsync(CancellationToken ct)
    {
        Task<bool> task;
        lock (_lock) task = _startup.Task;
        return task.WaitAsync(ct);
    }

    public void ResetForStartup()
    {
        lock (_lock)
        {
            if (_startup.Task.IsCompleted)
                _startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_lifetime.IsCancellationRequested)
            {
                _lifetime.Dispose();
                _lifetime = new();
            }
            Enabled = false;
            Error = null;
        }
    }

    public void MarkStarted(int port)
    {
        lock (_lock)
        {
            Port = port;
            Error = null;
            Enabled = true;
            _startup.TrySetResult(true);
        }
    }

    public void MarkStopped(string? error = null)
    {
        lock (_lock)
        {
            Enabled = false;
            Error = error;
            _startup.TrySetResult(false);
            if (!_lifetime.IsCancellationRequested)
                _lifetime.Cancel();
        }
    }
}
