using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QDock.Api.Services;
using QDock.Core.Configuration;
using QDock.Core.Domain;
using QDock.Core.Orchestration;
using QDock.Core.Persistence;
using QDock.Core.Runtime;
using QDock.Runtime.Docker;
using QDock.Worker;

namespace QDock.Api.Endpoints;

public sealed record CreateInstanceRequest(
    string TemplateId,
    string? Name = null,
    int? CpuCores = null,
    long? MemoryMb = null,
    string? SourceHostPath = null,
    string? EntryCommand = null,
    string? ArtifactJobId = null
);

public static class InstanceEndpoints
{
    private const int MinCpuCores = 1;
    private const int MaxCpuCores = 64;
    private const long MinMemoryMb = 256;
    private const long MaxMemoryMb = 1024 * 1024;
    private const int MaxSnapshotDescriptionLength = 500;

    private static readonly Lock SnapshotLockGuard = new();
    private static readonly Dictionary<string, SnapshotLockEntry> SnapshotLocks = new(StringComparer.Ordinal);

    private sealed class SnapshotLockEntry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private sealed class SnapshotLockLease(string instanceId, SnapshotLockEntry entry) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            entry.Gate.Release();
            lock (SnapshotLockGuard)
            {
                entry.RefCount--;
                if (entry.RefCount == 0 &&
                    SnapshotLocks.TryGetValue(instanceId, out var current) &&
                    ReferenceEquals(current, entry))
                {
                    SnapshotLocks.Remove(instanceId);
                    entry.Gate.Dispose();
                }
            }
        }
    }

    private static async Task<IDisposable> AcquireSnapshotLockAsync(string instanceId, CancellationToken ct)
    {
        SnapshotLockEntry entry;
        lock (SnapshotLockGuard)
        {
            if (!SnapshotLocks.TryGetValue(instanceId, out entry!))
            {
                entry = new SnapshotLockEntry();
                SnapshotLocks[instanceId] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Gate.WaitAsync(ct);
            return new SnapshotLockLease(instanceId, entry);
        }
        catch
        {
            lock (SnapshotLockGuard)
            {
                entry.RefCount--;
                if (entry.RefCount == 0 &&
                    SnapshotLocks.TryGetValue(instanceId, out var current) &&
                    ReferenceEquals(current, entry))
                {
                    SnapshotLocks.Remove(instanceId);
                    entry.Gate.Dispose();
                }
            }

            throw;
        }
    }

    public static RouteGroupBuilder MapInstanceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/instances");

        group.MapGet("/", async (QDockDbContext db, IOptions<QDockOptions> options, CancellationToken ct) =>
        {
            var instances = await db.Instances
                .AsNoTracking()
                .Include(i => i.Template)
                .Where(i => i.Status != InstanceStatus.Destroyed)
                .OrderByDescending(i => i.CreatedAt)
                .ToListAsync(ct);

            return Results.Ok(instances.Select(i => InstanceResponse.From(i, options.Value)).ToList());
        });

        group.MapPost("/", async (
            CreateInstanceRequest req,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            IOptions<QDockOptions> options,
            HostQuotaGuard quotaGuard,
            InstanceStateMachine stateMachine,
            TemplatePullService pullService,
            WorkspaceArtifactService artifactService,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("QDock.Instances");

            var template = await db.ImageTemplates.FirstOrDefaultAsync(t => t.Id == req.TemplateId && t.IsEnabled, ct);
            if (template is null)
            {
                return Results.NotFound(new { error = $"Template '{req.TemplateId}' not found or disabled." });
            }

            var provider = providers.FirstOrDefault(p => p.SupportedMode == template.Mode);
            if (provider is null)
            {
                return Results.BadRequest(new { error = $"Runtime mode '{template.Mode}' is not yet supported." });
            }

            var cpu = req.CpuCores ?? template.DefaultCpu;
            if (cpu is < MinCpuCores or > MaxCpuCores)
            {
                return Results.BadRequest(new { error = $"cpuCores must be between {MinCpuCores} and {MaxCpuCores}." });
            }

            var memoryMb = req.MemoryMb ?? template.DefaultMemoryMb;
            if (memoryMb is < MinMemoryMb or > MaxMemoryMb)
            {
                return Results.BadRequest(new { error = $"memoryMb must be between {MinMemoryMb} and {MaxMemoryMb}." });
            }

            var sourceHostPath = artifactService.ValidateAndNormalizeSourcePath(
                req.SourceHostPath,
                required: false,
                out var pathError);
            if (pathError is not null)
            {
                return Results.BadRequest(new { error = pathError });
            }

            var instanceId = $"inst_{Guid.NewGuid():N}"[..13];
            var now = DateTimeOffset.UtcNow;

            string artifactPath;
            if (!string.IsNullOrWhiteSpace(req.ArtifactJobId))
            {
                if (template.Mode != RuntimeMode.SystemModeDesktop)
                {
                    return Results.BadRequest(new
                    {
                        error = "artifactJobId is only supported for system-mode desktop templates."
                    });
                }

                var artifactJobId = req.ArtifactJobId.Trim();
                if (artifactJobId.Contains(':'))
                {
                    return Results.BadRequest(new { error = $"Invalid artifactJobId '{artifactJobId}'." });
                }

                string resolvedArtifactDir;
                try
                {
                    resolvedArtifactDir = artifactService.GetJobArtifactDir(artifactJobId);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or PathTooLongException)
                {
                    return Results.BadRequest(new { error = $"Invalid artifactJobId: {ex.Message}" });
                }

                var jobExists = await db.BuildJobs
                    .AsNoTracking()
                    .AnyAsync(j => j.Id == artifactJobId, ct);
                if (!jobExists)
                {
                    return Results.NotFound(new { error = $"Build job '{artifactJobId}' not found." });
                }

                if (!Directory.Exists(resolvedArtifactDir))
                {
                    return Results.NotFound(new { error = $"Artifact directory for build job '{artifactJobId}' does not exist." });
                }

                var dirInfo = new DirectoryInfo(resolvedArtifactDir);
                if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) || dirInfo.LinkTarget is not null)
                {
                    return Results.BadRequest(new { error = $"Artifact directory for build job '{artifactJobId}' cannot be a symbolic link." });
                }

                artifactPath = resolvedArtifactDir;
            }
            else
            {
                artifactPath = Path.Combine(options.Value.ArtifactsDir, instanceId);
            }

            var instance = new Instance
            {
                Id = instanceId,
                Name = string.IsNullOrWhiteSpace(req.Name) ? $"{template.Name} ({instanceId[5..]})" : req.Name.Trim(),
                TemplateId = template.Id,
                Mode = template.Mode,
                Arch = template.Arch,
                Status = InstanceStatus.Pending,
                ArtifactHostPath = artifactPath,
                CpuCores = cpu,
                MemoryMb = memoryMb,
                LastActiveAt = now,
                CreatedAt = now
            };

            // 创建前串行预扣配额，防止并发创建同时通过检查导致超卖。
            var quota = await quotaGuard.TryReserveAsync(instanceId, template.Mode, memoryMb, ct);
            if (!quota.Allowed)
            {
                return quota.IsConflict
                    ? Results.Conflict(new { error = quota.RejectionReason })
                    : Results.Json(new { error = quota.RejectionReason }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            RuntimeEndpoint? endpoint = null;
            var instancePersisted = false;
            try
            {
                await stateMachine.CreateAsync(db, instance, ct);
                instancePersisted = true;
                await stateMachine.TransitionAsync(db, instance, InstanceStatus.Provisioning, "正在准备运行环境", ct: ct);

                if (template.Mode == RuntimeMode.UserModeBuild)
                {
                    // 复用/等待后台拉取任务，避免同步拉取与重复拉取；请求取消不会中断后台拉取。
                    await pullService.WaitForImageAsync(template.Id, template.ImageRef, template.Arch, ct);
                }

                var overlayHostPath = template.Mode == RuntimeMode.SystemModeDesktop
                    ? Path.Combine(options.Value.OverlaysDir, $"{instance.Id}.qcow2")
                    : null;
                var spec = new InstanceSpec(
                    InstanceId: instance.Id,
                    Arch: template.Arch,
                    ImageRef: template.ImageRef,
                    Mode: template.Mode,
                    CpuCores: cpu,
                    MemoryMb: memoryMb,
                    SourceHostPath: sourceHostPath,
                    ArtifactHostPath: artifactPath,
                    OverlayHostPath: overlayHostPath,
                    EntryCommand: req.EntryCommand ?? template.DefaultEntryCmd
                );

                endpoint = await provider.StartAsync(spec, ct);

                if (!await provider.ProbeReadyAsync(endpoint, ct))
                {
                    throw new InvalidOperationException("Container started but is not running.");
                }

                // 容器已确认运行后再进入 Starting，避免就绪探测服务在容器尚未创建/启动完成时误判失败。
                // 系统级实例保持 Starting，交由 ReadinessProbeService 探测 SSH Banner 后切为 Running；用户级实例直接进入 Running。
                await stateMachine.TransitionAsync(
                    db,
                    instance,
                    InstanceStatus.Starting,
                    "正在启动容器",
                    mutate: i =>
                    {
                        i.ContainerId = endpoint.ContainerId;
                        i.SshHostPort = endpoint.SshHostPort;
                        i.VncHostPort = endpoint.VncHostPort;
                        i.QmpHostPort = endpoint.QmpHostPort;
                        i.OverlayPath = overlayHostPath;
                    },
                    ct: CancellationToken.None);

                if (template.Mode == RuntimeMode.UserModeBuild)
                {
                    await stateMachine.TransitionAsync(
                        db,
                        instance,
                        InstanceStatus.Running,
                        ct: CancellationToken.None);
                }

                return Results.Created(
                    $"/api/instances/{instance.Id}",
                    InstanceResponse.From(instance, options.Value, template));
            }
            catch (Exception ex)
            {
                // Roll back any container that was started, even if the client has already disconnected.
                var containerCleanedUp = endpoint is null;
                if (endpoint is not null)
                {
                    try
                    {
                        await provider.DestroyAsync(endpoint, CancellationToken.None);
                        containerCleanedUp = true;
                    }
                    catch (Exception cleanupEx)
                    {
                        logger.LogWarning(
                            cleanupEx,
                            "Failed to roll back container {ContainerId} for instance {InstanceId}",
                            endpoint.ContainerId, instance.Id);
                    }
                }

                // Do not reuse the request token here: a cancelled client must not leave the row in an intermediate state.
                // 若容器回滚清理失败，保留 ContainerId 便于后续销毁接口或后台对账清理。
                if (instancePersisted && instance.Status is not (InstanceStatus.Error or InstanceStatus.Destroyed))
                {
                    try
                    {
                        await stateMachine.TransitionAsync(
                            db,
                            instance,
                            InstanceStatus.Error,
                            ex.Message,
                            mutate: i => i.ContainerId = containerCleanedUp ? null : endpoint?.ContainerId,
                            ct: CancellationToken.None);
                    }
                    catch (Exception transitionEx) when (transitionEx is InvalidStateTransitionException or StateConcurrencyConflictException)
                    {
                        logger.LogWarning(
                            transitionEx,
                            "Could not transition instance {InstanceId} to Error after creation failure (current status: {Status})",
                            instance.Id, instance.Status);
                    }
                    catch (Exception persistEx)
                    {
                        logger.LogError(persistEx, "Failed to persist error state for instance {InstanceId}", instance.Id);
                    }
                }

                if (ex is InvalidStateTransitionException or StateConcurrencyConflictException)
                {
                    return Results.Conflict(new { error = ex.Message });
                }

                return Results.Problem(
                    title: "Failed to start instance",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status500InternalServerError);
            }
            finally
            {
                // 进入 Running 后由数据库活跃实例统计接管；失败/取消时兜底释放，确保配额不泄漏。
                await quotaGuard.ReleaseAsync(instanceId, quota.ReservationId);
            }
        });

        group.MapPost("/{id}/start", async (
            string id,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            IOptions<QDockOptions> options,
            HostQuotaGuard quotaGuard,
            InstanceStateMachine stateMachine,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("QDock.Instances");
            var instance = await db.Instances
                .Include(i => i.Template)
                .FirstOrDefaultAsync(i => i.Id == id, ct);

            if (instance is null)
            {
                return Results.NotFound(new { error = $"Instance '{id}' not found." });
            }

            if (!stateMachine.CanTransition(instance.Status, InstanceStatus.Starting))
            {
                return Results.Conflict(new { error = BuildStartConflictMessage(instance) });
            }

            if (string.IsNullOrWhiteSpace(instance.ContainerId))
            {
                return Results.Conflict(new
                {
                    error = $"Instance '{id}' has no container to start; create a new instance instead."
                });
            }

            var provider = providers.FirstOrDefault(p => p.SupportedMode == instance.Mode);
            if (provider is null)
            {
                return Results.BadRequest(new { error = $"Runtime mode '{instance.Mode}' is not yet supported." });
            }

            // Stopped 实例不计入活跃实例，重启同样需要预扣配额。
            var quota = await quotaGuard.TryReserveAsync(instance.Id, instance.Mode, instance.MemoryMb, ct);
            if (!quota.Allowed)
            {
                return quota.IsConflict
                    ? Results.Conflict(new { error = quota.RejectionReason })
                    : Results.Json(new { error = quota.RejectionReason }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            try
            {
                var endpoint = new RuntimeEndpoint(
                    instance.ContainerId,
                    instance.SshHostPort,
                    instance.VncHostPort,
                    instance.QmpHostPort);

                // 先确认容器确实启动成功，再进入 Starting，避免探测服务在容器尚未恢复运行时误判容器已退出。
                var started = await provider.StartExistingAsync(endpoint, ct);
                if (!started || !await provider.ProbeReadyAsync(endpoint, ct))
                {
                    const string message = "Container could not be started (it may have been removed outside QDock).";
                    await TransitionStartFailureAsync(stateMachine, db, instance, message, logger);
                    return Results.Conflict(new { error = message });
                }

                if (provider is DockerQemuSystemProvider systemProvider)
                {
                    // 系统级动态端口在容器 stop/start 后可能被 Docker 重新分配，需反查并刷新落库端口。
                    endpoint = await systemProvider.RefreshEndpointAsync(endpoint, ct);
                    await stateMachine.TransitionAsync(
                        db,
                        instance,
                        InstanceStatus.Starting,
                        "正在重新启动容器",
                        mutate: i =>
                        {
                            i.SshHostPort = endpoint.SshHostPort;
                            i.VncHostPort = endpoint.VncHostPort;
                            i.QmpHostPort = endpoint.QmpHostPort;
                        },
                        ct: CancellationToken.None);
                }
                else
                {
                    await stateMachine.TransitionAsync(
                        db,
                        instance,
                        InstanceStatus.Starting,
                        "正在重新启动容器",
                        ct: CancellationToken.None);
                    await stateMachine.TransitionAsync(db, instance, InstanceStatus.Running, ct: CancellationToken.None);
                }

                return Results.Ok(InstanceResponse.From(instance, options.Value));
            }
            catch (Exception ex) when (ex is InvalidStateTransitionException or StateConcurrencyConflictException)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                if (instance.Status is InstanceStatus.Starting or InstanceStatus.Stopped)
                {
                    try
                    {
                        await TransitionStartFailureAsync(stateMachine, db, instance, ex.Message, logger);
                    }
                    catch (Exception persistEx)
                    {
                        logger.LogError(persistEx, "Failed to persist error state for instance {InstanceId}", instance.Id);
                    }
                }

                return Results.Problem(
                    title: "Failed to start instance",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status500InternalServerError);
            }
            finally
            {
                await quotaGuard.ReleaseAsync(instance.Id, quota.ReservationId);
            }
        });

        group.MapPost("/{id}/stop", async (
            string id,
            bool? force,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            IOptions<QDockOptions> options,
            InstanceStateMachine stateMachine,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("QDock.Instances");
            var instance = await db.Instances
                .Include(i => i.Template)
                .FirstOrDefaultAsync(i => i.Id == id, ct);

            if (instance is null)
            {
                return Results.NotFound(new { error = $"Instance '{id}' not found." });
            }

            if (!stateMachine.CanTransition(instance.Status, InstanceStatus.Stopping))
            {
                return Results.Conflict(new { error = $"Instance '{id}' is {instance.Status} and cannot be stopped." });
            }

            try
            {
                await stateMachine.TransitionAsync(db, instance, InstanceStatus.Stopping, "正在停止实例", ct: ct);

                if (!string.IsNullOrWhiteSpace(instance.ContainerId))
                {
                    var provider = providers.FirstOrDefault(p => p.SupportedMode == instance.Mode);
                    if (provider is not null)
                    {
                        var endpoint = new RuntimeEndpoint(
                            instance.ContainerId,
                            instance.SshHostPort,
                            instance.VncHostPort,
                            instance.QmpHostPort);

                        await provider.StopAsync(endpoint, graceful: force != true, ct);
                    }
                }

                await stateMachine.TransitionAsync(db, instance, InstanceStatus.Stopped, ct: CancellationToken.None);
                return Results.Ok(InstanceResponse.From(instance, options.Value));
            }
            catch (Exception ex) when (ex is InvalidStateTransitionException or StateConcurrencyConflictException)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                if (instance.Status == InstanceStatus.Stopping)
                {
                    try
                    {
                        await stateMachine.TransitionAsync(
                            db,
                            instance,
                            InstanceStatus.Error,
                            ex.Message,
                            ct: CancellationToken.None);
                    }
                    catch (Exception persistEx)
                    {
                        logger.LogError(persistEx, "Failed to persist error state for instance {InstanceId}", instance.Id);
                    }
                }

                return Results.Problem(
                    title: "Failed to stop instance",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        group.MapDelete("/{id}", async (
            string id,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            InstanceStateMachine stateMachine,
            ReadinessProbeService readinessProbeService,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("QDock.Instances");
            var instance = await db.Instances.FirstOrDefaultAsync(i => i.Id == id, ct);
            if (instance is null)
            {
                return Results.NotFound(new { error = $"Instance '{id}' not found." });
            }

            if (instance.Status == InstanceStatus.Destroyed)
            {
                return Results.NoContent();
            }

            // 运行中实例先流转到 Stopping，符合 Running -> Stopping -> Destroyed 状态图；
            // Starting 实例允许直接销毁以取消长时间启动，并立即停止其串口日志泵。
            if (instance.Status == InstanceStatus.Running)
            {
                try
                {
                    await stateMachine.TransitionAsync(db, instance, InstanceStatus.Stopping, "正在销毁实例", ct: ct);
                }
                catch (Exception ex) when (ex is InvalidStateTransitionException or StateConcurrencyConflictException)
                {
                    return Results.Conflict(new { error = ex.Message });
                }
            }
            else if (instance.Status == InstanceStatus.Starting)
            {
                readinessProbeService.StopSerialLogPump(instance.Id);
            }
            else if (!stateMachine.CanTransition(instance.Status, InstanceStatus.Destroyed))
            {
                return Results.Conflict(new
                {
                    error = $"Instance '{id}' is {instance.Status} and cannot be destroyed."
                });
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(instance.ContainerId))
                {
                    var provider = providers.FirstOrDefault(p => p.SupportedMode == instance.Mode);
                    if (provider is not null)
                    {
                        var endpoint = new RuntimeEndpoint(
                            instance.ContainerId,
                            instance.SshHostPort,
                            instance.VncHostPort,
                            instance.QmpHostPort);

                        await provider.DestroyAsync(endpoint, ct);
                    }
                }

                await CompleteDestroyAsync(stateMachine, db, instance, logger);
                return Results.NoContent();
            }
            catch (Exception ex) when (ex is InvalidStateTransitionException or StateConcurrencyConflictException)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                if (instance.Status is InstanceStatus.Stopping or InstanceStatus.Starting)
                {
                    try
                    {
                        await stateMachine.TransitionAsync(
                            db,
                            instance,
                            InstanceStatus.Error,
                            ex.Message,
                            ct: CancellationToken.None);
                    }
                    catch (Exception persistEx)
                    {
                        logger.LogError(persistEx, "Failed to persist error state for instance {InstanceId}", instance.Id);
                    }
                }

                return Results.Problem(
                    title: "Failed to destroy instance",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        group.MapGet("/{id}/snapshots", async (
            string id,
            QDockDbContext db,
            CancellationToken ct) =>
        {
            var instance = await db.Instances
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == id, ct);

            if (instance is null)
            {
                return Results.NotFound(new { error = $"Instance '{id}' not found." });
            }

            if (instance.Status == InstanceStatus.Destroyed)
            {
                return Results.Conflict(new { error = $"Instance '{id}' has been destroyed." });
            }

            if (instance.Mode != RuntimeMode.SystemModeDesktop)
            {
                return Results.BadRequest(new { error = "Snapshots are only supported for system-mode desktop instances." });
            }

            var snapshots = await db.InstanceSnapshots
                .AsNoTracking()
                .Where(s => s.InstanceId == id)
                .OrderByDescending(s => s.CreatedAt)
                .ThenByDescending(s => s.SnapshotName)
                .ToListAsync(ct);

            return Results.Ok(snapshots.Select(SnapshotResponse.From).ToList());
        });

        group.MapPost("/{id}/snapshots", async (
            string id,
            CreateSnapshotRequest req,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("QDock.Instances");
            if (!DockerQemuSystemProvider.IsValidSnapshotName(req.SnapshotName))
            {
                return Results.BadRequest(new
                {
                    error = "快照名称不合法：须为 1–64 位 ASCII 字符（字母、数字、点、下划线、连字符），且以字母或数字开头。"
                });
            }

            var snapshotName = req.SnapshotName!;
            var description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim();
            if (description is not null && description.Length > MaxSnapshotDescriptionLength)
            {
                return Results.BadRequest(new
                {
                    error = $"快照描述长度不能超过 {MaxSnapshotDescriptionLength} 个字符。"
                });
            }

            using var opLock = await AcquireSnapshotLockAsync(id, ct);

            var instance = await db.Instances
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == id, ct);

            if (instance is null)
            {
                return Results.NotFound(new { error = $"Instance '{id}' not found." });
            }

            if (instance.Status == InstanceStatus.Destroyed)
            {
                return Results.Conflict(new { error = $"Instance '{id}' has been destroyed." });
            }

            if (instance.Mode != RuntimeMode.SystemModeDesktop)
            {
                return Results.BadRequest(new { error = "Snapshots are only supported for system-mode desktop instances." });
            }

            if (instance.Status != InstanceStatus.Running)
            {
                return Results.Conflict(new
                {
                    error = $"仅 Running 状态的系统级实例支持创建快照（当前状态：{instance.Status}）。"
                });
            }

            if (string.IsNullOrWhiteSpace(instance.ContainerId) || instance.QmpHostPort is not (> 0 and <= 65535))
            {
                return Results.Conflict(new
                {
                    error = $"Instance '{id}' does not have an active container or valid QMP host port."
                });
            }

            var exists = await db.InstanceSnapshots
                .AsNoTracking()
                .AnyAsync(s => s.InstanceId == id && s.SnapshotName == snapshotName, ct);
            if (exists)
            {
                return Results.Conflict(new
                {
                    error = $"实例 '{id}' 已存在同名快照 '{snapshotName}'。"
                });
            }

            var provider = providers.FirstOrDefault(p => p.SupportedMode == instance.Mode);
            if (provider is not ISnapshotCapableProvider snapshotProvider)
            {
                return Results.BadRequest(new
                {
                    error = $"Runtime mode '{instance.Mode}' does not support online snapshots."
                });
            }

            var endpoint = new RuntimeEndpoint(
                instance.ContainerId,
                instance.SshHostPort,
                instance.VncHostPort,
                instance.QmpHostPort);

            try
            {
                await snapshotProvider.CreateSnapshotAsync(endpoint, snapshotName, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to create snapshot '{SnapshotName}' for instance {InstanceId}", snapshotName, id);
                return MapSnapshotErrorResult(ex);
            }

            var now = DateTimeOffset.UtcNow;
            var snapshot = new InstanceSnapshot
            {
                Id = $"snap_{Guid.NewGuid():N}"[..13],
                InstanceId = instance.Id,
                SnapshotName = snapshotName,
                Description = description,
                CreatedAt = now
            };

            db.InstanceSnapshots.Add(snapshot);
            try
            {
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateException ex)
            {
                logger.LogWarning(ex, "Failed to persist snapshot '{SnapshotName}' for instance {InstanceId}", snapshotName, id);
                return Results.Conflict(new
                {
                    error = $"快照 '{snapshotName}' 已在虚拟机内执行，但写入数据库发生冲突（可能存在同名记录）。"
                });
            }

            await TouchInstanceLastActiveAsync(db, instance.Id, now);

            return Results.Created(
                $"/api/instances/{instance.Id}/snapshots/{Uri.EscapeDataString(snapshot.SnapshotName)}",
                SnapshotResponse.From(snapshot));
        });

        group.MapPost("/{id}/snapshots/{name}/rollback", async (
            string id,
            string name,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            IOptions<QDockOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("QDock.Instances");
            if (!DockerQemuSystemProvider.IsValidSnapshotName(name))
            {
                return Results.BadRequest(new
                {
                    error = "快照名称不合法：须为 1–64 位 ASCII 字符（字母、数字、点、下划线、连字符），且以字母或数字开头。"
                });
            }

            using var opLock = await AcquireSnapshotLockAsync(id, ct);

            var instance = await db.Instances
                .AsNoTracking()
                .Include(i => i.Template)
                .FirstOrDefaultAsync(i => i.Id == id, ct);

            if (instance is null)
            {
                return Results.NotFound(new { error = $"Instance '{id}' not found." });
            }

            if (instance.Status == InstanceStatus.Destroyed)
            {
                return Results.Conflict(new { error = $"Instance '{id}' has been destroyed." });
            }

            if (instance.Mode != RuntimeMode.SystemModeDesktop)
            {
                return Results.BadRequest(new { error = "Snapshot rollback is only supported for system-mode desktop instances." });
            }

            if (instance.Status != InstanceStatus.Running)
            {
                return Results.Conflict(new
                {
                    error = $"仅 Running 状态的系统级实例支持回滚快照（当前状态：{instance.Status}）。"
                });
            }

            var snapshot = await db.InstanceSnapshots
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.InstanceId == id && s.SnapshotName == name, ct);
            if (snapshot is null)
            {
                return Results.NotFound(new { error = $"实例 '{id}' 不存在快照 '{name}'。" });
            }

            if (string.IsNullOrWhiteSpace(instance.ContainerId) || instance.QmpHostPort is not (> 0 and <= 65535))
            {
                return Results.Conflict(new
                {
                    error = $"Instance '{id}' does not have an active container or valid QMP host port."
                });
            }

            var provider = providers.FirstOrDefault(p => p.SupportedMode == instance.Mode);
            if (provider is not ISnapshotCapableProvider snapshotProvider)
            {
                return Results.BadRequest(new
                {
                    error = $"Runtime mode '{instance.Mode}' does not support snapshot rollback."
                });
            }

            var endpoint = new RuntimeEndpoint(
                instance.ContainerId,
                instance.SshHostPort,
                instance.VncHostPort,
                instance.QmpHostPort);

            string? vmStatus = null;
            var vmRunning = true;
            try
            {
                if (snapshotProvider is DockerQemuSystemProvider systemProvider)
                {
                    (vmStatus, vmRunning) = await systemProvider.RollbackSnapshotWithStatusAsync(endpoint, name, ct);
                }
                else
                {
                    await snapshotProvider.RollbackSnapshotAsync(endpoint, name, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to roll back snapshot '{SnapshotName}' for instance {InstanceId}", name, id);
                return MapSnapshotErrorResult(ex);
            }

            var now = DateTimeOffset.UtcNow;
            await TouchInstanceLastActiveAsync(db, instance.Id, now);
            instance.LastActiveAt = now;

            var message = vmRunning
                ? $"已回滚至快照 '{name}'。"
                : $"已回滚至快照 '{name}'，但当前 QEMU 虚拟机处于暂停态（status={vmStatus ?? "paused"}），请检查桌面画面或虚拟机状态。";

            return Results.Ok(new RollbackSnapshotResponse(
                InstanceResponse.From(instance, options.Value),
                SnapshotResponse.From(snapshot),
                vmStatus,
                Paused: !vmRunning,
                message));
        });

        group.MapPost("/{id}/reset", async (
            string id,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            Qcow2DiskService diskService,
            IOptions<QDockOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("QDock.Instances");
            using var opLock = await AcquireSnapshotLockAsync(id, ct);

            var instance = await db.Instances
                .Include(i => i.Template)
                .FirstOrDefaultAsync(i => i.Id == id, ct);

            if (instance is null)
            {
                return Results.NotFound(new { error = $"Instance '{id}' not found." });
            }

            if (instance.Status == InstanceStatus.Destroyed)
            {
                return Results.Conflict(new { error = $"Instance '{id}' has been destroyed." });
            }

            if (instance.Mode != RuntimeMode.SystemModeDesktop)
            {
                return Results.BadRequest(new { error = "Overlay disk reset is only supported for system-mode desktop instances." });
            }

            if (instance.Status is not (InstanceStatus.Stopped or InstanceStatus.Error))
            {
                return Results.Conflict(new
                {
                    error = $"请先停止实例后再重置差分盘（当前状态：{instance.Status}）。"
                });
            }

            var provider = providers.FirstOrDefault(p => p.SupportedMode == instance.Mode);
            if (provider is not null && !string.IsNullOrWhiteSpace(instance.ContainerId))
            {
                var endpoint = new RuntimeEndpoint(
                    instance.ContainerId,
                    instance.SshHostPort,
                    instance.VncHostPort,
                    instance.QmpHostPort);

                if (await provider.ProbeReadyAsync(endpoint, ct))
                {
                    return Results.Conflict(new
                    {
                        error = "关联容器仍在运行，请先停止实例后再重置差分盘。"
                    });
                }
            }

            if (instance.Template is null)
            {
                return Results.Conflict(new
                {
                    error = $"Instance '{id}' has no associated image template and cannot reset its overlay disk."
                });
            }

            var overlayPath = string.IsNullOrWhiteSpace(instance.OverlayPath)
                ? Path.Combine(options.Value.OverlaysDir, $"{instance.Id}.qcow2")
                : instance.OverlayPath;

            try
            {
                await diskService.RecreateOverlayAsync(instance.Template.ImageRef, overlayPath, instance.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (FileNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (TimeoutException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to reset overlay disk for instance {InstanceId}", id);
                return Results.Json(
                    new { error = $"重置差分盘失败：{ex.Message}" },
                    statusCode: StatusCodes.Status502BadGateway);
            }

            var oldSnapshots = await db.InstanceSnapshots
                .Where(s => s.InstanceId == instance.Id)
                .ToListAsync(CancellationToken.None);
            var clearedCount = oldSnapshots.Count;
            if (clearedCount > 0)
            {
                db.InstanceSnapshots.RemoveRange(oldSnapshots);
            }

            instance.OverlayPath = overlayPath;
            instance.LastActiveAt = DateTimeOffset.UtcNow;
            instance.LastError = null;
            instance.RowVersion++;

            try
            {
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateConcurrencyException)
            {
                await db.Entry(instance).ReloadAsync(CancellationToken.None);
                return Results.Conflict(new
                {
                    error = $"Instance '{id}' was modified concurrently during overlay reset (current status: {instance.Status})."
                });
            }

            var canRestart = instance.Status == InstanceStatus.Stopped && !string.IsNullOrWhiteSpace(instance.ContainerId);
            var message = instance.Status switch
            {
                InstanceStatus.Stopped when canRestart =>
                    $"差分盘已重置为干净初始态，已清空 {clearedCount} 条历史快照记录，可直接重新启动实例。",
                InstanceStatus.Stopped =>
                    $"差分盘已重置为干净初始态，已清空 {clearedCount} 条历史快照记录，但当前实例无关联容器，如需运行请销毁后重新创建。",
                _ =>
                    $"差分盘已重置为干净初始态，已清空 {clearedCount} 条历史快照记录。当前实例仍为 Error 状态（状态机仅允许 Error -> Destroyed），如需运行请销毁后重新创建。"
            };

            logger.LogInformation(
                "Reset overlay disk {OverlayPath} for instance {InstanceId} (status={Status}, clearedSnapshots={ClearedSnapshots}).",
                overlayPath, instance.Id, instance.Status, clearedCount);

            return Results.Ok(new ResetInstanceResponse(
                InstanceResponse.From(instance, options.Value),
                clearedCount,
                canRestart,
                message));
        });

        return group;
    }

    private static IResult MapSnapshotErrorResult(Exception ex) => ex switch
    {
        ArgumentException => Results.BadRequest(new { error = ex.Message }),
        SnapshotOperationException { IsUnsupported: true } =>
            Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status422UnprocessableEntity),
        TimeoutException =>
            Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status504GatewayTimeout),
        SnapshotOperationException or InvalidOperationException or IOException =>
            Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway),
        _ => Results.Problem(
            title: "Snapshot operation failed",
            detail: ex.Message,
            statusCode: StatusCodes.Status500InternalServerError)
    };

    private static async Task TouchInstanceLastActiveAsync(QDockDbContext db, string instanceId, DateTimeOffset now)
    {
        try
        {
            await db.Instances
                .Where(i => i.Id == instanceId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.LastActiveAt, now), CancellationToken.None);
        }
        catch
        {
            // Non-critical telemetry update.
        }
    }

    /// <summary>
    /// 容器已销毁后落库 Destroyed。若销毁期间就绪探测等并发操作把实例从 Starting 改为 Running/Error，
    /// 乐观锁会冲突；此时重新读取最新状态并按允许的状态图收敛到 Destroyed，避免出现“容器已删但 DB 仍 Running”。
    /// </summary>
    private static async Task CompleteDestroyAsync(
        InstanceStateMachine stateMachine,
        QDockDbContext db,
        Instance instance,
        ILogger logger)
    {
        try
        {
            await stateMachine.TransitionAsync(db, instance, InstanceStatus.Destroyed, ct: CancellationToken.None);
        }
        catch (Exception ex) when (ex is StateConcurrencyConflictException or InvalidStateTransitionException)
        {
            await db.Entry(instance).ReloadAsync(CancellationToken.None);
            logger.LogInformation(
                ex,
                "Instance {InstanceId} changed state concurrently during destroy (current status: {Status}); reconciling to Destroyed after container removal.",
                instance.Id, instance.Status);

            if (instance.Status == InstanceStatus.Destroyed)
            {
                return;
            }

            if (instance.Status == InstanceStatus.Running)
            {
                await stateMachine.TransitionAsync(
                    db,
                    instance,
                    InstanceStatus.Stopping,
                    "正在销毁实例",
                    ct: CancellationToken.None);
            }

            if (!stateMachine.CanTransition(instance.Status, InstanceStatus.Destroyed))
            {
                throw;
            }

            await stateMachine.TransitionAsync(db, instance, InstanceStatus.Destroyed, ct: CancellationToken.None);
        }
    }

    private static async Task TransitionStartFailureAsync(
        InstanceStateMachine stateMachine,
        QDockDbContext db,
        Instance instance,
        string message,
        ILogger logger)
    {
        try
        {
            if (instance.Status == InstanceStatus.Stopped)
            {
                await stateMachine.TransitionAsync(
                    db,
                    instance,
                    InstanceStatus.Starting,
                    "正在重新启动容器",
                    ct: CancellationToken.None);
            }

            if (instance.Status == InstanceStatus.Starting)
            {
                await stateMachine.TransitionAsync(
                    db,
                    instance,
                    InstanceStatus.Error,
                    message,
                    ct: CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is InvalidStateTransitionException or StateConcurrencyConflictException)
        {
            logger.LogWarning(
                ex,
                "Could not transition instance {InstanceId} to Error after start failure (current status: {Status})",
                instance.Id, instance.Status);
        }
    }

    private static string BuildStartConflictMessage(Instance instance) => instance.Status switch
    {
        InstanceStatus.Destroyed => $"Instance '{instance.Id}' has been destroyed.",
        InstanceStatus.Running or InstanceStatus.Starting => $"Instance '{instance.Id}' is already {instance.Status}.",
        _ => $"Instance '{instance.Id}' cannot be started from status {instance.Status}."
    };
}
