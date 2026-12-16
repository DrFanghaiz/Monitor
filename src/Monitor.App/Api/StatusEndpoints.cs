using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.Security;
using Monitor.App.Services;

namespace Monitor.App.Api;

public static class StatusEndpoints
{
    public static void MapStatusEndpoints(this WebApplication app)
    {
        // 完整诊断只对已登录管理员开放；匿名访问统一使用公开字段白名单。
        app.MapGet("/api/status", (HttpRequest request, StatusService status, WebServerInfo webInfo,
            TunnelService tunnel, AppSettings cfg, WebAccessService auth) =>
        {
            var response = request.HttpContext.Response;
            response.Headers.Vary = "Authorization";
            var header = request.Headers["Authorization"].FirstOrDefault();
            var authorized = header != null
                && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                && auth.ValidateToken(header[7..]);
            if (!authorized)
            {
                SetPublicCacheHeaders(request.HttpContext.Response);
                return Results.Ok(PublicStatusView.From(status.GetPublicSnapshot(), cfg));
            }

            response.Headers.CacheControl = "no-store";
            var s = status.GetFullStatus();
            var ts = tunnel.GetStatus();
            return Results.Ok(new
            {
                s.Timestamp,
                s.ComputerStatus,
                local_use = new
                {
                    s.LocalUse.CurrentUser,
                    s.LocalUse.StartTime,
                    s.LocalUse.ElapsedSeconds,
                    s.LocalUse.ElapsedFormatted
                },
                remote_control = new
                {
                    s.RemoteControl.IsRemote,
                    s.RemoteControl.RemoteType,
                    s.RemoteControl.StartTime,
                    s.RemoteControl.ElapsedSeconds,
                    s.RemoteControl.ElapsedFormatted,
                    s.RemoteControl.Status,
                    s.RemoteControl.Source,
                    s.RemoteControl.Confidence,
                    s.RemoteControl.OperatorName,
                    s.RemoteControl.PeerDeviceId,
                    s.RemoteControl.PeerDeviceName,
                    s.RemoteControl.OperatorSource,
                    s.RemoteControl.PeerConfidence,
                    s.RemoteControl.PeerSource,
                    s.RemoteControl.LastSeenAt,
                    s.RemoteControl.ErrorMessage,
                    s.RemoteControl.MatchedSignals,
                    s.RemoteControl.SunloginAgentStatus,
                    s.RemoteControl.Message,
                    s.RemoteControl.RunningTools,
                    s.RemoteControl.ActiveToolCount,
                    s.RemoteControl.Conflict,
                    identity_pending = s.RemoteControl.IdentityPending
                },
                compute = new
                {
                    s.Compute.Status,
                    s.Compute.IsBusy,
                    s.Compute.CpuUsagePercent,
                    s.Compute.MemoryUsagePercent,
                    s.Compute.TotalMemoryUsedMb,
                    s.Compute.TotalMemoryMb,
                    s.Compute.CpuFrequencyMhz,
                    s.Compute.CpuBaseMhz,
                    s.Compute.CpuTemperatureC,
                    s.Compute.CpuPowerW,
                cpu_name = s.Compute.CpuName,
                cpu_cores = s.Compute.CpuCoreCount,
                mem_available_mb = s.Compute.MemAvailableMb,
                gpu_name = s.Compute.GpuName,
                gpu_load_percent = s.Compute.GpuLoadPercent,
                gpu_temperature_c = s.Compute.GpuTemperatureC,
                gpu_power_w = s.Compute.GpuPowerW,
                gpu_memory_used_mb = s.Compute.GpuMemoryUsedMb,
                gpu_memory_total_mb = s.Compute.GpuMemoryTotalMb,
                gpus = s.Compute.Gpus,
                drives = s.Compute.Drives,
                    s.Compute.ProcessCount,
                    s.Compute.Processes,
                    s.Compute.Attribution,
                    s.Compute.AttributedOperator,
                    s.Compute.AttributionNote,
                    s.Compute.LocalUserName,
                    s.Compute.Message,
                    s.Compute.CheckedAt,
                    s.Compute.ErrorMessage
                },
                today_records = s.TodayRecords,
                web_server = new
                {
                    enabled = webInfo.Enabled,
                    port = webInfo.Port,
                    error = webInfo.Error,
                    public_url = webInfo.PublicUrl
                },
                tunnel = new
                {
                    running = ts.Running,
                    public_url = ts.PublicUrl,
                    last_verified_url = ts.LastVerifiedUrl,
                    configured_url = ts.ConfiguredUrl,
                    public_ready = ts.PublicReady,
                    health_state = ts.HealthState,
                    failure_category = ts.FailureCategory,
                    mode = ts.Mode,
                    error = ts.Error
                }
            });
        });

        // 公网页脚本固定调用这个最小接口，避免公开页面拿到完整诊断数据。
        app.MapGet("/api/status/public", (HttpContext ctx, StatusService status, AppSettings cfg) =>
        {
            SetPublicCacheHeaders(ctx.Response);
            return Results.Ok(PublicStatusView.From(status.GetPublicSnapshot(), cfg));
        });
    }

    private static void SetPublicCacheHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
    }
}
