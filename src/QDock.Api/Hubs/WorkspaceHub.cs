using Microsoft.AspNetCore.SignalR;
using QDock.Core.Domain;

namespace QDock.Api.Hubs;

/// <summary>
/// 工作区实时事件通道（/hubs/workspace）。服务端仅通过 IHubContext 推送事件，客户端无需调用 Hub 方法。
/// 协议约定：所有事件均以单个 camelCase JSON DTO 对象推送，枚举字段（如 InstanceStatus）按整数序列化，与 web/src/types.ts 保持一致。
/// </summary>
public sealed class WorkspaceHub : Hub
{
}

public static class WorkspaceEvents
{
    public const string InstanceStatusChanged = nameof(InstanceStatusChanged);
    public const string TemplatePullProgress = nameof(TemplatePullProgress);
    public const string BuildLogReceived = nameof(BuildLogReceived);
    public const string BuildJobStatusChanged = nameof(BuildJobStatusChanged);
    public const string SerialLogReceived = nameof(SerialLogReceived);
    public const string HostMetricsUpdated = nameof(HostMetricsUpdated);
}

public sealed record InstanceStatusChangedEvent(string InstanceId, InstanceStatus Status, string? Message);

public sealed record TemplatePullProgressEvent(string TemplateId, string Status, double Progress, string? Message);

public sealed record BuildLogReceivedEvent(string JobId, string Line);

public sealed record BuildJobStatusChangedEvent(
    string JobId,
    BuildJobStatus Status,
    int? ExitCode,
    int ArtifactCount,
    string? Message);

public sealed record SerialLogReceivedEvent(string InstanceId, string Line);

public sealed record HostMetricsUpdatedEvent(double CpuUsage, double MemUsedMb, double MemTotalMb);
