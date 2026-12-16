using Microsoft.Data.Sqlite;

namespace Monitor.App.Infrastructure.Database;

public class DbConnectionFactory
{
    private readonly string _connectionString;

    public DbConnectionFactory(string dbPath)
    {
        _connectionString = $"Data Source={dbPath}";
    }

    // 4.7.19：监控服务每 3 秒写一次心跳、界面每几秒读一次，默认的 rollback journal 会让
    // 读写互相阻塞，实测 60 秒内 21 次写入时有明显的 lock 争用。WAL 允许读写并行，
    // busy_timeout 则把「立刻抛 database is locked」换成「最多等 5 秒」。
    // journal_mode 是持久属性，重复设置无副作用；synchronous=NORMAL 在 WAL 下是安全且更快的一档。
    private const string Pragmas = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";

    public SqliteConnection CreateConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = Pragmas;
        cmd.ExecuteNonQuery();
        return conn;
    }
}
