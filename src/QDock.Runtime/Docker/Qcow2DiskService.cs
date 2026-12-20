using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;

namespace QDock.Runtime.Docker;

/// <summary>
/// 通过 qdock/qemu-runner 一次性容器内的 qemu-img 派生/重建 QCOW2 差分盘，宿主机零 qemu-img 依赖。
/// 基础盘以只读方式挂载到 /base，backing file 使用容器内 POSIX 路径 /base/...，差分盘写入 /overlays。
/// </summary>
public sealed class Qcow2DiskService(
    IDockerClient dockerClient,
    IOptions<QDockOptions> options,
    ILogger<Qcow2DiskService> logger)
{
    private const string QemuRunnerPlatform = "linux/amd64";
    private static readonly TimeSpan ProvisionTimeout = TimeSpan.FromSeconds(60);

    private readonly QDockOptions _options = options.Value;

    /// <summary>
    /// 校验基础盘逻辑相对路径（如 arm64/ubuntu-24.04-desktop.qcow2），返回宿主机绝对路径与容器内 POSIX 路径。
    /// </summary>
    public (string HostPath, string ContainerPath) ResolveBaseImage(string baseImageRef)
    {
        if (string.IsNullOrWhiteSpace(baseImageRef))
        {
            throw new ArgumentException("Base image reference cannot be empty.", nameof(baseImageRef));
        }

        var segments = SplitLogicalSegments(baseImageRef, nameof(baseImageRef));
        var baseRoot = Path.GetFullPath(_options.BaseImagesDir);
        var hostPath = CombineSegments(baseRoot, segments);
        if (!IsWithinDirectory(hostPath, baseRoot))
        {
            throw new ArgumentException(
                $"Base image path '{baseImageRef}' resolves outside the base images directory '{baseRoot}'.",
                nameof(baseImageRef));
        }

        var containerPath = $"/base/{string.Join('/', segments)}";
        return (hostPath, containerPath);
    }

    /// <summary>
    /// 若差分盘不存在则派生；已存在直接返回。返回差分盘在 qemu-runner 容器内的 POSIX 路径（/overlays/...）。
    /// </summary>
    public async Task<string> EnsureOverlayAsync(
        string baseImageRef,
        string overlayHostPath,
        string instanceId,
        CancellationToken ct = default)
    {
        var (baseHostPath, baseContainerPath) = ResolveBaseImage(baseImageRef);
        var (overlayFullPath, overlayContainerPath) = ResolveOverlay(overlayHostPath);

        if (!File.Exists(baseHostPath))
        {
            throw new FileNotFoundException(
                $"Base image '{baseImageRef}' was not found at '{baseHostPath}'.",
                baseHostPath);
        }

        if (File.Exists(overlayFullPath))
        {
            logger.LogDebug(
                "Overlay disk {OverlayPath} already exists for instance {InstanceId}; reusing it.",
                overlayFullPath, instanceId);
            return overlayContainerPath;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(overlayFullPath) ?? _options.OverlaysDir);
        Directory.CreateDirectory(_options.BaseImagesDir);
        Directory.CreateDirectory(_options.OverlaysDir);

        await CreateOverlayInContainerAsync(
            baseContainerPath,
            overlayContainerPath,
            overlayFullPath,
            instanceId,
            ct);

        logger.LogInformation(
            "Provisioned QCOW2 overlay {OverlayPath} backed by {BaseImage} for instance {InstanceId}.",
            overlayFullPath, baseContainerPath, instanceId);

        return overlayContainerPath;
    }

    /// <summary>
    /// 删除已有差分盘后重新派生（供一键重置差分盘复用）。
    /// </summary>
    public async Task<string> RecreateOverlayAsync(
        string baseImageRef,
        string overlayHostPath,
        string instanceId,
        CancellationToken ct = default)
    {
        var (baseHostPath, _) = ResolveBaseImage(baseImageRef);
        if (!File.Exists(baseHostPath))
        {
            throw new FileNotFoundException(
                $"Base image '{baseImageRef}' was not found at '{baseHostPath}'.",
                baseHostPath);
        }

        var (overlayFullPath, _) = ResolveOverlay(overlayHostPath);
        if (!TryDeleteOverlayFile(overlayFullPath))
        {
            throw new IOException($"Failed to delete existing overlay disk '{overlayFullPath}' before recreating it.");
        }

        return await EnsureOverlayAsync(baseImageRef, overlayHostPath, instanceId, ct);
    }

    /// <summary>
    /// best-effort 删除差分盘文件；仅允许删除 overlays 目录内的文件，失败只记录日志不抛出。
    /// </summary>
    public Task DeleteOverlayAsync(string overlayHostPath)
    {
        if (string.IsNullOrWhiteSpace(overlayHostPath))
        {
            return Task.CompletedTask;
        }

        try
        {
            var (overlayFullPath, _) = ResolveOverlay(overlayHostPath);
            TryDeleteOverlayFile(overlayFullPath);
        }
        catch (ArgumentException ex)
        {
            logger.LogWarning(ex, "Refusing to delete overlay path outside the overlays directory: {OverlayPath}", overlayHostPath);
        }

        return Task.CompletedTask;
    }

    private async Task CreateOverlayInContainerAsync(
        string baseContainerPath,
        string overlayContainerPath,
        string overlayHostPath,
        string instanceId,
        CancellationToken ct)
    {
        var createParams = new CreateContainerParameters
        {
            Image = _options.QemuRunnerImage,
            Platform = QemuRunnerPlatform,
            // entrypoint.sh 对带参数的命令直接 exec "$@"，因此可复用同一镜像执行一次性 qemu-img。
            Cmd = ["qemu-img", "create", "-f", "qcow2", "-F", "qcow2", "-b", baseContainerPath, overlayContainerPath],
            Tty = false,
            OpenStdin = false,
            Labels = new Dictionary<string, string>
            {
                ["managed-by"] = "qdock",
                ["instance-id"] = instanceId,
                ["purpose"] = "disk-provisioning",
                ["mode"] = "system-desktop"
            },
            HostConfig = new HostConfig
            {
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
                    }
                ]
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
                    $"Docker failed to start disk provisioning container {created.ID} for instance {instanceId}.");
            }

            long exitCode;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(ProvisionTimeout);
                try
                {
                    var waitResponse = await dockerClient.Containers.WaitContainerAsync(created.ID, timeoutCts.Token);
                    exitCode = waitResponse.StatusCode;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Timed out after {(int)ProvisionTimeout.TotalSeconds}s waiting for qemu-img to create overlay disk '{overlayHostPath}'.");
                }
            }

            if (exitCode != 0)
            {
                var logs = await ReadContainerLogsAsync(created.ID);
                var detail = string.IsNullOrWhiteSpace(logs) ? "(no container logs)" : logs.Trim();
                throw new InvalidOperationException(
                    $"qemu-img failed to create overlay disk '{overlayHostPath}' for instance {instanceId} " +
                    $"(exit code {exitCode}). Container logs: {detail}");
            }
        }
        finally
        {
            await RemoveContainerQuietlyAsync(created.ID);
        }
    }

    private (string HostPath, string ContainerPath) ResolveOverlay(string overlayHostPath)
    {
        if (string.IsNullOrWhiteSpace(overlayHostPath))
        {
            throw new ArgumentException("Overlay path cannot be empty.", nameof(overlayHostPath));
        }

        var overlaysRoot = Path.GetFullPath(_options.OverlaysDir);
        var overlayFullPath = Path.GetFullPath(overlayHostPath);
        if (!IsWithinDirectory(overlayFullPath, overlaysRoot))
        {
            throw new ArgumentException(
                $"Overlay path '{overlayHostPath}' must be inside the overlays directory '{overlaysRoot}'.",
                nameof(overlayHostPath));
        }

        var relativeSegments = Path.GetRelativePath(overlaysRoot, overlayFullPath)
            .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (relativeSegments.Length == 0 || relativeSegments.Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException(
                $"Overlay path '{overlayHostPath}' is not a valid file path inside '{overlaysRoot}'.",
                nameof(overlayHostPath));
        }

        var containerPath = $"/overlays/{string.Join('/', relativeSegments)}";
        return (overlayFullPath, containerPath);
    }

    private bool TryDeleteOverlayFile(string overlayFullPath)
    {
        try
        {
            if (!File.Exists(overlayFullPath))
            {
                return true;
            }

            File.Delete(overlayFullPath);
            logger.LogInformation("Deleted overlay disk {OverlayPath}.", overlayFullPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Failed to delete overlay disk {OverlayPath}.", overlayFullPath);
            return false;
        }
    }

    private async Task<string> ReadContainerLogsAsync(string containerId)
    {
        try
        {
            using var multiplexedStream = await dockerClient.Containers.GetContainerLogsAsync(
                containerId,
                new ContainerLogsParameters
                {
                    ShowStdout = true,
                    ShowStderr = true,
                    Follow = false,
                    Timestamps = false
                },
                CancellationToken.None);

            using var collected = new MemoryStream();
            var buffer = new byte[8 * 1024];
            while (collected.Length < 64 * 1024)
            {
                var read = await multiplexedStream.ReadOutputAsync(buffer, 0, buffer.Length, CancellationToken.None);
                if (read.EOF)
                {
                    break;
                }

                if (read.Count > 0)
                {
                    collected.Write(buffer, 0, read.Count);
                }
            }

            return Encoding.UTF8.GetString(collected.GetBuffer(), 0, checked((int)collected.Length));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to read logs for disk provisioning container {ContainerId}.", containerId);
            return string.Empty;
        }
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
        catch (DockerApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Already removed.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove disk provisioning container {ContainerId}.", containerId);
        }
    }

    private static string[] SplitLogicalSegments(string logicalPath, string paramName)
    {
        var segments = logicalPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new ArgumentException($"Path '{logicalPath}' is empty or invalid.", paramName);
        }

        foreach (var segment in segments)
        {
            if (segment is "." or ".." ||
                segment.Contains(':') ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new ArgumentException(
                    $"Invalid path segment '{segment}' in '{logicalPath}'; path traversal is not allowed.",
                    paramName);
            }
        }

        return segments;
    }

    private static string CombineSegments(string root, string[] segments)
    {
        var path = root;
        foreach (var segment in segments)
        {
            path = Path.Combine(path, segment);
        }

        return Path.GetFullPath(path);
    }

    private static bool IsWithinDirectory(string fullPath, string fullRoot)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rootWithSeparator = Path.EndsInDirectorySeparator(fullRoot)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        return fullPath.Length > rootWithSeparator.Length &&
               fullPath.StartsWith(rootWithSeparator, comparison);
    }
}
