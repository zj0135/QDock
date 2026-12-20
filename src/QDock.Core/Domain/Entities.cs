namespace QDock.Core.Domain;

public sealed class ImageTemplate
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Arch { get; set; } = string.Empty;
    public string OsName { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
    public string? LibcType { get; set; }
    public string? LibcVersion { get; set; }
    public RuntimeMode Mode { get; set; }
    public string ImageRef { get; set; } = string.Empty;
    public string ShellPath { get; set; } = "/bin/bash";
    public bool SupportsGui { get; set; }
    public int DefaultCpu { get; set; } = 2;
    public long DefaultMemoryMb { get; set; } = 2048;
    public string? DefaultEntryCmd { get; set; }
    public bool IsEnabled { get; set; } = true;
}

public sealed class Instance
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TemplateId { get; set; } = string.Empty;
    public RuntimeMode Mode { get; set; }
    public string Arch { get; set; } = string.Empty;
    public InstanceStatus Status { get; set; } = InstanceStatus.Pending;
    public string? ContainerId { get; set; }
    public int? SshHostPort { get; set; }
    public int? VncHostPort { get; set; }
    public int? QmpHostPort { get; set; }
    public string? OverlayPath { get; set; }
    public string? ArtifactHostPath { get; set; }
    public int CpuCores { get; set; } = 2;
    public long MemoryMb { get; set; } = 2048;
    public DateTimeOffset LastActiveAt { get; set; } = DateTimeOffset.UtcNow;
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Optimistic concurrency token for state machine transitions in SQLite.
    /// </summary>
    public int RowVersion { get; set; }

    public ImageTemplate? Template { get; set; }
    public List<InstanceSnapshot> Snapshots { get; set; } = [];
}

public sealed class InstanceSnapshot
{
    public string Id { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public string SnapshotName { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Instance? Instance { get; set; }
}

public sealed class BuildJob
{
    public string Id { get; set; } = string.Empty;
    public string? InstanceId { get; set; }
    public string TemplateId { get; set; } = string.Empty;
    public string Arch { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public BuildJobStatus Status { get; set; } = BuildJobStatus.Pending;
    public int? ExitCode { get; set; }
    public string? LogFilePath { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }

    public ImageTemplate? Template { get; set; }
    public List<Artifact> Artifacts { get; set; } = [];
}

public sealed class Artifact
{
    public string Id { get; set; } = string.Empty;
    public string BuildJobId { get; set; } = string.Empty;
    public string Arch { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public BuildJob? BuildJob { get; set; }
}
