using System.Windows.Threading;

namespace Monitor.App.Ui;

// Only the desktop view pauses. Monitoring, the HUD and the web service have separate lifetimes.
internal sealed class ConsoleRefreshTimer : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Action _refresh;

    public ConsoleRefreshTimer(int seconds, Action refresh)
    {
        _refresh = refresh;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(seconds)
        };
        _timer.Tick += Tick;
        MainWindow.ConsoleVisibilityChanged += SetVisible;
        if (!MainWindow.ConsoleHidden) _timer.Start();
    }

    private void Tick(object? sender, EventArgs e) => _refresh();

    private void SetVisible(bool visible)
    {
        if (!visible)
        {
            _timer.Stop();
            return;
        }
        _timer.Start();
        _refresh();
    }

    public void Dispose()
    {
        MainWindow.ConsoleVisibilityChanged -= SetVisible;
        _timer.Stop();
        _timer.Tick -= Tick;
    }
}
