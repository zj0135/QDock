using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;
using QDock.Core.Domain;
using QDock.Core.Runtime;

namespace QDock.Runtime.Docker;

/// <summary>
/// 快照/回滚操作失败异常；IsUnsupported 为 true 时表示底层架构/固件（如 UEFI pflash）不支持在线快照。
/// </summary>
public sealed class SnapshotOperationException(
    string message,
    bool isUnsupported = false,
    Exception? innerException = null) : InvalidOperationException(message, innerException)
{
    public bool IsUnsupported { get; } = isUnsupported;
}

/// <summary>
/// 系统级 QEMU 桌面轨道：以 linux/amd64 的 qdock/qemu-runner 容器运行异构 QEMU 虚拟机（非特权、无 binfmt/KVM 依赖），
/// 动态映射 127.0.0.1 回环端口（5900 VNC / 22 SSH 转发 / 4444 QMP），并通过 QMP 与 Docker 完成优雅关机、在线快照与清理。
/// </summary>
public sealed partial class DockerQemuSystemProvider(
    IDockerClient dockerClient,
    Qcow2DiskService diskService,
    QmpClient qmpClient,
    IOptions<QDockOptions> options,
    ILogger<DockerQemuSystemProvider> logger) : ISnapshotCapableProvider
{
    private const string QemuRunnerPlatform = "linux/amd64";
    private const string ContainerVncPort = "5900/tcp";
    private const string ContainerSshPort = "22/tcp";
    private const string ContainerQmpPort = "4444/tcp";
    private const int GracefulShutdownTimeoutSeconds = 30;
    private const int DockerStopWaitBeforeKillSeconds = 10;
    private static readonly TimeSpan SnapshotCommandTimeout = TimeSpan.FromSeconds(120);

    private static readonly HashSet<string> SupportedArchitectures =
        new(StringComparer.Ordinal) { "arm64", "riscv64", "mips64le", "loong64" };

    public static bool IsArchitectureSupported(string arch) =>
        SupportedArchitectures.Contains(ArchitectureNormalizer.Normalize(arch));

    private static readonly HashSet<string> UnhealthyVmStatuses =
        new(StringComparer.OrdinalIgnoreCase) { "shutdown", "internal-error", "io-error", "guest-panicked" };

    private static readonly string[] UnsupportedSnapshotHints =
    [
        "pflash",
        "does not support snapshots",
        "no block device can accept snapshots",
        "is not writable",
        "not supported"
    ];

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotNameRegex();

    public static bool IsValidSnapshotName(string? snapshotName) =>
        !string.IsNullOrEmpty(snapshotName) && SnapshotNameRegex().IsMatch(snapshotName);

    public static string ValidateSnapshotName(string? snapshotName)
    {
        if (!IsValidSnapshotName(snapshotName))
        {
            throw new ArgumentException(
                "Invalid snapshot name. Must be 1-64 ASCII characters matching [A-Za-z0-9._-] and start with a letter or digit.",
                nameof(snapshotName));
        }

        return snapshotName!;
    }

    private readonly QDockOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, string> _overlayPathsByContainerId = new(StringComparer.Ordinal);

    public RuntimeMode SupportedMode => RuntimeMode.SystemModeDesktop;

    public async Task EnsureEnvironmentAsync(string arch, CancellationToken ct = default)
    {
        var normalizedArch = ArchitectureNormalizer.Normalize(arch);
        if (!SupportedArchitectures.Contains(normalizedArch))
        {
            throw new NotSupportedException(
                $"System-mode desktop track does not support architecture '{normalizedArch}' yet. " +
                "Supported architectures: arm64, riscv64, mips64le, loong64.");
        }

        var imageRef = _options.QemuRunnerImage;
        if (await ImageExistsAsync(imageRef, ct))
        {
            return;
        }

        var resolvedRef = ResolveImageRef(imageRef);
        logger.LogInformation(
            "QEMU runner image {ImageRef} not found locally; pulling {ResolvedRef} for platform {Platform}",
            imageRef, resolvedRef, QemuRunnerPlatform);

        try
        {
            var (fromImage, tag) = SplitImageRef(resolvedRef);
            await dockerClient.Images.CreateImageAsync(
                new ImagesCreateParameters
                {
                    FromImage = fromImage,
                    Tag = tag,
                    Platform = QemuRunnerPlatform
                },
                authConfig: null,
                progress: new Progress<JSONMessage>(),
                cancellationToken: ct);

            if (!string.Equals(resolvedRef, imageRef, StringComparison.Ordinal) &&
                !imageRef.Contains('@'))
            {
                // 通过 RegistryMirror 拉取后回打原始本地标签，确保容器统一使用 QDock:QemuRunnerImage。
                var (repository, localTag) = SplitImageRef(imageRef);
                await dockerClient.Images.TagImageAsync(
                    resolvedRef,
                    new ImageTagParameters { RepositoryName = repository, Tag = localTag },
                    ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"QEMU runner image '{imageRef}' is not available locally and could not be pulled: {ex.Message}. " +
                "Build it locally with 'docker build --platform linux/amd64 -t qdock/qemu-runner:latest docker/qemu-runner' " +
                "or configure 'QDock:QemuRunnerImage'.",
                ex);
        }

        if (!await ImageExistsAsync(imageRef, ct))
        {
            throw new InvalidOperationException(
                $"QEMU runner image '{imageRef}' is still unavailable after pulling. " +
                "Build it locally with 'docker build --platform linux/amd64 -t qdock/qemu-runner:latest docker/qemu-runner' " +
                "or configure 'QDock:QemuRunnerImage'.");
        }
    }

    public async Task<RuntimeEndpoint> StartAsync(InstanceSpec spec, CancellationToken ct = default)
    {
        await EnsureEnvironmentAsync(spec.Arch, ct);
        var normalizedArch = ArchitectureNormalizer.Normalize(spec.Arch);

        // 1. 校验基础盘逻辑相对路径（防路径穿越）并确认宿主机文件存在。
        var baseImage = diskService.ResolveBaseImage(spec.ImageRef);
        if (!File.Exists(baseImage.HostPath))
        {
            throw new FileNotFoundException(
                $"Base QCOW2 image '{spec.ImageRef}' was not found at '{baseImage.HostPath}'. " +
                $"Place the base image under '{Path.GetFullPath(_options.BaseImagesDir)}' before creating a system-mode instance.",
                baseImage.HostPath);
        }

        // 2. 解析差分盘路径并派生（已存在则复用）。
        var overlayHostPath = string.IsNullOrWhiteSpace(spec.OverlayHostPath)
            ? Path.Combine(_options.OverlaysDir, $"{spec.InstanceId}.qcow2")
            : Path.GetFullPath(spec.OverlayHostPath);
        Directory.CreateDirectory(Path.GetDirectoryName(overlayHostPath) ?? _options.OverlaysDir);
        var overlayContainerPath = await diskService.EnsureOverlayAsync(
            spec.ImageRef,
            overlayHostPath,
            spec.InstanceId,
            ct);

        // 3. 产物目录（只读挂载到 /artifacts）。
        var artifactHostPath = string.IsNullOrWhiteSpace(spec.ArtifactHostPath)
            ? Path.Combine(_options.ArtifactsDir, spec.InstanceId)
            : Path.GetFullPath(spec.ArtifactHostPath);
        Directory.CreateDirectory(artifactHostPath);
        Directory.CreateDirectory(_options.BaseImagesDir);
        Directory.CreateDirectory(_options.OverlaysDir);

        var createParams = new CreateContainerParameters
        {
            Name = $"qdock-{spec.InstanceId}",
            Image = _options.QemuRunnerImage,
            Platform = QemuRunnerPlatform,
            Env =
            [
                $"TARGET_ARCH={normalizedArch}",
                $"CPU_CORES={spec.CpuCores}",
                $"MEMORY_MB={spec.MemoryMb}",
                "DISPLAY_RES=1280x800",
                $"BASE_IMAGE_PATH={baseImage.ContainerPath}",
                $"DISK_PATH={overlayContainerPath}",
                "ARTIFACT_DIR=/artifacts",
                "ARTIFACT_SHARE_MODE=9p"
            ],
            Tty = false,
            OpenStdin = false,
            Labels = new Dictionary<string, string>
            {
                ["managed-by"] = "qdock",
                ["instance-id"] = spec.InstanceId,
                ["mode"] = "system-desktop",
                ["arch"] = normalizedArch
            },
            ExposedPorts = new Dictionary<string, EmptyStruct>
            {
                [ContainerVncPort] = default,
                [ContainerSshPort] = default,
                [ContainerQmpPort] = default
            },
            HostConfig = new HostConfig
            {
                // 系统级 QEMU 非特权运行，不映射 /dev/kvm；Guest 内存由 QEMU -m 控制，容器侧不设同值硬限制以免自身 OOM。
                Privileged = false,
                AutoRemove = false,
                Mounts =
                [
                    new Mount
                    {
                        Type = "bind",
                        Source = Path.GetFullPath(_options.BaseImagesDir),
                        Target = "/base",
                        ReadOnly = true
                    },
                    new Mount
                    {
                        Type = "bind",
                        Source = Path.GetFullPath(_options.OverlaysDir),
                        Target = "/overlays",
                        ReadOnly = false
                    },
                    new Mount
                    {
                        Type = "bind",
                        Source = artifactHostPath,
                        Target = "/artifacts",
                        ReadOnly = true
                    }
                ],
                PortBindings = new Dictionary<string, IList<PortBinding>>
                {
                    [ContainerVncPort] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "0" }],
                    [ContainerSshPort] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "0" }],
                    [ContainerQmpPort] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "0" }]
                }
            }
        };

        var created = await dockerClient.Containers.CreateContainerAsync(createParams, ct);
        try
        {
            var started = await dockerClient.Containers.StartContainerAsync(
                created.ID,
                new ContainerStartParameters(),
                ct);
            if (!started)
            {
                throw new InvalidOperationException(
                    $"Docker failed to start container {created.ID} for instance {spec.InstanceId}.");
            }

            // 启动后反查 Docker 动态分配的宿主机端口。
            var inspect = await dockerClient.Containers.InspectContainerAsync(created.ID, ct);
            var sshHostPort = RequireMappedHostPort(inspect, ContainerSshPort, $"instance {spec.InstanceId}");
            var vncHostPort = RequireMappedHostPort(inspect, ContainerVncPort, $"instance {spec.InstanceId}");
            var qmpHostPort = RequireMappedHostPort(inspect, ContainerQmpPort, $"instance {spec.InstanceId}");

            _overlayPathsByContainerId[created.ID] = overlayHostPath;

            logger.LogInformation(
                "Started system-mode container {ContainerId} for instance {InstanceId} ({Arch}); allocated 127.0.0.1 ports SSH={SshPort}, VNC={VncPort}, QMP={QmpPort}",
                created.ID, spec.InstanceId, normalizedArch, sshHostPort, vncHostPort, qmpHostPort);

            return new RuntimeEndpoint(created.ID, sshHostPort, vncHostPort, qmpHostPort);
        }
        catch
        {
            await RemoveContainerQuietlyAsync(created.ID);
            await diskService.DeleteOverlayAsync(overlayHostPath);
            throw;
        }
    }

    public async Task<bool> StartExistingAsync(RuntimeEndpoint endpoint, CancellationToken ct = default)
    {
        try
        {
            var started = await dockerClient.Containers.StartContainerAsync(
                endpoint.ContainerId,
                new ContainerStartParameters(),
                ct);
            return started || await ProbeReadyAsync(endpoint, ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task<bool> ProbeReadyAsync(RuntimeEndpoint endpoint, CancellationToken ct = default)
    {
        try
        {
            var inspect = await dockerClient.Containers.InspectContainerAsync(endpoint.ContainerId, ct);
            return inspect.State?.Running == true;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <summary>
    /// 重新 Inspect 容器并读取 Docker 当前分配的宿主机端口（动态端口在 stop/start 后可能变化）。
    /// </summary>
    public async Task<RuntimeEndpoint> RefreshEndpointAsync(RuntimeEndpoint endpoint, CancellationToken ct = default)
    {
        var inspect = await dockerClient.Containers.InspectContainerAsync(endpoint.ContainerId, ct);
        var sshHostPort = RequireMappedHostPort(inspect, ContainerSshPort, $"container {endpoint.ContainerId}");
        var vncHostPort = RequireMappedHostPort(inspect, ContainerVncPort, $"container {endpoint.ContainerId}");
        var qmpHostPort = RequireMappedHostPort(inspect, ContainerQmpPort, $"container {endpoint.ContainerId}");

        logger.LogInformation(
            "Refreshed system-mode container {ContainerId} ports: SSH={SshPort}, VNC={VncPort}, QMP={QmpPort}",
            endpoint.ContainerId, sshHostPort, vncHostPort, qmpHostPort);

        return endpoint with
        {
            SshHostPort = sshHostPort,
            VncHostPort = vncHostPort,
            QmpHostPort = qmpHostPort
        };
    }

    public async Task StopAsync(RuntimeEndpoint endpoint, bool graceful, CancellationToken ct = default)
    {
        if (!graceful)
        {
            await KillContainerIgnoringMissingAsync(endpoint.ContainerId, ct);
            return;
        }

        var qmpSent = false;
        if (endpoint.QmpHostPort is > 0 and var qmpPort)
        {
            try
            {
                await qmpClient.SystemPowerDownAsync(qmpPort, ct);
                qmpSent = true;
                logger.LogInformation(
                    "Sent QMP system_powerdown to container {ContainerId} via 127.0.0.1:{QmpPort}.",
                    endpoint.ContainerId, qmpPort);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "QMP system_powerdown failed for container {ContainerId}; falling back to Docker stop.",
                    endpoint.ContainerId);
            }
        }
        else
        {
            logger.LogWarning(
                "No QMP host port recorded for container {ContainerId}; falling back to Docker stop.",
                endpoint.ContainerId);
        }

        if (qmpSent &&
            await WaitForContainerExitAsync(
                endpoint.ContainerId,
                TimeSpan.FromSeconds(GracefulShutdownTimeoutSeconds),
                ct))
        {
            logger.LogInformation(
                "Container {ContainerId} exited gracefully after QMP system_powerdown.",
                endpoint.ContainerId);
            return;
        }

        if (qmpSent)
        {
            logger.LogWarning(
                "Container {ContainerId} did not exit within {TimeoutSeconds}s after QMP system_powerdown; falling back to Docker stop.",
                endpoint.ContainerId, GracefulShutdownTimeoutSeconds);
        }

        try
        {
            await dockerClient.Containers.StopContainerAsync(
                endpoint.ContainerId,
                new ContainerStopParameters { WaitBeforeKillSeconds = DockerStopWaitBeforeKillSeconds },
                ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotModified)
        {
            // Already stopped or removed.
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Docker stop failed for container {ContainerId}; attempting kill.",
                endpoint.ContainerId);
            await KillContainerIgnoringMissingAsync(endpoint.ContainerId, ct);
        }
    }

    public async Task DestroyAsync(RuntimeEndpoint endpoint, CancellationToken ct = default)
    {
        var overlayHostPath = await TryResolveOverlayPathAsync(endpoint.ContainerId, ct);

        try
        {
            await dockerClient.Containers.RemoveContainerAsync(
                endpoint.ContainerId,
                new ContainerRemoveParameters { Force = true, RemoveVolumes = false },
                ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Already removed.
        }

        _overlayPathsByContainerId.TryRemove(endpoint.ContainerId, out _);

        // 容器移除后 best-effort 清理差分盘；基础盘与 /artifacts 目录保持不变。
        if (!string.IsNullOrWhiteSpace(overlayHostPath))
        {
            await diskService.DeleteOverlayAsync(overlayHostPath);
        }
    }

    public async Task CreateSnapshotAsync(RuntimeEndpoint endpoint, string snapshotName, CancellationToken ct = default)
    {
        var validatedName = ValidateSnapshotName(snapshotName);
        var qmpPort = RequireQmpPort(endpoint);

        var (status, _) = await QueryVmStatusAsync(qmpPort, ct);
        if (status is not null && UnhealthyVmStatuses.Contains(status))
        {
            throw new SnapshotOperationException(
                $"无法创建快照 '{validatedName}'：当前 QEMU 虚拟机处于异常或关机状态（{status}）。");
        }

        try
        {
            await qmpClient.HumanMonitorCommandAsync(qmpPort, $"savevm {validatedName}", SnapshotCommandTimeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            throw WrapSnapshotFailure("创建", validatedName, ex);
        }

        logger.LogInformation(
            "Created QMP snapshot '{SnapshotName}' for container {ContainerId} via 127.0.0.1:{QmpPort}.",
            validatedName, endpoint.ContainerId, qmpPort);
    }

    public Task RollbackSnapshotAsync(RuntimeEndpoint endpoint, string snapshotName, CancellationToken ct = default)
        => RollbackSnapshotWithStatusAsync(endpoint, snapshotName, ct);

    /// <summary>
    /// 回滚至指定快照并返回回滚后的 QEMU 运行状态（status 字段与 running 标志）。
    /// </summary>
    public async Task<(string? VmStatus, bool Running)> RollbackSnapshotWithStatusAsync(
        RuntimeEndpoint endpoint,
        string snapshotName,
        CancellationToken ct = default)
    {
        var validatedName = ValidateSnapshotName(snapshotName);
        var qmpPort = RequireQmpPort(endpoint);

        try
        {
            await qmpClient.HumanMonitorCommandAsync(qmpPort, $"loadvm {validatedName}", SnapshotCommandTimeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            throw WrapSnapshotFailure("回滚", validatedName, ex);
        }

        var (vmStatus, running) = await QueryVmStatusAsync(qmpPort, ct);
        if (vmStatus is not null && UnhealthyVmStatuses.Contains(vmStatus))
        {
            throw new SnapshotOperationException(
                $"已执行快照回滚 '{validatedName}'，但虚拟机处于异常或关机状态（{vmStatus}）。");
        }

        if (!running)
        {
            logger.LogWarning(
                "QMP snapshot '{SnapshotName}' restored for container {ContainerId}, but VM is currently not running (status={VmStatus}).",
                validatedName, endpoint.ContainerId, vmStatus ?? "unknown");
        }
        else
        {
            logger.LogInformation(
                "Rolled back QMP snapshot '{SnapshotName}' for container {ContainerId} via 127.0.0.1:{QmpPort} (status={VmStatus}).",
                validatedName, endpoint.ContainerId, qmpPort, vmStatus ?? "running");
        }

        return (vmStatus, running);
    }

    private static int RequireQmpPort(RuntimeEndpoint endpoint)
    {
        if (endpoint.QmpHostPort is > 0 and <= 65535 and var qmpPort)
        {
            return qmpPort;
        }

        throw new InvalidOperationException(
            $"Container '{endpoint.ContainerId}' does not have a valid QMP host port for snapshot operations.");
    }

    private async Task<(string? Status, bool Running)> QueryVmStatusAsync(int qmpPort, CancellationToken ct)
    {
        var statusElement = await qmpClient.QueryStatusAsync(qmpPort, ct);
        string? status = null;
        var running = true;

        if (statusElement.ValueKind == JsonValueKind.Object)
        {
            if (statusElement.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
            {
                status = statusProp.GetString();
            }

            if (statusElement.TryGetProperty("running", out var runningProp) &&
                runningProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                running = runningProp.GetBoolean();
            }
        }

        return (status, running);
    }

    private static SnapshotOperationException WrapSnapshotFailure(
        string action,
        string snapshotName,
        InvalidOperationException ex)
    {
        var lower = ex.Message.ToLowerInvariant();
        var isUnsupported = UnsupportedSnapshotHints.Any(hint => lower.Contains(hint, StringComparison.Ordinal));
        if (isUnsupported)
        {
            return new SnapshotOperationException(
                $"{action}快照 '{snapshotName}' 失败：当前架构或 UEFI/pflash 固件配置不支持在线快照（{ex.Message}）。可先停止实例后使用“一键重置差分盘”恢复干净初始态。",
                isUnsupported: true,
                innerException: ex);
        }

        return new SnapshotOperationException(
            $"{action}快照 '{snapshotName}' 失败：{ex.Message}",
            isUnsupported: false,
            innerException: ex);
    }

    private async Task<string?> TryResolveOverlayPathAsync(string containerId, CancellationToken ct)
    {
        if (_overlayPathsByContainerId.TryGetValue(containerId, out var trackedPath))
        {
            return trackedPath;
        }

        try
        {
            var inspect = await dockerClient.Containers.InspectContainerAsync(containerId, ct);
            if (inspect.Config?.Labels is { } labels &&
                labels.TryGetValue("instance-id", out var instanceId) &&
                !string.IsNullOrWhiteSpace(instanceId))
            {
                return Path.Combine(_options.OverlaysDir, $"{instanceId}.qcow2");
            }
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Container already removed; nothing to inspect.
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not inspect container {ContainerId} to locate its overlay disk.", containerId);
        }

        return null;
    }

    private async Task<bool> WaitForContainerExitAsync(string containerId, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            try
            {
                var inspect = await dockerClient.Containers.InspectContainerAsync(containerId, ct);
                if (inspect.State?.Running != true)
                {
                    return true;
                }
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return true;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private async Task KillContainerIgnoringMissingAsync(string containerId, CancellationToken ct)
    {
        try
        {
            await dockerClient.Containers.KillContainerAsync(
                containerId,
                new ContainerKillParameters(),
                ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotModified)
        {
            // Already stopped or removed.
        }
    }

    private static int RequireMappedHostPort(ContainerInspectResponse inspect, string containerPort, string target)
    {
        var ports = inspect.NetworkSettings?.Ports;
        if (ports is not null &&
            ports.TryGetValue(containerPort, out var bindings) &&
            bindings is { Count: > 0 } &&
            bindings[0] is { } binding &&
            int.TryParse(binding.HostPort, out var hostPort) &&
            hostPort > 0)
        {
            return hostPort;
        }

        throw new InvalidOperationException(
            $"Docker did not report a host port mapping for container port {containerPort} ({target}).");
    }

    private async Task<bool> ImageExistsAsync(string imageRef, CancellationToken ct)
    {
        try
        {
            await dockerClient.Images.InspectImageAsync(imageRef, ct);
            return true;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private string ResolveImageRef(string imageRef)
    {
        if (string.IsNullOrWhiteSpace(_options.RegistryMirror))
        {
            return imageRef;
        }

        var mirror = _options.RegistryMirror.Trim();
        if (mirror.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            mirror = mirror["https://".Length..];
        }
        else if (mirror.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            mirror = mirror["http://".Length..];
        }
        mirror = mirror.TrimEnd('/');

        if (string.IsNullOrWhiteSpace(mirror))
        {
            return imageRef;
        }

        var firstSlash = imageRef.IndexOf('/');
        if (firstSlash < 0)
        {
            return $"{mirror}/library/{imageRef}";
        }

        var firstSegment = imageRef[..firstSlash];
        if (firstSegment.Contains('.') || firstSegment.Contains(':') ||
            firstSegment.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return imageRef;
        }

        return $"{mirror}/{imageRef}";
    }

    private static (string FromImage, string Tag) SplitImageRef(string imageRef)
    {
        var atIndex = imageRef.IndexOf('@');
        if (atIndex >= 0)
        {
            return (imageRef[..atIndex], imageRef[(atIndex + 1)..]);
        }

        var lastColon = imageRef.LastIndexOf(':');
        var lastSlash = imageRef.LastIndexOf('/');
        if (lastColon > lastSlash)
        {
            return (imageRef[..lastColon], imageRef[(lastColon + 1)..]);
        }

        return (imageRef, "latest");
    }

    private async Task RemoveContainerQuietlyAsync(string containerId)
    {
        try
        {
            await dockerClient.Containers.RemoveContainerAsync(
                containerId,
                new ContainerRemoveParameters { Force = true, RemoveVolumes = false },
                CancellationToken.None);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Already removed.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove system-mode container {ContainerId}.", containerId);
        }
    }
}
