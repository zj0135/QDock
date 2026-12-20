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

        return group;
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
