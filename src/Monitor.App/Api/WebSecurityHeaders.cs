using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Monitor.App.Api;

internal static class WebSecurityHeaders
{
    private const string ContentPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; object-src 'none'; connect-src 'self'";

    internal static void UseWebSecurityHeaders(this WebApplication app)
    {
        app.Use(static (context, next) =>
        {
            var headers = context.Response.Headers;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers["X-Frame-Options"] = "DENY";
            headers["Content-Security-Policy"] = ContentPolicy;
            return next(context);
        });
    }

    internal static string AllowPageInlineAssets(HttpResponse response)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        response.Headers["Content-Security-Policy"] = $"{ContentPolicy}; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'";
        return nonce;
    }
}
