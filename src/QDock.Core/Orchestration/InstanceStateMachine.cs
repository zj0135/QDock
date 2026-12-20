using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QDock.Core.Domain;
using QDock.Core.Persistence;

namespace QDock.Core.Orchestration;

/// <summary>
/// 状态变更事件通知抽象：由上层（SignalR）实现，Core 不依赖具体传输方式。
/// </summary>
public interface IInstanceStateNotifier
{
    Task InstanceStatusChangedAsync(string instanceId, InstanceStatus status, string? message, CancellationToken ct = default);
}

public sealed class InvalidStateTransitionException(InstanceStatus from, InstanceStatus to)
    : Exception($"Invalid instance state transition: {from} -> {to}.")
{
    public InstanceStatus From { get; } = from;
    public InstanceStatus To { get; } = to;
}

public sealed class StateConcurrencyConflictException(string instanceId, InstanceStatus currentStatus)
    : Exception($"Instance '{instanceId}' state was modified concurrently (current status: {currentStatus}).")
{
    public string InstanceId { get; } = instanceId;
    public InstanceStatus CurrentStatus { get; } = currentStatus;
}

/// <summary>
/// 统一实例状态机：严格校验状态流转，先以乐观锁（RowVersion）落库，再推送状态变更事件。
/// </summary>
public sealed class InstanceStateMachine(IInstanceStateNotifier notifier, ILogger<InstanceStateMachine> logger)
{
    private static readonly IReadOnlyDictionary<InstanceStatus, InstanceStatus[]> AllowedTransitions =
        new Dictionary<InstanceStatus, InstanceStatus[]>
        {
            [InstanceStatus.Pending] = [InstanceStatus.Provisioning, InstanceStatus.Error],
            [InstanceStatus.Provisioning] = [InstanceStatus.Starting, InstanceStatus.Error],
            [InstanceStatus.Starting] = [InstanceStatus.Running, InstanceStatus.Error, InstanceStatus.Destroyed],
            [InstanceStatus.Running] = [InstanceStatus.Stopping, InstanceStatus.Error],
            // Stopping -> Error 为停止/销毁过程中出现底层异常时的兜底路径，避免实例卡在 Stopping。
            [InstanceStatus.Stopping] = [InstanceStatus.Stopped, InstanceStatus.Destroyed, InstanceStatus.Error],
            [InstanceStatus.Stopped] = [InstanceStatus.Starting, InstanceStatus.Destroyed],
            [InstanceStatus.Error] = [InstanceStatus.Destroyed],
            [InstanceStatus.Destroyed] = []
        };

    public static IReadOnlyList<InstanceStatus> GetAllowedTargets(InstanceStatus status) =>
        AllowedTransitions.TryGetValue(status, out var targets) ? targets : [];

    public bool CanTransition(InstanceStatus from, InstanceStatus to) =>
        AllowedTransitions.TryGetValue(from, out var targets) && Array.IndexOf(targets, to) >= 0;

    public void EnsureTransitionAllowed(InstanceStatus from, InstanceStatus to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidStateTransitionException(from, to);
        }
    }

    /// <summary>
    /// 以 Pending 状态创建实例记录并广播初始状态。
    /// </summary>
    public async Task CreateAsync(QDockDbContext db, Instance instance, CancellationToken ct = default)
    {
        if (instance.Status != InstanceStatus.Pending)
        {
            throw new ArgumentException("New instances must start in Pending status.", nameof(instance));
        }

        db.Instances.Add(instance);
        await db.SaveChangesAsync(ct);
        await NotifyAsync(instance.Id, instance.Status, null);
    }

    /// <summary>
    /// 校验并执行一次状态流转：乐观锁落库成功后再广播 SignalR 事件。
    /// </summary>
    public async Task TransitionAsync(
        QDockDbContext db,
        Instance instance,
        InstanceStatus target,
        string? message = null,
        Action<Instance>? mutate = null,
        CancellationToken ct = default)
    {
        EnsureTransitionAllowed(instance.Status, target);

        mutate?.Invoke(instance);
        instance.Status = target;
        if (target == InstanceStatus.Error)
        {
            instance.LastError = message;
        }
        else if (target == InstanceStatus.Running)
        {
            instance.LastError = null;
            instance.LastActiveAt = DateTimeOffset.UtcNow;
        }
        else if (target == InstanceStatus.Starting)
        {
            // 进入 Starting 即刷新启动计时起点，供 ReadinessProbeService 判断启动超时。
            instance.LastActiveAt = DateTimeOffset.UtcNow;
        }
        else if (target == InstanceStatus.Stopped)
        {
            instance.LastActiveAt = DateTimeOffset.UtcNow;
        }

        instance.RowVersion++;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // 并发修改：重读数据库最新状态，由调用方转换为 409 或记录日志。
            await ReloadQuietlyAsync(db, instance);
            throw new StateConcurrencyConflictException(instance.Id, instance.Status);
        }
        catch
        {
            // 写入取消或数据库异常时恢复实体与数据库一致，避免调用方基于未落库的内存脏状态做错误回滚。
            await ReloadQuietlyAsync(db, instance);
            throw;
        }

        await NotifyAsync(instance.Id, target, message ?? (target == InstanceStatus.Error ? instance.LastError : null));
    }

    private async Task ReloadQuietlyAsync(QDockDbContext db, Instance instance)
    {
        try
        {
            await db.Entry(instance).ReloadAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to reload instance {InstanceId} after save failure", instance.Id);
        }
    }

    private async Task NotifyAsync(string instanceId, InstanceStatus status, string? message)
    {
        try
        {
            await notifier.InstanceStatusChangedAsync(instanceId, status, message, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to broadcast status change for instance {InstanceId} ({Status})", instanceId, status);
        }
    }
}
