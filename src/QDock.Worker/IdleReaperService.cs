using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;
using QDock.Core.Domain;
using QDock.Core.Orchestration;
using QDock.Core.Persistence;
using QDock.Core.Runtime;

namespace QDock.Worker;

/// <summary>
/// 空闲回收服务：每分钟扫描运行中的实例，对超过配置空闲阈值且无活跃 WebSocket 会话的实例执行优雅停机。
/// </summary>
public sealed class IdleReaperService(
    IServiceScopeFactory scopeFactory,
    IEnumerable<IRuntimeProvider> runtimeProviders,
    InstanceStateMachine stateMachine,
    ActiveSessionTracker activeSessions,
    IOptions<QDockOptions> options,
    ILogger<IdleReaperService> logger) : BackgroundService
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(ScanInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ScanAndReapAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Idle reaper scan failed; will retry on next tick.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal application shutdown.
        }
    }

    private async Task ScanAndReapAsync(CancellationToken ct)
    {
        var opts = options.Value;
        if (opts.UserInstanceIdleMinutes <= 0 && opts.SystemInstanceIdleMinutes <= 0)
        {
            return;
        }

        List<IdleCandidate> candidates;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
            candidates = await db.Instances
                .AsNoTracking()
                .Where(i => i.Status == InstanceStatus.Running)
                .Select(i => new IdleCandidate(i.Id, i.Mode, i.LastActiveAt))
                .ToListAsync(ct);
        }

        if (candidates.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var candidate in candidates)
        {
            var idleMinutes = GetIdleTimeoutMinutes(opts, candidate.Mode);
            if (idleMinutes <= 0)
            {
                continue;
            }

            var idleTimeout = TimeSpan.FromMinutes(idleMinutes);
            if (now - candidate.LastActiveAt < idleTimeout)
            {
                continue;
            }

            if (activeSessions.HasActiveSessions(candidate.Id))
            {
                continue;
            }

            await ReapInstanceAsync(candidate.Id, idleTimeout, ct);
        }
    }

    private async Task ReapInstanceAsync(string instanceId, TimeSpan idleTimeout, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();

        var instance = await db.Instances.FirstOrDefaultAsync(i => i.Id == instanceId, ct);
        if (instance is null || instance.Status != InstanceStatus.Running)
        {
            return;
        }

        // 再次校验活跃会话与最新活动时间，缩小与新建立 WebSocket 连接之间的竞态窗口。
        if (activeSessions.HasActiveSessions(instance.Id) ||
            DateTimeOffset.UtcNow - instance.LastActiveAt < idleTimeout)
        {
            return;
        }

        try
        {
            await stateMachine.TransitionAsync(
                db,
                instance,
                InstanceStatus.Stopping,
                "空闲超时，正在自动停止",
                ct: ct);
        }
        catch (Exception ex) when (ex is StateConcurrencyConflictException or InvalidStateTransitionException)
        {
            logger.LogInformation(
                "Skipped idle reaping for instance {InstanceId} because its state changed concurrently ({Reason})",
                instance.Id, ex.Message);
            return;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(instance.ContainerId))
            {
                var provider = runtimeProviders.FirstOrDefault(p => p.SupportedMode == instance.Mode)
                    ?? throw new InvalidOperationException($"No runtime provider registered for mode '{instance.Mode}'.");

                var endpoint = new RuntimeEndpoint(
                    instance.ContainerId,
                    instance.SshHostPort,
                    instance.VncHostPort,
                    instance.QmpHostPort);

                await provider.StopAsync(endpoint, graceful: true, ct);
            }

            await stateMachine.TransitionAsync(
                db,
                instance,
                InstanceStatus.Stopped,
                "空闲超时，已自动停止",
                ct: CancellationToken.None);

            logger.LogInformation(
                "Reaped idle instance {InstanceId} (mode={Mode}, idleTimeout={IdleTimeout})",
                instance.Id, instance.Mode, idleTimeout);
        }
        catch (Exception ex) when (ex is StateConcurrencyConflictException or InvalidStateTransitionException)
        {
            logger.LogInformation(
                "Idle reaping for instance {InstanceId} superseded by concurrent state change ({Reason})",
                instance.Id, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to stop idle instance {InstanceId}; transitioning to Error", instance.Id);
            if (instance.Status == InstanceStatus.Stopping)
            {
                try
                {
                    await stateMachine.TransitionAsync(
                        db,
                        instance,
                        InstanceStatus.Error,
                        $"空闲回收停止失败：{ex.Message}",
                        ct: CancellationToken.None);
                }
                catch (Exception transitionEx) when (transitionEx is StateConcurrencyConflictException or InvalidStateTransitionException)
                {
                    logger.LogInformation(
                        "Instance {InstanceId} changed state while recording idle-reap failure ({Reason})",
                        instance.Id, transitionEx.Message);
                }
                catch (Exception persistEx)
                {
                    logger.LogWarning(persistEx, "Failed to persist Error state for idle instance {InstanceId}", instance.Id);
                }
            }
        }
    }

    private static int GetIdleTimeoutMinutes(QDockOptions opts, RuntimeMode mode) => mode switch
    {
        RuntimeMode.UserModeBuild => opts.UserInstanceIdleMinutes,
        RuntimeMode.SystemModeDesktop => opts.SystemInstanceIdleMinutes,
        _ => opts.UserInstanceIdleMinutes
    };

    private sealed record IdleCandidate(string Id, RuntimeMode Mode, DateTimeOffset LastActiveAt);
}
