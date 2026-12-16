using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Monitor.App.Infrastructure.System;

internal sealed record UuDeviceProfile(string? Name, string? Platform, DateTimeOffset ObservedAt);

// 仅按已确认的完整 UU 设备号查资料。列表、在线标记及查询结果都不参与远控判定。
internal sealed class UuDeviceCatalog
{
    private readonly Func<CancellationToken, Task<(int ExitCode, string Output)>> _query;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _clock;
    private Dictionary<string, UuDeviceProfile?>? _profiles;
    private DateTimeOffset _nextQuery;

    internal UuDeviceCatalog() : this(QueryAsync) { }

    internal UuDeviceCatalog(Func<CancellationToken, Task<(int ExitCode, string Output)>> query,
        TimeProvider? clock = null, TimeSpan? timeout = null)
    {
        _query = query;
        _clock = clock ?? TimeProvider.System;
        _timeout = timeout ?? TimeSpan.FromSeconds(3);
    }

    internal async Task<UuDeviceProfile?> LookupAsync(string deviceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _clock.GetUtcNow();
            if (now < _nextQuery) return _profiles?.GetValueOrDefault(deviceId);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_timeout);
            var token = deadline.Token;
            _profiles = null;
            try
            {
                // 进程枚举和验签是同步操作，也必须离开远控检测线程。
                var response = await Task.Run(() => _query(token), token).WaitAsync(token).ConfigureAwait(false);
                if (response.ExitCode == 0)
                    _profiles = ParseProfiles(response.Output, now);
                else
                    Trace.TraceWarning("UU device catalog unavailable: exit={0}", response.ExitCode);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Trace.TraceWarning("UU device catalog timed out");
            }
            catch (Exception ex) when (ex is JsonException or Win32Exception or IOException
                or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
            {
                Trace.TraceWarning("UU device catalog unavailable: {0}", ex.GetType().Name);
            }
            _nextQuery = _clock.GetUtcNow().AddMinutes(_profiles == null ? 2 : 1);
            return _profiles?.GetValueOrDefault(deviceId);
        }
        finally { _gate.Release(); }
    }

    private static Dictionary<string, UuDeviceProfile?>? ParseProfiles(string output, DateTimeOffset observedAt)
    {
        using var json = JsonDocument.Parse(output);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var success)
            || success.ValueKind != JsonValueKind.True || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array) return null;

        var profiles = new Dictionary<string, UuDeviceProfile?>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("deviceId", out var id)
                || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())) continue;
            var key = id.GetString()!;
            var name = ReadLabel(item, "deviceName");
            var platform = ReadLabel(item, "platform");
            var profile = name == null && platform == null ? null : new UuDeviceProfile(name, platform, observedAt);
            if (!profiles.TryAdd(key, profile)) profiles[key] = null;
        }
        return profiles;

        static string? ReadLabel(JsonElement item, string property)
        {
            if (!item.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String) return null;
            var text = value.GetString()!.Trim();
            return text.Length == 0 || text.Any(char.IsControl) ? null : text;
        }
    }

    private static async Task<(int, string)> QueryAsync(CancellationToken ct)
    {
        var path = FindCli();
        if (path == null) throw new FileNotFoundException();
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!IsTrustedBinary(path, "uuyc-cli.exe")) throw new CryptographicException();
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(path)
        {
            ArgumentList = { "device", "ls", "--json" },
            WorkingDirectory = Path.GetDirectoryName(path)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            // 106 等错误可通过 stderr 返回 JSON。只需要退出码，避免采集原始错误正文。
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await Task.WhenAll(process.WaitForExitAsync(ct), stdout, stderr).WaitAsync(ct).ConfigureAwait(false);
            return (process.ExitCode, await stdout.ConfigureAwait(false));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    internal static string? FindCli()
    {
        foreach (var name in new[] { "GameViewerServer", "GameViewer" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    string? executable;
                    try { executable = process.MainModule?.FileName; }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { continue; }
                    if (executable == null || executable.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                    var directory = Path.GetDirectoryName(executable)!;
                    if (!Path.GetFileName(directory).Equals("bin", StringComparison.OrdinalIgnoreCase)) continue;
                    var path = Path.Combine(directory, "uuyc-cli.exe");
                    if (File.Exists(path) && IsTrustedBinary(executable, name + ".exe")) return path;
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return null;
    }

    internal static bool IsTrustedBinary(string path, string originalFilename)
    {
        var file = new TrustFile { Size = Marshal.SizeOf<TrustFile>(), Path = path };
        var data = new TrustData
        {
            Size = Marshal.SizeOf<TrustData>(),
            UiChoice = 2, // WTD_UI_NONE
            UnionChoice = 1, // WTD_CHOICE_FILE
            ProviderFlags = 0x1000, // WTD_CACHE_ONLY_URL_RETRIEVAL
            File = Marshal.AllocHGlobal(file.Size)
        };
        Marshal.StructureToPtr(file, data.File, false);
        try
        {
            var policy = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            if (WinVerifyTrust(-1, ref policy, ref data) != 0) return false;
            using var signer = X509Certificate.CreateFromSignedFile(path);
            using var certificate = new X509Certificate2(signer);
            return certificate.GetNameInfo(X509NameType.SimpleName, false) == "NetEase (Hangzhou) Network Co., Ltd"
                && string.Equals(FileVersionInfo.GetVersionInfo(path).OriginalFilename, originalFilename, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Marshal.DestroyStructure<TrustFile>(data.File);
            Marshal.FreeHGlobal(data.File);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
    {
        public int Size;
        public string Path;
        public nint Handle, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public int Size;
        public nint PolicyCallback, SipClient;
        public int UiChoice, RevocationChecks, UnionChoice;
        public nint File;
        public int StateAction;
        public nint StateData, UrlReference;
        public int ProviderFlags, UiContext;
        public nint SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint window, ref Guid policy, ref TrustData data);
}
