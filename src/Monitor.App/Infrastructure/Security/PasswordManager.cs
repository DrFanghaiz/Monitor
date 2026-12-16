using System.Text;

namespace Monitor.App.Infrastructure.Security;

public class PasswordManager
{
    public static event Action? AdminPasswordChanged;

    public static string HashPassword(string password) => BCrypt.Net.BCrypt.HashPassword(password);

    public static bool VerifyPassword(string password, string hash)
    {
        try { return BCrypt.Net.BCrypt.Verify(password, hash); }
        catch { return false; }
    }

    public static bool CheckAdminPassword(Config.AppSettings settings, string password)
    {
        var hash = settings.AdminPasswordHash;
        if (string.IsNullOrEmpty(hash))
            return password == settings.DefaultPassword;
        return VerifyPassword(password, hash);
    }

    public static string? ValidateNewAdminPassword(string? password)
    {
        if (password == null || password.Trim().Length < 8)
            return "管理员密码至少 8 个字符。";
        if (Encoding.UTF8.GetByteCount(password) > 72)
            return "管理员密码最多 72 字节。";
        return null;
    }

    public static void SetAdminPassword(Config.AppSettings settings, string newPassword)
    {
        settings.AdminPasswordHash = HashPassword(newPassword);
        settings.Save();
        AdminPasswordChanged?.Invoke();
    }

    public static bool ChangeAdminPassword(Config.AppSettings settings, string oldPassword, string newPassword)
    {
        if (!CheckAdminPassword(settings, oldPassword)) return false;
        SetAdminPassword(settings, newPassword);
        return true;
    }

    public static bool IsPasswordSet(Config.AppSettings settings)
        => !string.IsNullOrEmpty(settings.AdminPasswordHash);

    public static bool CheckWebPassword(Config.AppSettings settings, string password)
        => IsWebPasswordSet(settings) && VerifyPassword(password, settings.WebServerPasswordHash);

    public static bool IsWebPasswordSet(Config.AppSettings settings)
        => !string.IsNullOrWhiteSpace(settings.WebServerPasswordHash);

    public static void SetWebPassword(Config.AppSettings settings, string newPassword)
    {
        settings.WebServerPasswordHash = HashPassword(newPassword.Trim());
        settings.WebServerPassword = "";
        settings.Save();
    }

    public static bool HasOperatorRegistrationKey(Config.AppSettings settings)
        => !string.IsNullOrEmpty(settings.OperatorRegistrationKeyHash);

    public static void SetOperatorRegistrationKey(Config.AppSettings settings, string key)
    {
        settings.OperatorRegistrationKeyHash = HashPassword(key.Trim());
        settings.OperatorRegistrationKey = "";
        settings.Save();
    }

    public static bool VerifyOperatorRegistrationKey(Config.AppSettings settings, string key)
    {
        if (!HasOperatorRegistrationKey(settings))
            return false;

        return VerifyPassword(key.Trim(), settings.OperatorRegistrationKeyHash);
    }
}
