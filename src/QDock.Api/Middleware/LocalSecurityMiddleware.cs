using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;

namespace QDock.Api.Middleware;

public sealed class LocalSecurityMiddleware(RequestDelegate next, IOptions<QDockOptions> options)
{
    private readonly QDockOptions _options = options.Value;

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        var isProtectedPath =
            path.StartsWithSegments("/api") ||
            path.StartsWithSegments("/ws") ||
            path.StartsWithSegments("/hubs");
        if (!isProtectedPath)
        {
            await next(context);
            return;
        }

        // 1. Validate Origin header when present (blocks browser-based CSWSH / cross-origin abuse).
        if (context.Request.Headers.TryGetValue("Origin", out var originValues))
        {
            var origin = originValues.ToString().TrimEnd('/');
            if (!IsOriginAllowed(origin, context.Request))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "Origin not allowed." });
                return;
            }
        }

        // 2. Validate the session token (always configured: either explicit or generated at startup).
        if (!string.IsNullOrWhiteSpace(_options.SessionToken) &&
            !path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
        {
            // SignalR JS 客户端通过 accessTokenFactory 在 WebSocket 上附加 access_token 查询参数，
            // 在 HTTP 协商请求上使用 Authorization: Bearer；同时保留 X-QDock-Token 与 token 查询参数。
            var provided = context.Request.Headers["X-QDock-Token"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(provided))
            {
                provided = context.Request.Query["token"].FirstOrDefault();
            }
            if (string.IsNullOrWhiteSpace(provided))
            {
                provided = context.Request.Query["access_token"].FirstOrDefault();
            }
            if (string.IsNullOrWhiteSpace(provided))
            {
                var authorization = context.Request.Headers.Authorization.FirstOrDefault();
                if (authorization is not null &&
                    authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    provided = authorization["Bearer ".Length..].Trim();
                }
            }

            if (!FixedTimeEquals(provided, _options.SessionToken))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "Invalid or missing session token." });
                return;
            }
        }

        await next(context);
    }

    private bool IsOriginAllowed(string origin, HttpRequest request)
    {
        if (string.IsNullOrEmpty(origin))
        {
            return false;
        }

        // Same-origin is only trusted when the Host header points at a loopback address.
        // This prevents DNS rebinding from turning an attacker-controlled domain into "self".
        var selfOrigin = $"{request.Scheme}://{request.Host}".TrimEnd('/');
        if (IsLoopbackHost(request.Host.Host) &&
            origin.Equals(selfOrigin, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var allowed in _options.AllowedOrigins)
        {
            if (origin.Equals(allowed.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var candidate = host.Trim('[', ']');
        return IPAddress.TryParse(candidate, out var address) && IPAddress.IsLoopback(address);
    }

    private static bool FixedTimeEquals(string? a, string b)
    {
        if (string.IsNullOrEmpty(a))
        {
            return false;
        }

        var bytesA = Encoding.UTF8.GetBytes(a);
        var bytesB = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }
}
