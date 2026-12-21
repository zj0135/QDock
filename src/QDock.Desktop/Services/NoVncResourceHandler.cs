using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.WebView;

namespace QDock.Desktop.Services;

/// <summary>
/// 离线托管 Assets/novnc 资源（app://qdock/novnc/index.html），防止路径穿越并确保 ES Module MIME 正确。
/// </summary>
public sealed class NoVncResourceHandler : WebResourceHandler
{
    public static readonly Uri IndexUri = new("app://qdock/novnc/index.html");

    private readonly string _assetsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets"));

    public override async Task<WebResourceResponse?> HandleAsync(WebResourceRequest request, CancellationToken ct)
    {
        if (!WebResourceMimeTypes.TryExtractSafeRelativePath(request.Uri, "novnc/index.html", out string relPath))
        {
            return WebResourceResponse.FromText("Forbidden", statusCode: 403);
        }

        // 统一按平台路径分隔符解析，避免跨平台硬编码 / 或 \
        var segments = relPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var fullPath = _assetsRoot;
        foreach (var seg in segments)
        {
            fullPath = Path.Combine(fullPath, seg);
        }

        fullPath = Path.GetFullPath(fullPath);
        if (!fullPath.StartsWith(_assetsRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return WebResourceResponse.FromText("Forbidden", statusCode: 403);
        }

        if (!File.Exists(fullPath))
        {
            return WebResourceResponse.NotFound();
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
        var mime = ResolveMimeType(fullPath);
        return WebResourceResponse.FromBytes(bytes, mime);
    }

    private static string ResolveMimeType(string filePath) => Path.GetExtension(filePath).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".txt" => "text/plain; charset=utf-8",
        _ => "application/octet-stream"
    };
}
