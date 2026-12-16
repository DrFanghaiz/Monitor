using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.Database;
using Serilog;

namespace Monitor.App.Services;

public class BackupService
{
    private readonly AppSettings _settings;
    private readonly string _backupDir;
    private readonly string _dbPath;
    private readonly string _configPath;
    private readonly TimeProvider _clock;
    private readonly object _backupLock = new();

    public BackupService(AppSettings settings, string dbPath, string configPath, TimeProvider? clock = null)
    {
        _settings = settings;
        _dbPath = dbPath;
        _configPath = configPath;
        _clock = clock ?? TimeProvider.System;
        _backupDir = Path.GetFullPath(settings.BackupPath, Path.GetDirectoryName(Path.GetFullPath(configPath))!);
        Directory.CreateDirectory(_backupDir);
    }

    public string CreateBackup(bool manual = false)
    {
        lock (_backupLock)
            return CreateBackupCore(manual, _clock.GetLocalNow().DateTime);
    }

    internal static string? CreateUpgradeBackup(string databasePath, string configPath)
    {
        if (!File.Exists(databasePath) && !File.Exists(configPath)) return null;
        // 读旧配置只为定位备份，不执行任何凭据或配置迁移。
        var settings = File.Exists(configPath)
            ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(configPath))
                ?? throw new InvalidDataException("备份前无法读取 Sentinel 配置。")
            : new AppSettings();
        return new BackupService(settings, databasePath, configPath)
            .CreateBackupCore(manual: true, DateTime.Now, forUpgrade: true);
    }

    private string CreateBackupCore(bool manual, DateTime now, bool forUpgrade = false)
    {
        var prefix = forUpgrade ? "manual_backup_upgrade" : manual ? "manual_backup" : "auto_backup";
        var filePath = Path.Combine(_backupDir, $"{prefix}_{now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.zip");
        var temporaryArchive = filePath + ".tmp";
        var temp = Directory.CreateTempSubdirectory("sentinel-backup-");
        try
        {
            var database = Path.Combine(temp.FullName, Path.GetFileName(_dbPath));
            if (forUpgrade && !File.Exists(_dbPath))
            {
                SchemaInitializer.Initialize(new DbConnectionFactory(database));
                using var empty = new SqliteConnection($"Data Source={database}");
                SqliteConnection.ClearPool(empty);
            }
            else
            {
                BackupDatabase(_dbPath, database);
            }
            if (forUpgrade) ValidateDatabase(database);
            var config = Path.Combine(temp.FullName, Path.GetFileName(_configPath));
            if (File.Exists(_configPath))
            {
                File.Copy(_configPath, config);
                ValidateConfig(config);
            }

            using (var archive = ZipFile.Open(temporaryArchive, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(database, Path.GetFileName(database), CompressionLevel.Optimal);
                if (File.Exists(config))
                    archive.CreateEntryFromFile(config, Path.GetFileName(config), CompressionLevel.Optimal);
            }
            File.Move(temporaryArchive, filePath);
        }
        finally
        {
            File.Delete(temporaryArchive);
            temp.Delete(recursive: true);
        }

        Log.Information("Backup created: {Path}", filePath);
        return filePath;
    }

    private static SqliteConnection OpenDatabase(string path, SqliteOpenMode mode)
    {
        return new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false
        }.ToString());
    }

    private static void BackupDatabase(string sourcePath, string destinationPath)
    {
        using var source = OpenDatabase(sourcePath, SqliteOpenMode.ReadOnly);
        using var destination = OpenDatabase(destinationPath, SqliteOpenMode.ReadWriteCreate);
        source.Open();
        destination.Open();
        source.BackupDatabase(destination);
    }

    public List<BackupEntry> GetBackupList()
    {
        return new DirectoryInfo(_backupDir).GetFiles("*.zip")
            .Where(file => file.Name.StartsWith("auto_backup_", StringComparison.Ordinal)
                || file.Name.StartsWith("manual_backup_", StringComparison.Ordinal))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Select(file => new BackupEntry
            {
                Name = file.Name,
                Path = file.FullName,
                Size = file.Length,
                Created = file.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                IsManual = file.Name.StartsWith("manual_", StringComparison.Ordinal)
            }).ToList();
    }

    internal void AutoBackupIfNeeded()
    {
        lock (_backupLock)
        {
            if (!_settings.AutoBackup) return;
            var now = _clock.GetLocalNow().DateTime;
            if (!Directory.EnumerateFiles(_backupDir, $"auto_backup_{now:yyyyMMdd}_*.zip").Any())
                CreateBackupCore(manual: false, now);

            var cutoff = now.AddDays(-_settings.BackupRetentionDays);
            foreach (var file in Directory.EnumerateFiles(_backupDir, "auto_backup_*.zip"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                    File.Delete(file);
            }
        }
    }

    public async Task RunAutomaticBackupsAsync(CancellationToken cancellation, TimeSpan? checkInterval = null)
    {
        using var timer = new PeriodicTimer(checkInterval ?? TimeSpan.FromMinutes(15), _clock);
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                try { AutoBackupIfNeeded(); }
                catch (Exception ex) { Log.Warning(ex, "Automatic backup or retention cleanup failed"); }

                if (!await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false)) break;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    public async Task RestoreAsync(string backupName, Func<Task> stopServices)
    {
        var selected = GetBackupList().Find(entry => entry.Name == backupName)
            ?? throw new InvalidOperationException("找不到选中的备份文件。");
        var temp = Directory.CreateTempSubdirectory("sentinel-restore-");
        var stagedDb = Path.Combine(temp.FullName, "restore.db");
        var stagedConfig = Path.Combine(temp.FullName, "restore.json");
        try
        {
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(selected.Path);
                var database = archive.GetEntry(Path.GetFileName(_dbPath))
                    ?? throw new InvalidDataException("备份中没有 Sentinel 数据库。");
                database.ExtractToFile(stagedDb);
                ValidateDatabase(stagedDb);
                if (archive.GetEntry(Path.GetFileName(_configPath)) is { } config)
                {
                    config.ExtractToFile(stagedConfig);
                    ValidateConfig(stagedConfig);
                }
            });

            await stopServices();
            await Task.Run(() =>
            {
                var safetyBackup = CreateBackup(manual: true);
                var originalConfig = Path.Combine(temp.FullName, "original.json");
                bool restoreConfig = File.Exists(stagedConfig);
                if (restoreConfig)
                {
                    if (File.Exists(_configPath))
                        File.Copy(_configPath, originalConfig);
                    ReplaceConfig(stagedConfig);
                }

                try
                {
                    SqliteConnection.ClearAllPools();
                    BackupDatabase(stagedDb, _dbPath);
                }
                catch (Exception backupFailure)
                {
                    try
                    {
                        if (restoreConfig)
                        {
                            if (File.Exists(originalConfig)) ReplaceConfig(originalConfig);
                            else File.Delete(_configPath);
                        }
                    }
                    catch (Exception rollbackFailure)
                    {
                        throw new AggregateException($"恢复和配置回滚失败。恢复前备份位于 {safetyBackup}", backupFailure, rollbackFailure);
                    }
                    throw;
                }
                Log.Information("Restored backup {Backup}; previous state saved as {SafetyBackup}", selected.Path, safetyBackup);
            });
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void ValidateConfig(string path)
    {
        using var config = File.OpenRead(path);
        if (JsonSerializer.Deserialize<AppSettings>(config) == null)
            throw new InvalidDataException("备份中包含无效的 Sentinel 配置。");
    }

    private static void ValidateDatabase(string path)
    {
        using var database = OpenDatabase(path, SqliteOpenMode.ReadOnly);
        database.Open();
        using var check = database.CreateCommand();
        check.CommandText = "PRAGMA quick_check;";
        if (!Equals(check.ExecuteScalar(), "ok"))
            throw new InvalidDataException("备份中的数据库已损坏。");
        check.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table' AND name IN ('remote_sessions', 'compute_sessions')
            """;
        if (!Equals(check.ExecuteScalar(), 2L))
            throw new InvalidDataException("备份中的数据库不属于 Sentinel。");
    }

    private void ReplaceConfig(string source)
    {
        var temporaryConfig = _configPath + ".restore-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(source, temporaryConfig);
            File.Move(temporaryConfig, _configPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryConfig);
        }
    }
}

public class BackupEntry
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string Created { get; set; } = "";
    public bool IsManual { get; set; }
}
