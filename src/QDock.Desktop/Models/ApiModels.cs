using System;
using System.Collections.Generic;

namespace QDock.Desktop.Models;

public enum RuntimeMode
{
    UserModeBuild = 0,
    SystemModeDesktop = 1
}

public enum InstanceStatus
{
    Pending = 0,
    Provisioning = 1,
    Starting = 2,
    Running = 3,
    Stopping = 4,
    Stopped = 5,
    Destroyed = 6,
    Error = 7
}

public enum BuildJobStatus
{
    Pending = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Cancelled = 4
}

public enum RealtimeConnectionState
{
    Disconnected = 0,
    Reconnecting = 1,
    Connected = 2
}

public enum BackendHostState
{
    Starting = 0,
    Ready = 1,
    Failed = 2,
    Stopped = 3
}

public sealed record DockerHealthInfo(
    bool Connected,
    string Endpoint,
    string? Version,
    string? ApiVersion,
    string? Os,
    string? Arch,
    string? Error);

public sealed record HealthResponse(
    string Status,
    string DataRoot,
    string? LogsDir,
    DockerHealthInfo Docker);

public sealed record ImageTemplateDto(
    string Id,
    string Name,
    string Arch,
    string OsName,
    string OsVersion,
    string? LibcType,
    string? LibcVersion,
    RuntimeMode Mode,
    string ImageRef,
    string ShellPath,
    bool SupportsGui,
    int DefaultCpu,
    long DefaultMemoryMb,
    string? DefaultEntryCmd,
    bool IsEnabled);

public sealed record TemplateStatusResponse(
    string TemplateId,
    RuntimeMode Mode,
    string ImageRef,
    bool Ready,
    string? Detail,
    string? Error,
    string? PullStatus,
    double? PullProgress,
    string? PullMessage,
    string? PullError);

public sealed record TemplatePullAcceptedResponse(
    string TemplateId,
    string ImageRef,
    string Status,
    double Progress,
    string? Message,
    string? Error);

public sealed record InstanceDto(
    string Id,
    string Name,
    string TemplateId,
    RuntimeMode Mode,
    string Arch,
    InstanceStatus Status,
    string? ContainerId,
    int? SshHostPort,
    int? VncHostPort,
    int? QmpHostPort,
    int CpuCores,
    long MemoryMb,
    DateTimeOffset LastActiveAt,
    string? LastError,
    DateTimeOffset CreatedAt,
    string ArtifactHostPath,
    ImageTemplateDto? Template);

public sealed record CreateInstanceRequest(
    string TemplateId,
    string? Name = null,
    int? CpuCores = null,
    long? MemoryMb = null,
    string? SourceHostPath = null,
    string? ArtifactJobId = null);

public sealed record ArtifactDto(
    string Id,
    string BuildJobId,
    string Arch,
    string FileName,
    string RelativePath,
    long SizeBytes,
    string Sha256,
    DateTimeOffset CreatedAt,
    string DownloadUrl);

public sealed record BuildJobDto(
    string Id,
    string? InstanceId,
    string TemplateId,
    string Arch,
    string SourcePath,
    string Command,
    BuildJobStatus Status,
    int? ExitCode,
    string? LogFilePath,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    int ArtifactCount,
    ImageTemplateDto? Template,
    IReadOnlyList<ArtifactDto>? Artifacts = null);

public sealed record CreateBuildJobRequest(
    string TemplateId,
    string Command,
    string? SourcePath = null,
    int? CpuCores = null,
    long? MemoryMb = null);

public sealed record BuildLogsResponse(
    string JobId,
    BuildJobStatus Status,
    IReadOnlyList<string> Lines,
    bool Truncated);

public sealed record InstanceSnapshotDto(
    string Id,
    string InstanceId,
    string SnapshotName,
    string? Description,
    DateTimeOffset CreatedAt);

public sealed record CreateSnapshotRequest(
    string SnapshotName,
    string? Description = null);

public sealed record RollbackSnapshotResponse(
    InstanceDto Instance,
    InstanceSnapshotDto Snapshot,
    string? VmStatus,
    bool Paused,
    string Message);

public sealed record ResetInstanceResponse(
    InstanceDto Instance,
    int ClearedSnapshots,
    bool CanRestart,
    string Message);

public sealed record InstanceStatusChangedEvent(
    string InstanceId,
    InstanceStatus Status,
    string? Message);

public sealed record TemplatePullProgressEvent(
    string TemplateId,
    string Status,
    double Progress,
    string? Message);

public sealed record BuildLogReceivedEvent(
    string JobId,
    string Line);

public sealed record BuildJobStatusChangedEvent(
    string JobId,
    BuildJobStatus Status,
    int? ExitCode,
    int ArtifactCount,
    string? Message);

public sealed record SerialLogReceivedEvent(
    string InstanceId,
    string Line);

public sealed record HostMetricsUpdatedEvent(
    double CpuUsage,
    double MemUsedMb,
    double MemTotalMb);

/// <summary>终端 WebSocket 的窗口尺寸同步消息（type="resize"）。</summary>
public sealed record TerminalResizeMessage(string Type, int Cols, int Rows)
{
    public static TerminalResizeMessage Create(int cols, int rows) => new("resize", cols, rows);
}

public static class StatusDisplay
{
    public static string Label(InstanceStatus status) => status switch
    {
        InstanceStatus.Pending => "Pending",
        InstanceStatus.Provisioning => "Provisioning",
        InstanceStatus.Starting => "Starting",
        InstanceStatus.Running => "Running",
        InstanceStatus.Stopping => "Stopping",
        InstanceStatus.Stopped => "Stopped",
        InstanceStatus.Destroyed => "Destroyed",
        InstanceStatus.Error => "Error",
        _ => "Unknown"
    };

    public static string Label(BuildJobStatus status) => status switch
    {
        BuildJobStatus.Pending => "Pending",
        BuildJobStatus.Running => "Running",
        BuildJobStatus.Succeeded => "Succeeded",
        BuildJobStatus.Failed => "Failed",
        BuildJobStatus.Cancelled => "Cancelled",
        _ => "Unknown"
    };

    public static bool IsActive(BuildJobStatus status) =>
        status is BuildJobStatus.Pending or BuildJobStatus.Running;

    public static bool CanDestroy(InstanceStatus status) =>
        status is InstanceStatus.Starting or InstanceStatus.Running or InstanceStatus.Stopped or InstanceStatus.Error;

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024d;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024d;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024d:F2} GB";
    }

    public static string ShortSha256(string sha256) =>
        sha256.Length <= 16 ? sha256 : $"{sha256[..12]}…{sha256[^4..]}";

    public static string FormatDuration(DateTimeOffset start, DateTimeOffset? end, DateTimeOffset now)
    {
        var elapsed = (end ?? now) - start;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        return elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}h{elapsed.Minutes:D2}m{elapsed.Seconds:D2}s"
            : elapsed.TotalMinutes >= 1
                ? $"{elapsed.Minutes}m{elapsed.Seconds:D2}s"
                : $"{elapsed.TotalSeconds:F1}s";
    }
}
