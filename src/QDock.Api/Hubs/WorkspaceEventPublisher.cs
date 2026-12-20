using Microsoft.AspNetCore.SignalR;
using QDock.Core.Domain;
using QDock.Core.Orchestration;

namespace QDock.Api.Hubs;

/// <summary>
/// SignalR 事件统一发布入口：状态机、镜像拉取服务及后续 T2.2/T4.2 均通过这里广播事件。
/// </summary>
public sealed class WorkspaceEventPublisher(IHubContext<WorkspaceHub> hub, ILogger<WorkspaceEventPublisher> logger)
    : IInstanceStateNotifier, ISerialLogNotifier, IHostMetricsNotifier
{
    public Task InstanceStatusChangedAsync(
        string instanceId,
        InstanceStatus status,
        string? message,
        CancellationToken ct = default) =>
        SendAsync(
            WorkspaceEvents.InstanceStatusChanged,
            new InstanceStatusChangedEvent(instanceId, status, message),
            ct);

    public Task TemplatePullProgressAsync(
        string templateId,
        string status,
        double progress,
        string? message,
        CancellationToken ct = default) =>
        SendAsync(
            WorkspaceEvents.TemplatePullProgress,
            new TemplatePullProgressEvent(templateId, status, progress, message),
            ct);

    public Task BuildLogReceivedAsync(string jobId, string line, CancellationToken ct = default) =>
        SendAsync(
            WorkspaceEvents.BuildLogReceived,
            new BuildLogReceivedEvent(jobId, line),
            ct);

    public Task BuildJobStatusChangedAsync(
        string jobId,
        BuildJobStatus status,
        int? exitCode,
        int artifactCount,
        string? message,
        CancellationToken ct = default) =>
        SendAsync(
            WorkspaceEvents.BuildJobStatusChanged,
            new BuildJobStatusChangedEvent(jobId, status, exitCode, artifactCount, message),
            ct);

    public Task SerialLogReceivedAsync(string instanceId, string line, CancellationToken ct = default) =>
        SendAsync(
            WorkspaceEvents.SerialLogReceived,
            new SerialLogReceivedEvent(instanceId, line),
            ct);

    public Task HostMetricsUpdatedAsync(
        double cpuUsage,
        double memUsedMb,
        double memTotalMb,
        CancellationToken ct = default) =>
        SendAsync(
            WorkspaceEvents.HostMetricsUpdated,
            new HostMetricsUpdatedEvent(cpuUsage, memUsedMb, memTotalMb),
            ct);

    private async Task SendAsync<T>(string eventName, T payload, CancellationToken ct)
    {
        try
        {
            await hub.Clients.All.SendAsync(eventName, payload, ct);
        }
        catch (OperationCanceledException)
        {
            // 调用方取消（如应用停止）时忽略广播失败。
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to broadcast SignalR event {EventName}", eventName);
        }
    }
}
