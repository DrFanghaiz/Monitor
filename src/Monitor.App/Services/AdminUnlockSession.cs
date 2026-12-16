using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.Security;

namespace Monitor.App.Services;

/// <summary>
/// 当前主窗口会话的管理员解锁状态与引导触发器。
/// 解锁一次后，本次窗口可见期间切换管理页面或确认计算进程归属无需重复输入密码；
/// 窗口最小化、隐藏到托盘或密码变更时自动重新锁定。
/// </summary>
public sealed class AdminUnlockSession
{
    private readonly object _lock = new();
    private string? _authorizedHash;

    public event Action? Changed;
    public event Action? OnboardingRequested;

    public AdminUnlockSession()
    {
        PasswordManager.AdminPasswordChanged += OnAdminPasswordChanged;
    }

    private void OnAdminPasswordChanged()
    {
        lock (_lock)
            _authorizedHash = null;
        Changed?.Invoke();
    }

    public bool IsUnlocked(AppSettings settings)
    {
        if (!PasswordManager.IsPasswordSet(settings))
            return false;
        lock (_lock)
            return _authorizedHash != null && _authorizedHash == settings.AdminPasswordHash;
    }

    public void Unlock(AppSettings settings)
    {
        if (!PasswordManager.IsPasswordSet(settings))
            return;
        lock (_lock)
            _authorizedHash = settings.AdminPasswordHash;
        Changed?.Invoke();
    }

    public void Lock()
    {
        bool changed;
        lock (_lock)
        {
            changed = _authorizedHash != null;
            _authorizedHash = null;
        }
        if (changed) Changed?.Invoke();
    }

    public void RequestOnboarding() => OnboardingRequested?.Invoke();
}
