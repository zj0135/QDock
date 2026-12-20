using QDock.Core.Configuration;
using QDock.Core.Domain;

namespace QDock.Api.Endpoints;

public sealed record TemplateResponse(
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
    bool IsEnabled)
{
    public static TemplateResponse From(ImageTemplate template) => new(
        template.Id,
        template.Name,
        template.Arch,
        template.OsName,
        template.OsVersion,
        template.LibcType,
        template.LibcVersion,
        template.Mode,
        template.ImageRef,
        template.ShellPath,
        template.SupportsGui,
        template.DefaultCpu,
        template.DefaultMemoryMb,
        template.DefaultEntryCmd,
        template.IsEnabled);
}

public sealed record TemplatePullAcceptedResponse(
    string TemplateId,
    string ImageRef,
    string Status,
    double Progress,
    string? Message,
    string? Error);

public sealed record InstanceResponse(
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
    TemplateResponse? Template)
{
    public static InstanceResponse From(Instance instance, QDockOptions options, ImageTemplate? template = null)
    {
        var resolvedTemplate = template ?? instance.Template;
        return new(
            instance.Id,
            instance.Name,
            instance.TemplateId,
            instance.Mode,
            instance.Arch,
            instance.Status,
            instance.ContainerId,
            instance.SshHostPort,
            instance.VncHostPort,
            instance.QmpHostPort,
            instance.CpuCores,
            instance.MemoryMb,
            instance.LastActiveAt,
            instance.LastError,
            instance.CreatedAt,
            string.IsNullOrWhiteSpace(instance.ArtifactHostPath)
                ? Path.Combine(options.ArtifactsDir, instance.Id)
                : instance.ArtifactHostPath,
            resolvedTemplate is null ? null : TemplateResponse.From(resolvedTemplate));
    }
}

public sealed record ArtifactResponse(
    string Id,
    string BuildJobId,
    string Arch,
    string FileName,
    string RelativePath,
    long SizeBytes,
    string Sha256,
    DateTimeOffset CreatedAt,
    string DownloadUrl)
{
    public static ArtifactResponse From(Artifact artifact) => new(
        artifact.Id,
        artifact.BuildJobId,
        artifact.Arch,
        artifact.FileName,
        artifact.RelativePath,
        artifact.SizeBytes,
        artifact.Sha256,
        artifact.CreatedAt,
        $"/api/artifacts/{artifact.Id}/download");
}

public sealed record BuildJobResponse(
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
    TemplateResponse? Template,
    IReadOnlyList<ArtifactResponse>? Artifacts = null)
{
    public static BuildJobResponse From(
        BuildJob job,
        int artifactCount,
        ImageTemplate? template = null,
        IReadOnlyList<ArtifactResponse>? artifacts = null)
    {
        var resolvedTemplate = template ?? job.Template;
        return new(
            job.Id,
            job.InstanceId,
            job.TemplateId,
            job.Arch,
            job.SourcePath,
            job.Command,
            job.Status,
            job.ExitCode,
            job.LogFilePath,
            job.StartedAt,
            job.FinishedAt,
            artifactCount,
            resolvedTemplate is null ? null : TemplateResponse.From(resolvedTemplate),
            artifacts);
    }
}

public sealed record BuildLogsResponse(
    string JobId,
    BuildJobStatus Status,
    IReadOnlyList<string> Lines,
    bool Truncated);

public sealed record CreateSnapshotRequest(
    string? SnapshotName = null,
    string? Description = null);

public sealed record SnapshotResponse(
    string Id,
    string InstanceId,
    string SnapshotName,
    string? Description,
    DateTimeOffset CreatedAt)
{
    public static SnapshotResponse From(InstanceSnapshot snapshot) => new(
        snapshot.Id,
        snapshot.InstanceId,
        snapshot.SnapshotName,
        snapshot.Description,
        snapshot.CreatedAt);
}

public sealed record RollbackSnapshotResponse(
    InstanceResponse Instance,
    SnapshotResponse Snapshot,
    string? VmStatus,
    bool Paused,
    string Message);

public sealed record ResetInstanceResponse(
    InstanceResponse Instance,
    int ClearedSnapshots,
    bool CanRestart,
    string Message);
