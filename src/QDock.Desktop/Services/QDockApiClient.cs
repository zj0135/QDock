using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QDock.Desktop.Models;

namespace QDock.Desktop.Services;

public sealed class QDockApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class QDockApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly BackendHostService _host;

    public QDockApiClient(BackendHostService host)
    {
        _host = host;
    }

    public string BaseUrl => _host.BaseUrl;
    public string SessionToken => _host.SessionToken;

    public void UpdateExternalToken(string token) => _host.UpdateSessionToken(token);

    public Task<HealthResponse> GetHealthAsync(CancellationToken ct = default) =>
        SendAsync<HealthResponse>(HttpMethod.Get, "/api/health", null, ct);

    public Task<List<ImageTemplateDto>> GetTemplatesAsync(string? arch = null, CancellationToken ct = default)
    {
        var query = string.IsNullOrWhiteSpace(arch) ? "" : $"?arch={Uri.EscapeDataString(arch)}";
        return SendAsync<List<ImageTemplateDto>>(HttpMethod.Get, $"/api/templates{query}", null, ct);
    }

    public Task<TemplateStatusResponse> GetTemplateStatusAsync(string id, CancellationToken ct = default) =>
        SendAsync<TemplateStatusResponse>(HttpMethod.Get, $"/api/templates/{Uri.EscapeDataString(id)}/status", null, ct);

    public Task<TemplatePullAcceptedResponse> PullTemplateAsync(string id, CancellationToken ct = default) =>
        SendAsync<TemplatePullAcceptedResponse>(HttpMethod.Post, $"/api/templates/{Uri.EscapeDataString(id)}/pull", null, ct);

    public Task<List<InstanceDto>> GetInstancesAsync(CancellationToken ct = default) =>
        SendAsync<List<InstanceDto>>(HttpMethod.Get, "/api/instances", null, ct);

    public Task<InstanceDto> CreateInstanceAsync(CreateInstanceRequest payload, CancellationToken ct = default) =>
        SendAsync<InstanceDto>(HttpMethod.Post, "/api/instances", payload, ct);

    public Task<InstanceDto> StartInstanceAsync(string id, CancellationToken ct = default) =>
        SendAsync<InstanceDto>(HttpMethod.Post, $"/api/instances/{Uri.EscapeDataString(id)}/start", null, ct);

    public Task<InstanceDto> StopInstanceAsync(string id, bool force = false, CancellationToken ct = default) =>
        SendAsync<InstanceDto>(HttpMethod.Post, $"/api/instances/{Uri.EscapeDataString(id)}/stop?force={force.ToString().ToLowerInvariant()}", null, ct);

    public Task DestroyInstanceAsync(string id, CancellationToken ct = default) =>
        SendNoContentAsync(HttpMethod.Delete, $"/api/instances/{Uri.EscapeDataString(id)}", ct);

    public Task<List<InstanceSnapshotDto>> GetSnapshotsAsync(string instanceId, CancellationToken ct = default) =>
        SendAsync<List<InstanceSnapshotDto>>(HttpMethod.Get, $"/api/instances/{Uri.EscapeDataString(instanceId)}/snapshots", null, ct);

    public Task<InstanceSnapshotDto> CreateSnapshotAsync(string instanceId, CreateSnapshotRequest payload, CancellationToken ct = default) =>
        SendAsync<InstanceSnapshotDto>(HttpMethod.Post, $"/api/instances/{Uri.EscapeDataString(instanceId)}/snapshots", payload, ct);

    public Task<RollbackSnapshotResponse> RollbackSnapshotAsync(string instanceId, string snapshotName, CancellationToken ct = default) =>
        SendAsync<RollbackSnapshotResponse>(
            HttpMethod.Post,
            $"/api/instances/{Uri.EscapeDataString(instanceId)}/snapshots/{Uri.EscapeDataString(snapshotName)}/rollback",
            null,
            ct);

    public Task<ResetInstanceResponse> ResetInstanceAsync(string instanceId, CancellationToken ct = default) =>
        SendAsync<ResetInstanceResponse>(HttpMethod.Post, $"/api/instances/{Uri.EscapeDataString(instanceId)}/reset", null, ct);

    public Task<List<BuildJobDto>> GetBuildsAsync(CancellationToken ct = default) =>
        SendAsync<List<BuildJobDto>>(HttpMethod.Get, "/api/builds", null, ct);

    public Task<BuildJobDto> GetBuildAsync(string id, CancellationToken ct = default) =>
        SendAsync<BuildJobDto>(HttpMethod.Get, $"/api/builds/{Uri.EscapeDataString(id)}", null, ct);

    public Task<BuildJobDto> CreateBuildAsync(CreateBuildJobRequest payload, CancellationToken ct = default) =>
        SendAsync<BuildJobDto>(HttpMethod.Post, "/api/builds", payload, ct);

    public Task<BuildLogsResponse> GetBuildLogsAsync(string id, int tail = 2000, CancellationToken ct = default) =>
        SendAsync<BuildLogsResponse>(HttpMethod.Get, $"/api/builds/{Uri.EscapeDataString(id)}/logs?tail={tail}", null, ct);

    public Task CancelBuildAsync(string id, CancellationToken ct = default) =>
        SendNoContentAsync(HttpMethod.Post, $"/api/builds/{Uri.EscapeDataString(id)}/cancel", ct);

    public Task<List<ArtifactDto>> GetArtifactsAsync(string? arch = null, string? buildJobId = null, CancellationToken ct = default)
    {
        var query = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(arch)) query.Add($"arch={Uri.EscapeDataString(arch.Trim())}");
        if (!string.IsNullOrWhiteSpace(buildJobId)) query.Add($"buildJobId={Uri.EscapeDataString(buildJobId.Trim())}");
        var suffix = query.Count > 0 ? "?" + string.Join('&', query) : "";
        return SendAsync<List<ArtifactDto>>(HttpMethod.Get, $"/api/artifacts{suffix}", null, ct);
    }

    public async Task DownloadArtifactToStreamAsync(string artifactId, Stream destination, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, $"/api/artifacts/{Uri.EscapeDataString(artifactId)}/download", null);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        await using var source = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await source.CopyToAsync(destination, ct).ConfigureAwait(false);
    }

    public Uri BuildTtyWsUri(string instanceId) => BuildWsUri($"/ws/tty/{Uri.EscapeDataString(instanceId)}");
    public Uri BuildVncWsUri(string instanceId) => BuildWsUri($"/ws/vnc/{Uri.EscapeDataString(instanceId)}");

    private Uri BuildWsUri(string path)
    {
        var builder = new UriBuilder(_host.BaseUrl);
        builder.Scheme = string.Equals(builder.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        builder.Path = path;
        if (!string.IsNullOrWhiteSpace(_host.SessionToken))
        {
            builder.Query = $"token={Uri.EscapeDataString(_host.SessionToken)}";
        }
        return builder.Uri;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath, object? body)
    {
        var req = new HttpRequestMessage(method, $"{_host.BaseUrl}{relativePath}");
        if (!string.IsNullOrWhiteSpace(_host.SessionToken))
        {
            req.Headers.TryAddWithoutValidation("X-QDock-Token", _host.SessionToken);
        }
        if (body is not null)
        {
            req.Content = JsonContent.Create(body, options: JsonOptions);
        }
        return req;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string relativePath, object? body, CancellationToken ct)
    {
        using var req = CreateRequest(method, relativePath, body);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        var result = await resp.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
        return result ?? throw new InvalidOperationException($"响应体为空: {relativePath}");
    }

    private async Task SendNoContentAsync(HttpMethod method, string relativePath, CancellationToken ct)
    {
        using var req = CreateRequest(method, relativePath, null);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;

        string message = $"HTTP {(int)resp.StatusCode}";
        try
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text))
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String)
                    message = detail.GetString() ?? message;
                else if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                    message = err.GetString() ?? message;
                else if (root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
                    message = title.GetString() ?? message;
            }
        }
        catch (JsonException)
        {
            // 非 JSON 错误响应保留 HTTP 状态文本
        }

        throw new QDockApiException((int)resp.StatusCode, message);
    }

    public void Dispose() => _http.Dispose();
}
