using System.IO;
using Microsoft.Data.Sqlite;

namespace Monitor.App.Services;

public sealed class AppControlService
{
    public Func<Task>? FactoryResetHandler { get; set; }
    public Func<string, Task>? RestoreBackupHandler { get; set; }

    /// <summary>迷你悬浮窗开关回调（由 App 在启动时注入）。</summary>
    public Action<bool>? MiniWindowToggleHandler { get; set; }

    /// <summary>本地 Web 服务启停与端口更新回调（由 App 在启动时注入，成功返回 null，失败返回错误原因）。</summary>
    public Func<bool, int, Task<string?>>? WebServerConfigHandler { get; set; }

    /// <summary>迷你悬浮窗是否已启用。</summary>
    public bool MiniWindowEnabled { get; set; } = true;

    public Task FactoryResetAsync()
        => FactoryResetHandler?.Invoke() ?? Task.CompletedTask;

    public Task RestoreBackupAsync(string backupName)
        => (RestoreBackupHandler ?? throw new InvalidOperationException("备份恢复不可用。"))(backupName);

    public Task<string?> UpdateWebServerAsync(bool enabled, int port)
        => WebServerConfigHandler?.Invoke(enabled, port) ?? Task.FromResult<string?>(null);

    internal static async Task ResetAndRestartAsync(Func<Task> reset, Action<Exception?> restart)
    {
        Exception? failure = null;
        try { await reset(); }
        catch (Exception ex) { failure = ex; }
        restart(failure);
    }

    internal static async Task DeleteFactoryDataAsync(Task servicesStopped, string database, string config, string backups)
    {
        await servicesStopped;
        SqliteConnection.ClearAllPools();

        File.Delete(database);
        File.Delete(database + "-wal");
        File.Delete(database + "-shm");
        File.Delete(config);
        if (Directory.Exists(backups))
            Directory.Delete(backups, recursive: true);
    }

    public void SetMiniWindowEnabled(bool enabled)
    {
        MiniWindowEnabled = enabled;
        MiniWindowToggleHandler?.Invoke(enabled);
    }
}
