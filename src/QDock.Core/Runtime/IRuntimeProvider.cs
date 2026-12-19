using QDock.Core.Domain;

namespace QDock.Core.Runtime;

public sealed record InstanceSpec(
    string InstanceId,
    string Arch,
    string ImageRef,
    RuntimeMode Mode,
    int CpuCores,
    long MemoryMb,
    string? SourceHostPath,
    string? ArtifactHostPath,
    string? OverlayHostPath,
    string? EntryCommand
);

public sealed record RuntimeEndpoint(
    string ContainerId,
    int? SshHostPort,
    int? VncHostPort,
    int? QmpHostPort
);

public interface IRuntimeProvider
{
    RuntimeMode SupportedMode { get; }
    Task EnsureEnvironmentAsync(string arch, CancellationToken ct = default);
    Task<RuntimeEndpoint> StartAsync(InstanceSpec spec, CancellationToken ct = default);
    Task<bool> StartExistingAsync(RuntimeEndpoint endpoint, CancellationToken ct = default);
    Task<bool> ProbeReadyAsync(RuntimeEndpoint endpoint, CancellationToken ct = default);
    Task StopAsync(RuntimeEndpoint endpoint, bool graceful, CancellationToken ct = default);
    Task DestroyAsync(RuntimeEndpoint endpoint, CancellationToken ct = default);
}

public interface ISnapshotCapableProvider : IRuntimeProvider
{
    Task CreateSnapshotAsync(RuntimeEndpoint endpoint, string snapshotName, CancellationToken ct = default);
    Task RollbackSnapshotAsync(RuntimeEndpoint endpoint, string snapshotName, CancellationToken ct = default);
}
