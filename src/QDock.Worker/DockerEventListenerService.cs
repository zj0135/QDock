using System.Threading.Channels;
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
/// Docker 容器事件监听服务：实时订阅 managed-by=qdock 容器的 die / oom / destroy 事件，
/// 秒级同步异常退出或外部销毁至状态机与 SignalR，并在断连时按指数退避自动重连。
/// </summary>
public sealed class DockerEventListenerService(
    IDockerClient dockerClient,
    IServiceScopeFactory scopeFactory,
    InstanceStateMachine stateMachine,
    ILogger<DockerEventListenerService> logger) : BackgroundService
{
    private static readonly TimeSpan[] BackoffDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30)
    ];

    private static readonly TimeSpan HealthyStreamResetThreshold = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OomMarkerTtl = TimeSpan.FromMinutes(2);

    // 仅由单消费者顺序访问，用于关联同一容器先后到达的 oom 与 die 事件。
    private readonly Dictionary<string, DateTimeOffset> _recentOomMarkers = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backoffIndex = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            var connectedAt = DateTimeOffset.UtcNow;
            var receivedAnyEvent = false;

            try
            {
                await MonitorOnceAsync(() => receivedAnyEvent = true, stoppingToken);

                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                if (receivedAnyEvent || DateTimeOffset.UtcNow - connectedAt >= HealthyStreamResetThreshold)
                {
                    backoffIndex = 0;
                }

                var delay = BackoffDelays[backoffIndex];
                backoffIndex = Math.Min(backoffIndex + 1, BackoffDelays.Length - 1);

                logger.LogWarning(
                    "Docker event stream ended unexpectedly; reconnecting in {DelaySeconds}s.",
                    (int)delay.TotalSeconds);
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (receivedAnyEvent || DateTimeOffset.UtcNow - connectedAt >= HealthyStreamResetThreshold)
                {
                    backoffIndex = 0;
                }

                var delay = BackoffDelays[backoffIndex];
                backoffIndex = Math.Min(backoffIndex + 1, BackoffDelays.Length - 1);

                logger.LogWarning(
                    ex,
                    "Docker event stream disconnected or unavailable; retrying in {DelaySeconds}s.",
                    (int)delay.TotalSeconds);

                try
                {
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task MonitorOnceAsync(Action onEventReceived, CancellationToken ct)
    {
        var parameters = new ContainerEventsParameters
        {
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["type"] = new Dictionary<string, bool> { ["container"] = true },
                ["label"] = new Dictionary<string, bool> { ["managed-by=qdock"] = true },
                ["event"] = new Dictionary<string, bool>
                {
                    ["die"] = true,
                    ["oom"] = true,
                    ["destroy"] = true
                }
            }
        };

        var channel = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        var consumerTask = ConsumeEventsAsync(channel.Reader, onEventReceived, ct);
        try
        {
            logger.LogInformation("Subscribed to Docker container events (managed-by=qdock: die, oom, destroy).");
            await dockerClient.System.MonitorEventsAsync(
                parameters,
                new ChannelProgress(channel.Writer),
                ct);
        }
        finally
        {
            channel.Writer.TryComplete();
            try
            {
                await consumerTask;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Normal shutdown.
            }
        }
    }

    private async Task ConsumeEventsAsync(
        ChannelReader<Message> reader,
        Action onEventReceived,
        CancellationToken ct)
    {
        await foreach (var message in reader.ReadAllAsync(ct))
        {
            onEventReceived();
            try
            {
                await HandleEventAsync(message, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is StateConcurrencyConflictException or InvalidStateTransitionException)
            {
                logger.LogInformation(
                    "Ignored Docker {Action} event for container {ContainerId} due to concurrent state transition ({Reason})",
                    message.Action, message.Actor?.ID, ex.Message);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to process Docker {Action} event for container {ContainerId}",
                    message.Action, message.Actor?.ID);
            }
        }
    }

    private async Task HandleEventAsync(Message message, CancellationToken ct)
    {
        var action = message.Action;
        if (string.IsNullOrWhiteSpace(action))
        {
            return;
        }

        var attributes = message.Actor?.Attributes;
        if (ShouldIgnoreContainer(attributes))
        {
            return;
        }

        var containerId = message.Actor?.ID;
        string? instanceId = null;
        if (attributes is not null &&
            attributes.TryGetValue("instance-id", out var rawInstanceId) &&
            !string.IsNullOrWhiteSpace(rawInstanceId))
        {
            instanceId = rawInstanceId;
        }

        if (string.IsNullOrWhiteSpace(instanceId) && string.IsNullOrWhiteSpace(containerId))
        {
            return;
        }

        if (action.Equals("oom", StringComparison.OrdinalIgnoreCase))
        {
            RecordOomMarker(containerId, instanceId);
            await HandleOomAsync(instanceId, containerId, ct);
        }
        else if (action.Equals("die", StringComparison.OrdinalIgnoreCase))
        {
            await HandleDieAsync(instanceId, containerId, attributes, ct);
        }
        else if (action.Equals("destroy", StringComparison.OrdinalIgnoreCase))
        {
            await HandleDestroyAsync(instanceId, containerId, ct);
        }
    }

    private async Task HandleOomAsync(string? instanceId, string? containerId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();

        var instance = await FindRunningInstanceAsync(db, instanceId, containerId, ct);
        if (instance is null)
        {
            return;
        }

        await stateMachine.TransitionAsync(
            db,
            instance,
            InstanceStatus.Error,
            "容器因内存不足（OOMKill）被终止",
            ct: ct);

        logger.LogWarning(
            "Instance {InstanceId} (container {ContainerId}) terminated by OOMKill; marked as Error.",
            instance.Id, containerId);
    }

    private async Task HandleDieAsync(
        string? instanceId,
        string? containerId,
        IDictionary<string, string>? attributes,
        CancellationToken ct)
    {
        var isOom = HasRecentOomMarker(containerId, instanceId);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();

        var instance = await FindRunningInstanceAsync(db, instanceId, containerId, ct);
        if (instance is null)
        {
            return;
        }

        string? exitCodeRaw = null;
        if (attributes is not null && attributes.TryGetValue("exitCode", out var raw))
        {
            exitCodeRaw = raw?.Trim();
        }

        if (!isOom && string.Equals(exitCodeRaw, "0", StringComparison.Ordinal))
        {
            await stateMachine.TransitionAsync(
                db,
                instance,
                InstanceStatus.Stopping,
                "容器已正常退出，正在同步状态",
                ct: ct);

            await stateMachine.TransitionAsync(
                db,
                instance,
                InstanceStatus.Stopped,
                "容器已正常退出（退出码 0）",
                ct: CancellationToken.None);

            logger.LogInformation(
                "Instance {InstanceId} (container {ContainerId}) exited cleanly with code 0; marked as Stopped.",
                instance.Id, containerId);
            return;
        }

        var errorMessage = isOom
            ? string.IsNullOrWhiteSpace(exitCodeRaw)
                ? "容器因内存不足（OOMKill）被终止"
                : $"容器因内存不足（OOMKill）被终止（退出码 {exitCodeRaw}）"
            : string.IsNullOrWhiteSpace(exitCodeRaw)
                ? "容器异常退出（未知退出码）"
                : $"容器异常退出（退出码 {exitCodeRaw}）";

        await stateMachine.TransitionAsync(
            db,
            instance,
            InstanceStatus.Error,
            errorMessage,
            ct: ct);

        logger.LogWarning(
            "Instance {InstanceId} (container {ContainerId}) died unexpectedly (exitCode={ExitCode}, oom={IsOom}); marked as Error.",
            instance.Id, containerId, exitCodeRaw ?? "unknown", isOom);
    }

    private async Task HandleDestroyAsync(string? instanceId, string? containerId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();

        var instance = await FindRunningInstanceAsync(db, instanceId, containerId, ct);
        if (instance is null)
        {
            return;
        }

        await stateMachine.TransitionAsync(
            db,
            instance,
            InstanceStatus.Error,
            "容器被外部移除",
            mutate: i => i.ContainerId = null,
            ct: ct);

        logger.LogWarning(
            "Container {ContainerId} for running instance {InstanceId} was destroyed externally; marked as Error.",
            containerId, instance.Id);
    }

    private static async Task<Instance?> FindRunningInstanceAsync(
        QDockDbContext db,
        string? instanceId,
        string? containerId,
        CancellationToken ct)
    {
        Instance? instance = null;
        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            instance = await db.Instances.FirstOrDefaultAsync(i => i.Id == instanceId, ct);
        }
        else if (!string.IsNullOrWhiteSpace(containerId))
        {
            instance = await db.Instances.FirstOrDefaultAsync(i => i.ContainerId == containerId, ct);
        }

        if (instance is null || instance.Status != InstanceStatus.Running)
        {
            return null;
        }

        // 若记录已绑定其他容器 ID，说明该事件来自旧容器，直接忽略。
        if (!string.IsNullOrWhiteSpace(instance.ContainerId) &&
            !string.IsNullOrWhiteSpace(containerId) &&
            !string.Equals(instance.ContainerId, containerId, StringComparison.Ordinal))
        {
            return null;
        }

        return instance;
    }

    private static bool ShouldIgnoreContainer(IDictionary<string, string>? attributes)
    {
        if (attributes is null)
        {
            return false;
        }

        if (attributes.TryGetValue("build-job-id", out var buildJobId) &&
            !string.IsNullOrWhiteSpace(buildJobId))
        {
            return true;
        }

        if (attributes.TryGetValue("purpose", out var purpose) &&
            (string.Equals(purpose, "binfmt-registration", StringComparison.Ordinal) ||
             string.Equals(purpose, "disk-provisioning", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    private void RecordOomMarker(string? containerId, string? instanceId)
    {
        var now = DateTimeOffset.UtcNow;
        PruneExpiredOomMarkers(now);

        if (!string.IsNullOrWhiteSpace(containerId))
        {
            _recentOomMarkers[$"cid:{containerId}"] = now;
        }

        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            _recentOomMarkers[$"iid:{instanceId}"] = now;
        }
    }

    private bool HasRecentOomMarker(string? containerId, string? instanceId)
    {
        var now = DateTimeOffset.UtcNow;
        PruneExpiredOomMarkers(now);

        return (!string.IsNullOrWhiteSpace(containerId) && _recentOomMarkers.ContainsKey($"cid:{containerId}")) ||
               (!string.IsNullOrWhiteSpace(instanceId) && _recentOomMarkers.ContainsKey($"iid:{instanceId}"));
    }

    private void PruneExpiredOomMarkers(DateTimeOffset now)
    {
        if (_recentOomMarkers.Count == 0)
        {
            return;
        }

        List<string>? expired = null;
        foreach (var (key, timestamp) in _recentOomMarkers)
        {
            if (now - timestamp > OomMarkerTtl)
            {
                expired ??= [];
                expired.Add(key);
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _recentOomMarkers.Remove(key);
            }
        }
    }

    private sealed class ChannelProgress(ChannelWriter<Message> writer) : IProgress<Message>
    {
        public void Report(Message value)
        {
            if (value is not null)
            {
                writer.TryWrite(value);
            }
        }
    }
}
