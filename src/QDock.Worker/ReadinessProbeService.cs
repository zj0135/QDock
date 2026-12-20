using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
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
/// 异步就绪探测服务：每 2 秒轮询处于 Starting 的实例，校验容器存活并按模式判定就绪
/// （系统级必须读取到 SSH 协议 Banner），同时为启动中的系统级实例维护唯一的串口日志泵并推送 SignalR。
/// </summary>
public sealed class ReadinessProbeService(
    IDockerClient dockerClient,
    IServiceScopeFactory scopeFactory,
    IEnumerable<IRuntimeProvider> runtimeProviders,
    InstanceStateMachine stateMachine,
    ISerialLogNotifier serialLogNotifier,
    IOptions<QDockOptions> options,
    ILogger<ReadinessProbeService> logger) : BackgroundService
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SshProbeTimeout = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan PumpShutdownTimeout = TimeSpan.FromSeconds(3);
    private const int DefaultStartupTimeoutSeconds = 300;
    private const int SshBannerMaxBytes = 255;
    private const int MaxSerialLineLength = 4096;

    private readonly Lock _pumpGate = new();
    private readonly ConcurrentDictionary<string, SerialLogPump> _serialPumps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _startingSince = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(ProbeInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ProbeStartingInstancesAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Readiness probe round failed; will retry on next tick.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal application shutdown.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // 先停止探测循环（取消 stoppingToken 并等待 ExecuteAsync 退出），确保不会再有新的日志泵被创建，
        // 再统一取消并等待所有日志泵结束，避免清理后仍遗留未跟踪的日志泵。
        await base.StopAsync(cancellationToken);

        List<SerialLogPump> pumps;
        lock (_pumpGate)
        {
            pumps = [.. _serialPumps.Values];
            _serialPumps.Clear();
        }

        _startingSince.Clear();
        foreach (var pump in pumps)
        {
            CancelPump(pump);
        }

        if (pumps.Count == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(pumps.Select(p => p.Completion)).WaitAsync(PumpShutdownTimeout);
        }
        catch (TimeoutException)
        {
            logger.LogDebug(
                "Serial log pumps did not stop within {Timeout} during service shutdown.",
                PumpShutdownTimeout);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Serial log pumps ended with errors during service shutdown.");
        }
    }

    /// <summary>
    /// 立即停止并移除指定实例的串口日志泵（供实例离开 Starting 或被销毁时调用）。
    /// </summary>
    public void StopSerialLogPump(string instanceId)
    {
        _startingSince.TryRemove(instanceId, out _);
        if (_serialPumps.TryRemove(instanceId, out var pump))
        {
            CancelPump(pump);
        }
    }

    private async Task ProbeStartingInstancesAsync(CancellationToken ct)
    {
        List<StartingInstance> startingInstances;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
            startingInstances = await db.Instances
                .AsNoTracking()
                .Where(i => i.Status == InstanceStatus.Starting)
                .Select(i => new StartingInstance(
                    i.Id,
                    i.Mode,
                    i.ContainerId,
                    i.SshHostPort,
                    i.VncHostPort,
                    i.QmpHostPort,
                    i.LastActiveAt))
                .ToListAsync(ct);
        }

        var startingIds = new HashSet<string>(StringComparer.Ordinal);
        var activePumpIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snapshot in startingInstances)
        {
            startingIds.Add(snapshot.Id);
            _startingSince.TryAdd(snapshot.Id, snapshot.LastActiveAt);

            if (snapshot.Mode == RuntimeMode.SystemModeDesktop && !string.IsNullOrWhiteSpace(snapshot.ContainerId))
            {
                activePumpIds.Add(snapshot.Id);
                EnsureSerialLogPump(snapshot.Id, snapshot.ContainerId);
            }
        }

        PruneStartingSince(startingIds);
        StopInactivePumps(activePumpIds);

        foreach (var snapshot in startingInstances)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await ProbeInstanceAsync(snapshot, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is StateConcurrencyConflictException or InvalidStateTransitionException)
            {
                logger.LogInformation(
                    "Ignored readiness probe transition for instance {InstanceId} due to concurrent state change ({Reason})",
                    snapshot.Id, ex.Message);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to probe readiness for instance {InstanceId}; will retry on next tick.",
                    snapshot.Id);
            }
        }
    }

    private async Task ProbeInstanceAsync(StartingInstance snapshot, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
        var instance = await db.Instances.FirstOrDefaultAsync(i => i.Id == snapshot.Id, ct);
        if (instance is null || instance.Status != InstanceStatus.Starting)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(instance.ContainerId))
        {
            await MarkStartupFailedAsync(db, instance, "启动期间容器已退出或不存在（未记录容器 ID）", providerToStop: null);
            return;
        }

        var provider = runtimeProviders.FirstOrDefault(p => p.SupportedMode == instance.Mode);
        if (provider is null)
        {
            await MarkStartupFailedAsync(db, instance, $"启动期间未找到运行时提供者（模式 {instance.Mode}）", providerToStop: null);
            return;
        }

        var endpoint = new RuntimeEndpoint(
            instance.ContainerId,
            instance.SshHostPort,
            instance.VncHostPort,
            instance.QmpHostPort);

        bool containerAlive;
        try
        {
            containerAlive = await provider.ProbeReadyAsync(endpoint, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Container liveness probe failed for instance {InstanceId} (container {ContainerId}); will retry.",
                instance.Id, instance.ContainerId);

            if (IsStartupTimedOut(instance, snapshot))
            {
                await MarkStartupFailedAsync(db, instance, BuildTimeoutMessage(instance.Mode), provider);
            }

            return;
        }

        if (!containerAlive)
        {
            await MarkStartupFailedAsync(db, instance, "启动期间容器已退出或不存在", providerToStop: null);
            return;
        }

        if (instance.Mode == RuntimeMode.UserModeBuild)
        {
            await TransitionToRunningAsync(db, instance);
            return;
        }

        var sshReady = false;
        if (instance.SshHostPort is > 0 and var sshPort)
        {
            sshReady = await ProbeSshBannerAsync(sshPort, ct);
        }

        if (sshReady)
        {
            await TransitionToRunningAsync(db, instance);
            logger.LogInformation(
                "System instance {InstanceId} is ready: SSH banner detected on 127.0.0.1:{SshPort}.",
                instance.Id, instance.SshHostPort);
            return;
        }

        if (IsStartupTimedOut(instance, snapshot))
        {
            await MarkStartupFailedAsync(db, instance, BuildTimeoutMessage(instance.Mode), provider);
        }
    }

    private async Task TransitionToRunningAsync(QDockDbContext db, Instance instance)
    {
        try
        {
            await stateMachine.TransitionAsync(
                db,
                instance,
                InstanceStatus.Running,
                ct: CancellationToken.None);
            StopSerialLogPump(instance.Id);
        }
        catch (Exception ex) when (ex is StateConcurrencyConflictException or InvalidStateTransitionException)
        {
            logger.LogInformation(
                "Ignored readiness transition for instance {InstanceId} due to concurrent state change ({Reason})",
                instance.Id, ex.Message);
        }
    }

    private async Task MarkStartupFailedAsync(
        QDockDbContext db,
        Instance instance,
        string message,
        IRuntimeProvider? providerToStop)
    {
        var endpoint = string.IsNullOrWhiteSpace(instance.ContainerId)
            ? null
            : new RuntimeEndpoint(
                instance.ContainerId,
                instance.SshHostPort,
                instance.VncHostPort,
                instance.QmpHostPort);

        StopSerialLogPump(instance.Id);

        if (providerToStop is not null && endpoint is not null)
        {
            try
            {
                // 仅停止容器释放 CPU/内存，不删除差分盘与 artifacts，保留 Error 语义便于排查或销毁。
                await providerToStop.StopAsync(endpoint, graceful: false, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to stop container {ContainerId} for instance {InstanceId} after startup failure.",
                    endpoint.ContainerId, instance.Id);
            }
        }

        try
        {
            await stateMachine.TransitionAsync(
                db,
                instance,
                InstanceStatus.Error,
                message,
                ct: CancellationToken.None);
            logger.LogWarning(
                "Instance {InstanceId} failed to become ready: {Message}",
                instance.Id, message);
        }
        catch (Exception ex) when (ex is StateConcurrencyConflictException or InvalidStateTransitionException)
        {
            logger.LogInformation(
                "Ignored startup failure transition for instance {InstanceId} due to concurrent state change ({Reason})",
                instance.Id, ex.Message);
        }
    }

    private bool IsStartupTimedOut(Instance instance, StartingInstance snapshot)
    {
        var startedAt = _startingSince.TryGetValue(instance.Id, out var since)
            ? since
            : snapshot.LastActiveAt;
        return DateTimeOffset.UtcNow - startedAt >= TimeSpan.FromSeconds(ResolveStartupTimeoutSeconds());
    }

    private int ResolveStartupTimeoutSeconds()
    {
        var configured = options.Value.SystemStartupTimeoutSeconds;
        return configured > 0 ? configured : DefaultStartupTimeoutSeconds;
    }

    private string BuildTimeoutMessage(RuntimeMode mode)
    {
        var timeoutSeconds = ResolveStartupTimeoutSeconds();
        return mode == RuntimeMode.SystemModeDesktop
            ? $"启动超时（{timeoutSeconds} 秒）：未检测到 SSH Banner"
            : $"启动超时（{timeoutSeconds} 秒）：容器未就绪";
    }

    /// <summary>
    /// 连接 127.0.0.1:{port} 并读取 SSH 协议 Banner（最多 255 字节或首行换行），
    /// 必须以 "SSH-" 开头才视为就绪，避免 QEMU SLIRP hostfwd 在 Guest 未启动 sshd 时仅 TCP 握手成功造成误判。
    /// </summary>
    private static async Task<bool> ProbeSshBannerAsync(int port, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SshProbeTimeout);
        var token = timeoutCts.Token;

        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            using var stream = client.GetStream();
            var buffer = new byte[SshBannerMaxBytes];
            var total = 0;

            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token);
                if (read <= 0)
                {
                    break;
                }

                total += read;
                var span = buffer.AsSpan(0, total);
                if (span.IndexOf((byte)'\n') >= 0)
                {
                    break;
                }

                if (total >= 4)
                {
                    var prefix = span[..4];
                    if (prefix.SequenceEqual("SSH-"u8))
                    {
                        return true;
                    }

                    if (!"SSH-"u8.StartsWith(span[..Math.Min(total, 4)]))
                    {
                        return false;
                    }
                }
            }

            return total >= 4 && buffer.AsSpan(0, 4).SequenceEqual("SSH-"u8);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // Probe timeout (TCP connect or banner read exceeded SshProbeTimeout).
            return false;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    private void EnsureSerialLogPump(string instanceId, string containerId)
    {
        lock (_pumpGate)
        {
            if (_serialPumps.TryGetValue(instanceId, out var existing))
            {
                if (string.Equals(existing.ContainerId, containerId, StringComparison.Ordinal))
                {
                    // 同一实例/容器仅允许一个日志泵，避免重复订阅导致日志重复推送。
                    return;
                }

                _serialPumps.TryRemove(instanceId, out _);
                CancelPump(existing);
            }

            var cts = new CancellationTokenSource();
            var pump = new SerialLogPump(instanceId, containerId, cts);
            _serialPumps[instanceId] = pump;
            pump.Completion = Task.Run(() => RunSerialLogPumpAsync(pump, cts.Token), CancellationToken.None);
            ObservePumpCompletion(pump);
        }
    }

    private async Task RunSerialLogPumpAsync(SerialLogPump pump, CancellationToken ct)
    {
        try
        {
            using var multiplexedStream = await dockerClient.Containers.GetContainerLogsAsync(
                pump.ContainerId,
                new ContainerLogsParameters
                {
                    ShowStdout = true,
                    ShowStderr = true,
                    Follow = true,
                    Timestamps = false
                },
                ct);

            Task OnLineAsync(string line) => EmitSerialLineAsync(pump.InstanceId, line, ct);
            var stdout = new Utf8LineAccumulator(MaxSerialLineLength, OnLineAsync);
            var stderr = new Utf8LineAccumulator(MaxSerialLineLength, OnLineAsync);

            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                while (true)
                {
                    var read = await multiplexedStream.ReadOutputAsync(buffer, 0, buffer.Length, ct);
                    if (read.EOF)
                    {
                        break;
                    }

                    if (read.Count <= 0)
                    {
                        continue;
                    }

                    var accumulator = read.Target == MultiplexedStream.TargetStream.StandardError
                        ? stderr
                        : stdout;
                    await accumulator.AppendAsync(buffer, read.Count);
                }

                await stdout.FlushAsync();
                await stderr.FlushAsync();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Instance left Starting, container exited, or service is stopping.
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Serial log pump stopped for instance {InstanceId} (container {ContainerId}).",
                pump.InstanceId, pump.ContainerId);
        }
    }

    private async Task EmitSerialLineAsync(string instanceId, string line, CancellationToken ct)
    {
        try
        {
            await serialLogNotifier.SerialLogReceivedAsync(instanceId, line, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to broadcast serial log line for instance {InstanceId}.", instanceId);
        }
    }

    private void StopInactivePumps(HashSet<string> activeInstanceIds)
    {
        foreach (var instanceId in _serialPumps.Keys)
        {
            if (activeInstanceIds.Contains(instanceId))
            {
                continue;
            }

            if (_serialPumps.TryRemove(instanceId, out var pump))
            {
                CancelPump(pump);
            }
        }
    }

    private void PruneStartingSince(HashSet<string> startingIds)
    {
        foreach (var instanceId in _startingSince.Keys)
        {
            if (!startingIds.Contains(instanceId))
            {
                _startingSince.TryRemove(instanceId, out _);
            }
        }
    }

    private static void CancelPump(SerialLogPump pump)
    {
        try
        {
            pump.CancellationTokenSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Pump already finished.
        }
    }

    private static void ObservePumpCompletion(SerialLogPump pump)
    {
        _ = pump.Completion.ContinueWith(
            static (t, state) =>
            {
                _ = t.Exception;
                var completedPump = (SerialLogPump)state!;
                try
                {
                    completedPump.CancellationTokenSource.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed.
                }
            },
            pump,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private sealed record StartingInstance(
        string Id,
        RuntimeMode Mode,
        string? ContainerId,
        int? SshHostPort,
        int? VncHostPort,
        int? QmpHostPort,
        DateTimeOffset LastActiveAt);

    private sealed class SerialLogPump(string instanceId, string containerId, CancellationTokenSource cts)
    {
        public string InstanceId { get; } = instanceId;
        public string ContainerId { get; } = containerId;
        public CancellationTokenSource CancellationTokenSource { get; } = cts;
        public Task Completion { get; set; } = Task.CompletedTask;
    }

    private sealed class Utf8LineAccumulator(int maxLineLength, Func<string, Task> onLine)
    {
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private readonly StringBuilder _line = new();
        private char[] _charBuffer = new char[1024];

        public Task AppendAsync(byte[] buffer, int count)
        {
            var maxChars = Encoding.UTF8.GetMaxCharCount(count);
            if (_charBuffer.Length < maxChars)
            {
                _charBuffer = new char[maxChars];
            }

            var charCount = _decoder.GetChars(buffer, 0, count, _charBuffer, 0, flush: false);
            return EmitCompleteLinesAsync(_charBuffer.AsMemory(0, charCount));
        }

        public async Task FlushAsync()
        {
            var charCount = _decoder.GetChars(ReadOnlySpan<byte>.Empty, _charBuffer, flush: true);
            if (charCount > 0)
            {
                await EmitCompleteLinesAsync(_charBuffer.AsMemory(0, charCount));
            }

            if (_line.Length > 0)
            {
                var trailing = TakeLineAndClear();
                await onLine(trailing);
            }
        }

        private async Task EmitCompleteLinesAsync(ReadOnlyMemory<char> chars)
        {
            var start = 0;
            while (start < chars.Length)
            {
                var newlineOffset = chars.Span[start..].IndexOf('\n');
                if (newlineOffset < 0)
                {
                    AppendCapped(chars.Span[start..]);
                    return;
                }

                AppendCapped(chars.Span.Slice(start, newlineOffset));
                var lineText = TakeLineAndClear();
                await onLine(lineText);
                start += newlineOffset + 1;
            }
        }

        private void AppendCapped(ReadOnlySpan<char> chars)
        {
            var remaining = maxLineLength - _line.Length;
            if (remaining <= 0)
            {
                return;
            }

            _line.Append(chars.Length <= remaining ? chars : chars[..remaining]);
        }

        private string TakeLineAndClear()
        {
            var length = _line.Length;
            if (length > 0 && _line[length - 1] == '\r')
            {
                length--;
            }

            var line = _line.ToString(0, length);
            _line.Clear();
            return line;
        }
    }
}
