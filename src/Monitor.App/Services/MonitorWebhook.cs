using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Models;
using Serilog;

namespace Monitor.App.Services;

internal sealed class MonitorWebhook(AppSettings settings, Func<AppStatus> read)
{
    private bool _occupied;
    private bool _reportedConflict;
    private (long Remote, long Compute)? _firstIdleSample;

    internal static bool TryAddress(string value, out Uri? address)
    {
        var host = Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri.IdnHost.TrimEnd('.') : "";
        if (uri is not null && uri.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment)
            && uri.HostNameType == UriHostNameType.Dns && host.Contains('.')
            && !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            address = uri;
            return true;
        }
        address = null;
        return false;
    }

    internal static async Task<(bool Ok, string Message)> SendTestAsync(Uri address, CancellationToken ct = default)
    {
        if (!TryAddress(address.OriginalString, out _))
            return (false, "请输入带完整域名的 HTTPS 接收地址。");

        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address)
            {
                Content = JsonContent.Create(new
                {
                    kind = "test",
                    at = DateTimeOffset.UtcNow,
                    message = "Sentinel 状态通知测试消息。"
                })
            };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var code = (int)response.StatusCode;
            return response.IsSuccessStatusCode
                ? (true, $"测试消息已发送（HTTP {code}）。")
                : (false, $"接收端返回 HTTP {code}，请检查 Webhook 地址和格式。");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (false, "发送超时或无法连接接收端，请检查网络。");
        }
    }

    internal string? Observe(AppStatus status)
    {
        var remote = status.RemoteControl;
        var compute = status.Compute;
        var remoteActive = remote.Status == "occupied" && remote.IsRemote;
        var conflict = remoteActive && remote.Conflict;
        var newConflict = conflict && !_reportedConflict;
        // 一次探测超时不能把同一场冲突重新计为新事件。
        if (remote.Status is "idle" or "occupied") _reportedConflict = conflict;

        var busy = compute.Status == "busy" && compute.IsBusy;
        if (remoteActive || busy || status.ComputerStatus == "in_use") _occupied = true;
        if (!_occupied || ConnectionState.Evaluate(remote.Status, remote.IsRemote, compute.Status, compute.IsBusy,
                status.ComputerStatus == "in_use") != "ready")
        {
            _firstIdleSample = null;
            return newConflict ? "remote_conflict" : null;
        }

        if (remote.SampledAtTick is not long remoteTick || compute.SampledAtTick is not long computeTick) return null;
        if (_firstIdleSample is not { } first)
        {
            _firstIdleSample = (remoteTick, computeTick);
            return null;
        }
        if (remoteTick <= first.Remote || computeTick <= first.Compute) return null;
        _occupied = false;
        _firstIdleSample = null;
        return "available_again";
    }

    public async Task RunAsync(CancellationToken cancellation)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        Uri? address = null;
        string? configured = null;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation))
            {
                lock (settings)
                {
                    var encrypted = settings.StoredMonitorWebhook;
                    if (configured != encrypted)
                    {
                        configured = encrypted;
                        _occupied = false;
                        _reportedConflict = false;
                        _firstIdleSample = null;
                        address = null;
                        try
                        {
                            if (!string.IsNullOrEmpty(encrypted) && !TryAddress(settings.MonitorWebhookUrl, out address))
                                Log.Warning("Monitor webhook address is invalid");
                        }
                        catch (Exception ex) when (ex is CryptographicException or FormatException)
                        {
                            Log.Warning("Could not decrypt monitor webhook address");
                        }
                    }
                }
                if (address is null) continue;
                if (Observe(read()) is not { } kind) continue;
                try
                {
                    using var response = await client.PostAsJsonAsync(address, new
                    {
                        kind,
                        at = DateTimeOffset.UtcNow,
                        message = kind == "remote_conflict" ? "检测到远控冲突，请先协调。" : "设备当前可尝试连接。"
                    }, cancellation);
                    if (!response.IsSuccessStatusCode)
                        Log.Warning("Monitor webhook delivery failed with HTTP {StatusCode}", (int)response.StatusCode);
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !cancellation.IsCancellationRequested)
                {
                    Log.Warning("Monitor webhook delivery failed");
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }
}
