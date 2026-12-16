using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Monitor.App.Infrastructure.Networking;
using Monitor.App.Services;

namespace Monitor.App.Api;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapPost("/api/auth", async (HttpContext context, WebAccessService auth, TunnelService tunnel) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var request = context.Request;
            Dictionary<string, string>? body;
            try
            {
                body = await request.ReadFromJsonAsync<Dictionary<string, string>>();
            }
            catch
            {
                return Results.BadRequest(new { detail = "invalid request body" });
            }

            if (body == null || !body.TryGetValue("password", out var password))
                return Results.BadRequest(new { detail = "password is required" });

            // 走隧道时对端永远是 127.0.0.1，必须用边缘注入的真实来源，否则所有人共用一个失败桶
            var remoteIp = ClientAddress.From(request, tunnel);

            if (auth.IsLoginLocked(remoteIp))
                return Results.Json(new { detail = "too many attempts, try later" }, statusCode: 429);

            var token = auth.Authenticate(password, remoteIp);
            if (token != null)
                return Results.Ok(new { success = true, token });

            return Results.Json(new { detail = "invalid password" }, statusCode: 401);
        });
    }
}
