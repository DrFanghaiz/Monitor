global using Process = WebBoundary.ForbiddenProcess;
global using System.IO;
global using System.Net.Http;

namespace WebBoundary
{
    public static class NativeTcpProbe
    {
        [System.Runtime.InteropServices.DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool ordered, int family, int tableClass, uint reserved);
        public static uint AccessStatus()
        {
            var size = 0;
            return GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 4, 0);
        }
    }

    // 进程边界替身：测试可经过真实启动分支，但不能启动或终止任何系统进程。
    public sealed class ForbiddenProcess : IDisposable
    {
        public static int Enumerations { get; private set; }
        public static int Starts { get; private set; }
        public static string? NextOutput { get; set; }
        public static int NextExitCode { get; set; }
        public static bool KeepNextRunning { get; set; }
        public static int Kills { get; private set; }
        public static Queue<(string Output, int ExitCode)> Responses { get; } = new();
        private readonly string _output = "";
        private readonly int _exitCode;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _exited;
        private ForbiddenProcess(string output, int exitCode, bool running)
        {
            _output = output;
            _exitCode = exitCode;
            _exited = !running;
            if (_exited) _completion.TrySetResult();
        }
        public static System.Diagnostics.ProcessStartInfo? LastStart { get; private set; }
        public static ForbiddenProcess[] GetProcessesByName(string name)
        {
            Enumerations++;
            return [];
        }
        public static ForbiddenProcess? Start(System.Diagnostics.ProcessStartInfo info)
        {
            Starts++;
            LastStart = info;
            var running = KeepNextRunning;
            KeepNextRunning = false;
            if (Responses.TryDequeue(out var response))
                return new ForbiddenProcess(response.Output, response.ExitCode, running);
            if (NextOutput is { } output)
            {
                NextOutput = null;
                return new ForbiddenProcess(output, NextExitCode, running);
            }
            throw new InvalidOperationException("Process execution disabled in boundary tests");
        }
        public bool HasExited => _exited;
        public int Id => 0;
        public int ExitCode => _exitCode;
        public StreamReader StandardOutput => new(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(_output)));
        public StreamReader StandardError => new(new MemoryStream());
        public void Kill(bool entireProcessTree)
        {
            if (_exited) throw new InvalidOperationException();
            Kills++;
            _exited = true;
            _completion.TrySetResult();
        }
        public Task WaitForExitAsync(CancellationToken ct) => _completion.Task.WaitAsync(ct);
        public void Dispose() { }
    }
}

namespace Monitor.App.Infrastructure.Config
{
    // 仅替换持久化目录；生产 AppSettings / PasswordManager 原样编译。
    public static class AppPaths
    {
        public static string DataDirectory => Path.Combine(AppContext.BaseDirectory, "test-data");
        public static string ConfigPath => Path.Combine(DataDirectory, "config.json");
        public static string BackupDirectory => Path.Combine(DataDirectory, "backups");
    }
}

namespace Monitor.App.Services
{
    public sealed class BackupService
    {
        public string CreateBackup(bool manual) => "fixture";
        public string[] GetBackupList() => [];
    }

    public sealed class RemoteMonitorService
    {
        public string Name { get; private set; } = "";
        public bool Remember { get; private set; }
        public (string[], Monitor.App.Infrastructure.Config.MemberDeviceBinding[], List<Models.RemoteSession>) GetDeviceBindingState()
            => (["Roster Only"], [], [new() { ConfirmedDeviceTool = "uuremote", ConfirmedDeviceId = "DEVICE_ADMIN_ONLY" }]);
        public bool TryChangeDeviceBinding(string tool, string id, string? name, bool remove, out string error)
        {
            error = "";
            Name = name ?? "";
            return true;
        }
        public (string, bool)? LastMemberChange { get; private set; }
        public (int, string)? LastHistoryCorrection { get; private set; }
        public bool TryChangeMemberRoster(string name, bool add, out string error)
        {
            LastMemberChange = (name, add);
            error = "";
            return true;
        }
        public bool TryCorrectSessionOperator(int id, string member, out string error, bool completedOnly = false)
        {
            if (completedOnly && id != 41)
            {
                error = "只能补记已结束且仍存在的远控记录。";
                return false;
            }
            LastHistoryCorrection = (id, member);
            error = "";
            return true;
        }
        public bool TrySetOperatorName(string name, out string error) => TrySetOperatorName(name, false, out error);
        public bool TrySetOperatorName(string name, bool remember, out string error)
        {
            Name = name;
            Remember = remember;
            error = "";
            return true;
        }
    }

    public sealed class ComputeMonitorService
    {
        public (int, long, string?)? LastOwnerChange { get; private set; }
        public bool TrySetProcessOwner(int pid, long ticks, string? member, out string error)
        {
            LastOwnerChange = (pid, ticks, member);
            error = "";
            return true;
        }
    }

    // 状态生成不属于鉴权测试；供真实 HTTP 端点使用含隐私标记的固定数据。
    public sealed class StatusService(Models.AppStatus status)
    {
        public Models.AppStatus GetFullStatus() => status;
        internal Models.AppStatus GetPublicSnapshot() => status;
    }
}

namespace Monitor.App.Repositories
{
    public interface IRemoteSessionRepository
    {
        List<Models.RemoteSession> GetRecentRemoteSessions(int limit, bool includeActive = true);
    }

    public sealed class TestRemoteSessionRepository(List<Models.RemoteSession> sessions) : IRemoteSessionRepository
    {
        public List<Models.RemoteSession> GetRecentRemoteSessions(int limit, bool includeActive = true) =>
            sessions.Where(session => includeActive || !session.IsActive).Take(limit).ToList();
    }
}

namespace WebBoundary
{
    public sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
