using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using QDock.Core.Domain;
using QDock.Core.Orchestration;
using QDock.Core.Persistence;

namespace QDock.Worker;

/// <summary>
/// 启动对账服务：应用启动时扫描带 managed-by=qdock 标签的容器并与 SQLite 双向对账，
/// 清理残留的一次性容器/孤儿容器、收敛中断的构建任务并修正实例状态。
/// </summary>
public sealed class StartupReconciliationService(
    IDockerClient dockerClient,
    IServiceScopeFactory scopeFactory,
    InstanceStateMachine stateMachine,
    ILogger<StartupReconciliationService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        IList<ContainerListResponse> containers;
        try
        {
            containers = await dockerClient.Containers.ListContainersAsync(
                new ContainersListParameters
                {
                    All = true,
                    Filters = new Dictionary<string, IDictionary<string, bool>>
                    {
                        ["label"] = new Dictionary<string, bool>
                        {
                            ["managed-by=qdock"] = true
                        }
                    }
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Docker is unavailable during startup reconciliation; skipping container reconciliation so QDock can still start.");
            return;
        }

        var removedOrphans = 0;
        var removedBinfmt = 0;
        var removedProvisioning = 0;
        var removedBuildContainers = 0;
        var interactiveContainers = new Dictionary<string, List<ContainerListResponse>>(StringComparer.Ordinal);

        // 1. 分类处理容器：清理残留 binfmt 注册容器与一次性打包容器，归集交互实例容器。
        foreach (var container in containers)
        {
            var labels = container.Labels;
            if (IsBinfmtContainer(labels))
            {
                if (await TryForceRemoveContainerAsync(container.ID, "leftover binfmt-registration", cancellationToken))
                {
                    removedBinfmt++;
                }
                continue;
            }

            if (IsDiskProvisioningContainer(labels))
            {
                if (await TryForceRemoveContainerAsync(container.ID, "leftover disk-provisioning", cancellationToken))
                {
                    removedProvisioning++;
                }
                continue;
            }

            if (IsBuildJobContainer(labels, out var buildJobId))
            {
                if (await TryForceRemoveContainerAsync(container.ID, $"leftover build job '{buildJobId}'", cancellationToken))
                {
                    removedBuildContainers++;
                }
                continue;
            }

            if (labels is null ||
                !labels.TryGetValue("instance-id", out var instanceId) ||
                string.IsNullOrWhiteSpace(instanceId))
            {
                if (await TryForceRemoveContainerAsync(container.ID, "orphan container without instance-id", cancellationToken))
                {
                    removedOrphans++;
                }
                continue;
            }

            if (!interactiveContainers.TryGetValue(instanceId, out var list))
            {
                list = [];
                interactiveContainers[instanceId] = list;
            }

            list.Add(container);
        }

        // 2. 收敛上次进程异常退出残留的 Pending / Running 构建任务。
        var convergedBuildJobs = await ConvergeStaleBuildJobsAsync(cancellationToken);

        // 3. 加载全部实例快照并与 Docker 交互容器双向对账。
        Dictionary<string, Instance> instanceSnapshots;
        using (var readScope = scopeFactory.CreateScope())
        {
            var readDb = readScope.ServiceProvider.GetRequiredService<QDockDbContext>();
            var allInstances = await readDb.Instances
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            instanceSnapshots = allInstances.ToDictionary(i => i.Id, StringComparer.Ordinal);
        }

        var matchedContainers = new Dictionary<string, ContainerListResponse>(StringComparer.Ordinal);
        foreach (var (instanceId, containerList) in interactiveContainers)
        {
            if (!instanceSnapshots.TryGetValue(instanceId, out var instance) ||
                instance.Status == InstanceStatus.Destroyed)
            {
                foreach (var orphan in containerList)
                {
                    if (await TryForceRemoveContainerAsync(orphan.ID, $"orphan instance '{instanceId}'", cancellationToken))
                    {
                        removedOrphans++;
                    }
                }
                continue;
            }

            // 正常情况下每个 instance-id 仅对应一个容器；若意外存在多个，保留与 DB ContainerId 匹配者，其余视为孤儿清理。
            var primary = containerList.FirstOrDefault(c =>
                              !string.IsNullOrWhiteSpace(instance.ContainerId) &&
                              string.Equals(c.ID, instance.ContainerId, StringComparison.Ordinal))
                          ?? containerList[0];

            matchedContainers[instanceId] = primary;

            foreach (var duplicate in containerList)
            {
                if (!string.Equals(duplicate.ID, primary.ID, StringComparison.Ordinal))
                {
                    if (await TryForceRemoveContainerAsync(duplicate.ID, $"duplicate container for instance '{instanceId}'", cancellationToken))
                    {
                        removedOrphans++;
                    }
                }
            }
        }

        var reconciledInstances = 0;
        foreach (var instance in instanceSnapshots.Values)
        {
            if (instance.Status == InstanceStatus.Destroyed)
            {
                continue;
            }

            matchedContainers.TryGetValue(instance.Id, out var container);
            try
            {
                if (await ReconcileInstanceAsync(instance.Id, container, cancellationToken))
                {
                    reconciledInstances++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is StateConcurrencyConflictException or InvalidStateTransitionException)
            {
                logger.LogWarning(
                    ex,
                    "Skipped startup reconciliation for instance {InstanceId} due to state conflict",
                    instance.Id);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to reconcile instance {InstanceId} during startup",
                    instance.Id);
            }
        }

        logger.LogInformation(
            "Startup reconciliation completed: inspected {TotalContainers} container(s), removed {Orphans} orphan(s), {BuildContainers} build container(s), {BinfmtContainers} binfmt container(s), {ProvisioningContainers} disk-provisioning container(s); converged {BuildJobs} stale build job(s); reconciled {Instances} instance(s).",
            containers.Count,
            removedOrphans,
            removedBuildContainers,
            removedBinfmt,
            removedProvisioning,
            convergedBuildJobs,
            reconciledInstances);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task<int> ConvergeStaleBuildJobsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
            var finishedAt = DateTimeOffset.UtcNow;

            var count = await db.BuildJobs
                .Where(j => j.Status == BuildJobStatus.Pending || j.Status == BuildJobStatus.Running)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(j => j.Status, BuildJobStatus.Failed)
                        .SetProperty(j => j.FinishedAt, finishedAt),
                    ct);

            if (count > 0)
            {
                logger.LogWarning("Converged {Count} interrupted build job(s) to Failed on startup.", count);
            }

            return count;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to converge stale build jobs during startup reconciliation.");
            return 0;
        }
    }

    private async Task<bool> ReconcileInstanceAsync(
        string instanceId,
        ContainerListResponse? container,
        CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
        var instance = await db.Instances.FirstOrDefaultAsync(i => i.Id == instanceId, ct);
        if (instance is null || instance.Status == InstanceStatus.Destroyed)
        {
            return false;
        }

        switch (instance.Status)
        {
            case InstanceStatus.Error:
                return await ReconcileErrorInstanceAsync(db, instance, container, ct);

            case InstanceStatus.Pending:
            case InstanceStatus.Provisioning:
            case InstanceStatus.Starting:
            case InstanceStatus.Stopping:
                return await ReconcileInterruptedInstanceAsync(db, instance, container, ct);

            case InstanceStatus.Running:
                return await ReconcileRunningInstanceAsync(db, instance, container, ct);

            case InstanceStatus.Stopped:
                return await ReconcileStoppedInstanceAsync(db, instance, container, ct);

            default:
                return false;
        }
    }

    private async Task<bool> ReconcileErrorInstanceAsync(
        QDockDbContext db,
        Instance instance,
        ContainerListResponse? container,
        CancellationToken ct)
    {
        var changed = false;
        var containerRemoved = container is null;
        if (container is not null)
        {
            containerRemoved = await TryForceRemoveContainerAsync(container.ID, $"error instance '{instance.Id}'", ct);
            changed |= containerRemoved;
        }

        if (containerRemoved && !string.IsNullOrWhiteSpace(instance.ContainerId))
        {
            await ClearContainerIdAsync(db, instance, ct);
            changed = true;
        }

        return changed;
    }

    private async Task<bool> ReconcileInterruptedInstanceAsync(
        QDockDbContext db,
        Instance instance,
        ContainerListResponse? container,
        CancellationToken ct)
    {
        var containerRemoved = container is null;
        if (container is not null)
        {
            containerRemoved = await TryForceRemoveContainerAsync(
                container.ID,
                $"interrupted {instance.Status} instance '{instance.Id}'",
                ct);
        }

        await stateMachine.TransitionAsync(
            db,
            instance,
            InstanceStatus.Error,
            "后端重启，原操作被中断",
            mutate: i =>
            {
                if (containerRemoved)
                {
                    i.ContainerId = null;
                }
            },
            ct: ct);

        return true;
    }

    private async Task<bool> ReconcileRunningInstanceAsync(
        QDockDbContext db,
        Instance instance,
        ContainerListResponse? container,
        CancellationToken ct)
    {
        if (container is null)
        {
            await stateMachine.TransitionAsync(
                db,
                instance,
                InstanceStatus.Error,
                "启动对账发现容器已不存在",
                mutate: i => i.ContainerId = null,
                ct: ct);
            return true;
        }

        if (string.Equals(container.State, "running", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ContainerInspectResponse inspect;
        try
        {
            inspect = await dockerClient.Containers.InspectContainerAsync(container.ID, ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            await stateMachine.TransitionAsync(
                db,
                instance,
                InstanceStatus.Error,
                "启动对账发现容器已不存在",
                mutate: i => i.ContainerId = null,
                ct: ct);
            return true;
        }

        var state = inspect.State;
        if (state?.Running == true)
        {
            return false;
        }

        if (state is { OOMKilled: false, ExitCode: 0 } &&
            string.Equals(state.Status, "exited", StringComparison.OrdinalIgnoreCase))
        {
            await stateMachine.TransitionAsync(
                db,
                instance,
                InstanceStatus.Stopping,
                "启动对账发现容器已正常退出",
                ct: ct);

            await stateMachine.TransitionAsync(
                db,
                instance,
                InstanceStatus.Stopped,
                "启动对账发现容器已正常退出（退出码 0）",
                ct: CancellationToken.None);
            return true;
        }

        var errorMessage = state switch
        {
            { OOMKilled: true } => $"启动对账发现容器因内存不足（OOMKill）已退出（退出码 {state.ExitCode}）",
            not null => $"启动对账发现容器异常退出（退出码 {state.ExitCode}）",
            null => "启动对账发现容器异常退出"
        };

        await stateMachine.TransitionAsync(
            db,
            instance,
            InstanceStatus.Error,
            errorMessage,
            ct: ct);
        return true;
    }

    private async Task<bool> ReconcileStoppedInstanceAsync(
        QDockDbContext db,
        Instance instance,
        ContainerListResponse? container,
        CancellationToken ct)
    {
        if (container is not null || string.IsNullOrWhiteSpace(instance.ContainerId))
        {
            return false;
        }

        await ClearContainerIdAsync(db, instance, ct);
        logger.LogInformation(
            "Cleared stale ContainerId for stopped instance {InstanceId} because its Docker container no longer exists.",
            instance.Id);
        return true;
    }

    private async Task ClearContainerIdAsync(QDockDbContext db, Instance instance, CancellationToken ct)
    {
        instance.ContainerId = null;
        instance.RowVersion++;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new StateConcurrencyConflictException(instance.Id, instance.Status);
        }
    }

    private async Task<bool> TryForceRemoveContainerAsync(string containerId, string reason, CancellationToken ct)
    {
        try
        {
            await dockerClient.Containers.RemoveContainerAsync(
                containerId,
                new ContainerRemoveParameters { Force = true, RemoveVolumes = false },
                ct);
            logger.LogInformation("Removed {Reason} container {ContainerId}", reason, containerId);
            return true;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove {Reason} container {ContainerId}", reason, containerId);
            return false;
        }
    }

    private static bool IsBinfmtContainer(IDictionary<string, string>? labels) =>
        labels is not null &&
        labels.TryGetValue("purpose", out var purpose) &&
        string.Equals(purpose, "binfmt-registration", StringComparison.Ordinal);

    private static bool IsDiskProvisioningContainer(IDictionary<string, string>? labels) =>
        labels is not null &&
        labels.TryGetValue("purpose", out var purpose) &&
        string.Equals(purpose, "disk-provisioning", StringComparison.Ordinal);

    private static bool IsBuildJobContainer(IDictionary<string, string>? labels, out string buildJobId)
    {
        if (labels is not null &&
            labels.TryGetValue("build-job-id", out var value) &&
            !string.IsNullOrWhiteSpace(value))
        {
            buildJobId = value;
            return true;
        }

        buildJobId = string.Empty;
        return false;
    }
}
