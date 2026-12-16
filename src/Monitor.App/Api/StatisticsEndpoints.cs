using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Monitor.App.Services;

namespace Monitor.App.Api;

public static class StatisticsEndpoints
{
    public static void MapStatisticsEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/statistics");

        // 4.7.19：统计接口此前没有任何鉴权，实测公网可达并返回 200，
        // 任何人拿到隧道地址就能读取全部操作人、设备与时长分布。与 /api/remote/* 保持一致，要求 Bearer token。
        group.MapGet("/users", (HttpRequest request, StatisticsService svc, WebAccessService auth, string? filter_mode) =>
        {
            if (!Authorized(request, auth)) return Unauthorized();
            var users = svc.GetUserStats(filter_mode ?? "all");
            return Results.Ok(new { users });
        });

        group.MapGet("/hourly", (HttpRequest request, StatisticsService svc, WebAccessService auth) =>
        {
            if (!Authorized(request, auth)) return Unauthorized();
            var hourly = svc.GetHourlyStats();
            return Results.Ok(new { hourly });
        });

        group.MapGet("/daily", (HttpRequest request, StatisticsService svc, WebAccessService auth, int? days) =>
        {
            if (!Authorized(request, auth)) return Unauthorized();
            var daily = svc.GetDailyStats(days ?? 30);
            return Results.Ok(new { daily });
        });

        group.MapGet("/distribution", (HttpRequest request, StatisticsService svc, WebAccessService auth, string? filter_mode) =>
        {
            if (!Authorized(request, auth)) return Unauthorized();
            var dist = svc.GetUserDistribution(filter_mode ?? "all");
            return Results.Ok(new { distribution = dist });
        });
    }

    private static bool Authorized(HttpRequest request, WebAccessService auth)
    {
        var raw = request.Headers["Authorization"].ToString();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var token = raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? raw[7..].Trim() : raw.Trim();
        return !string.IsNullOrWhiteSpace(token) && auth.ValidateToken(token);
    }

    private static IResult Unauthorized() =>
        Results.Json(new { detail = "unauthorized" }, statusCode: 401);
}
