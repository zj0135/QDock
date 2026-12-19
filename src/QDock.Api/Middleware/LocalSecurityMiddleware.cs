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
        var isProtectedPath = path.StartsWithSegments("/api") || path.StartsWithSegments("/ws");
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

        // 2. Validate lightweight session token when configured (except /api/health).
        if (!string.IsNullOrWhiteSpace(_options.SessionToken) &&
            !path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
        {
            var provided = context.Request.Headers["X-QDock-Token"].FirstOrDefault()
                ?? context.Request.Query["token"].FirstOrDefault();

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

        var selfOrigin = $"{request.Scheme}://{request.Host}".TrimEnd('/');
        if (origin.Equals(selfOrigin, StringComparison.OrdinalIgnoreCase))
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
