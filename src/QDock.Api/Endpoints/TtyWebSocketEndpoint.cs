using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.EntityFrameworkCore;
using QDock.Core.Domain;
using QDock.Core.Orchestration;
using QDock.Core.Persistence;

namespace QDock.Api.Endpoints;

public static class TtyWebSocketEndpoint
{
    private const int BufferSize = 16 * 1024;
    private const int MaxControlMessageBytes = 64 * 1024;
    private static readonly TimeSpan ActivityFlushInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PumpShutdownTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);

    private sealed record ControlMessage(string? Type, int? Cols, int? Rows);

    private sealed class ByteCounter
    {
        private long _value;

        public long Value => Interlocked.Read(ref _value);

        public void Add(int count) => Interlocked.Add(ref _value, count);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static void MapTtyWebSocket(this IEndpointRouteBuilder app)
    {
        app.Map("/ws/tty/{instanceId}", HandleAsync);
    }

    private static async Task HandleAsync(
        HttpContext context,
        string instanceId,
        QDockDbContext db,
        IDockerClient dockerClient,
        IServiceScopeFactory scopeFactory,
        ActiveSessionTracker activeSessions,
        ILoggerFactory loggerFactory)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "WebSocket connection required." });
            return;
        }

        var instance = await db.Instances
            .AsNoTracking()
            .Include(i => i.Template)
            .FirstOrDefaultAsync(i => i.Id == instanceId, context.RequestAborted);

        if (instance is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = $"Instance '{instanceId}' not found." });
            return;
        }

        if (instance.Status != InstanceStatus.Running || string.IsNullOrWhiteSpace(instance.ContainerId))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new { error = $"Instance '{instanceId}' is not running (status: {instance.Status})." });
            return;
        }

        if (instance.Mode != RuntimeMode.UserModeBuild)
        {
            context.Response.StatusCode = StatusCodes.Status501NotImplemented;
            await context.Response.WriteAsJsonAsync(new { error = "System-mode SSH TTY bridge is not yet implemented." });
            return;
        }

        var logger = loggerFactory.CreateLogger("QDock.TtyProxy");
        var shellPath = string.IsNullOrWhiteSpace(instance.Template?.ShellPath)
            ? "/bin/sh"
            : instance.Template.ShellPath;

        // Create and start the exec BEFORE accepting the WebSocket so failures (container exited,
        // missing shell, Docker error) can be reported as an HTTP error instead of aborting the socket.
        string execId;
        MultiplexedStream execStream;
        try
        {
            var exec = await dockerClient.Exec.CreateContainerExecAsync(
                instance.ContainerId,
                new ContainerExecCreateParameters
                {
                    AttachStdin = true,
                    AttachStdout = true,
                    AttachStderr = true,
                    TTY = true,
                    Cmd = [shellPath],
                    Env = ["TERM=xterm-256color"]
                },
                context.RequestAborted);

            execId = exec.ID;
            execStream = await dockerClient.Exec.StartContainerExecAsync(
                execId,
                new ContainerExecStartParameters { TTY = true },
                context.RequestAborted);
        }
        catch (DockerApiException ex)
        {
            logger.LogWarning(ex, "Failed to start exec for instance {InstanceId}", instanceId);
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Failed to attach terminal to instance '{instanceId}': {ex.Message}"
            });
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to start exec for instance {InstanceId}", instanceId);
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Failed to attach terminal to instance '{instanceId}': {ex.Message}"
            });
            return;
        }

        using var stream = execStream;
        using var ws = await context.WebSockets.AcceptWebSocketAsync();
        activeSessions.Enter(instanceId);
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            using var sendLock = new SemaphoreSlim(1, 1);
            var ct = linkedCts.Token;

            long lastTouchTicks = 0;
            void TouchActivity()
            {
                var nowTicks = DateTimeOffset.UtcNow.Ticks;
                var prev = Interlocked.Read(ref lastTouchTicks);
                if (nowTicks - prev < ActivityFlushInterval.Ticks)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref lastTouchTicks, nowTicks, prev) == prev)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var scope = scopeFactory.CreateScope();
                            var scopedDb = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
                            await scopedDb.Instances
                                .Where(i => i.Id == instanceId)
                                .ExecuteUpdateAsync(s => s.SetProperty(i => i.LastActiveAt, DateTimeOffset.UtcNow));
                        }
                        catch
                        {
                            // Non-critical telemetry update.
                        }
                    });
                }
            }

            TouchActivity();
            logger.LogInformation("TTY WebSocket attached to instance {InstanceId} (exec {ExecId})", instanceId, execId);

            var wsToContainerBytes = new ByteCounter();
            var containerToWsBytes = new ByteCounter();

            var containerToWs = PumpContainerToWsAsync(stream, ws, sendLock, containerToWsBytes, TouchActivity, ct);
            var wsToContainer = PumpWsToContainerAsync(ws, stream, dockerClient, execId, sendLock, wsToContainerBytes, TouchActivity, logger, ct);

            var completed = await Task.WhenAny(containerToWs, wsToContainer);

            if (completed == containerToWs && ws.State == WebSocketState.Open)
            {
                // Container PTY ended (e.g. the user typed `exit`). Send a graceful close frame before
                // cancelling the receive pump: cancelling ReceiveAsync aborts the WebSocket (client sees 1006).
                using var closeCts = new CancellationTokenSource(CloseTimeout);
                await TryCloseOutputAsync(ws, sendLock, closeCts.Token);
            }

            await linkedCts.CancelAsync();

            var pumps = Task.WhenAll(containerToWs, wsToContainer);
            try
            {
                await pumps.WaitAsync(PumpShutdownTimeout);
            }
            catch (TimeoutException)
            {
                logger.LogDebug(
                    "TTY pumps did not stop within {Timeout}; disposing exec stream to unblock them (instance {InstanceId})",
                    PumpShutdownTimeout, instanceId);
            }
            catch (OperationCanceledException)
            {
                // Expected on normal disconnect.
            }
            catch (WebSocketException)
            {
                // Expected when client closes abruptly.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "TTY session error on instance {InstanceId}", instanceId);
            }

            if (!pumps.IsCompleted)
            {
                // Disposing the exec stream unblocks a read that ignores cancellation.
                stream.Dispose();
                try
                {
                    await pumps.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or WebSocketException or ObjectDisposedException or IOException)
                {
                    logger.LogDebug(ex, "TTY pumps ended with an expected error during shutdown (instance {InstanceId})", instanceId);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "TTY session cleanup error on instance {InstanceId}", instanceId);
                }
            }

            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(CloseTimeout);
                await TryCloseAsync(ws, sendLock, closeCts.Token);
            }

            logger.LogInformation(
                "TTY WebSocket detached from instance {InstanceId} (ws->container {WsToContainerBytes} bytes, container->ws {ContainerToWsBytes} bytes)",
                instanceId, wsToContainerBytes.Value, containerToWsBytes.Value);
        }
        finally
        {
            activeSessions.Exit(instanceId);
        }
    }

    private static async Task SendWsAsync(
        WebSocket ws,
        SemaphoreSlim sendLock,
        ReadOnlyMemory<byte> payload,
        WebSocketMessageType messageType,
        CancellationToken ct)
    {
        // WebSocket allows only one outstanding send at a time; both pumps share this lock.
        await sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(payload, messageType, endOfMessage: true, ct);
            }
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task TryCloseOutputAsync(WebSocket ws, SemaphoreSlim sendLock, CancellationToken ct)
    {
        try
        {
            await sendLock.WaitAsync(ct);
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Session ended", ct);
                }
            }
            finally
            {
                sendLock.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // Best-effort close.
        }
    }

    private static async Task TryCloseAsync(WebSocket ws, SemaphoreSlim sendLock, CancellationToken ct)
    {
        try
        {
            await sendLock.WaitAsync(ct);
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Session ended", ct);
                }
            }
            finally
            {
                sendLock.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // Best-effort close.
        }
    }

    private static async Task PumpContainerToWsAsync(
        MultiplexedStream stream,
        WebSocket ws,
        SemaphoreSlim sendLock,
        ByteCounter totalBytes,
        Action touchActivity,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var result = await stream.ReadOutputAsync(buffer, 0, buffer.Length, ct);
                if (result.EOF)
                {
                    break;
                }

                if (result.Count > 0)
                {
                    touchActivity();
                    totalBytes.Add(result.Count);
                    await SendWsAsync(ws, sendLock, buffer.AsMemory(0, result.Count), WebSocketMessageType.Binary, ct);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task PumpWsToContainerAsync(
        WebSocket ws,
        MultiplexedStream stream,
        IDockerClient dockerClient,
        string execId,
        SemaphoreSlim sendLock,
        ByteCounter totalBytes,
        Action touchActivity,
        ILogger logger,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        using var controlBuffer = new MemoryStream(capacity: 256);
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    // Fragments of a binary message arrive in order, so they can be forwarded to the TTY immediately.
                    if (result.Count > 0)
                    {
                        touchActivity();
                        totalBytes.Add(result.Count);
                        await stream.WriteAsync(buffer, 0, result.Count, ct);
                    }
                }
                else if (result.MessageType == WebSocketMessageType.Text)
                {
                    touchActivity();
                    controlBuffer.Write(buffer, 0, result.Count);

                    if (controlBuffer.Length > MaxControlMessageBytes)
                    {
                        logger.LogWarning(
                            "TTY WS->Container control frame exceeds {MaxBytes} bytes, closing session (exec {ExecId})",
                            MaxControlMessageBytes, execId);
                        break;
                    }

                    if (result.EndOfMessage)
                    {
                        var text = Encoding.UTF8.GetString(controlBuffer.GetBuffer(), 0, (int)controlBuffer.Length);
                        controlBuffer.SetLength(0);
                        await HandleControlFrameAsync(text, ws, dockerClient, execId, sendLock, logger, ct);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task HandleControlFrameAsync(
        string json,
        WebSocket ws,
        IDockerClient dockerClient,
        string execId,
        SemaphoreSlim sendLock,
        ILogger logger,
        CancellationToken ct)
    {
        ControlMessage? msg;
        try
        {
            msg = JsonSerializer.Deserialize<ControlMessage>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return;
        }

        if (msg?.Type is null)
        {
            return;
        }

        if (msg.Type.Equals("resize", StringComparison.OrdinalIgnoreCase) &&
            msg.Cols is > 0 and <= 1000 &&
            msg.Rows is > 0 and <= 500)
        {
            try
            {
                await dockerClient.Exec.ResizeExecTtyAsync(
                    execId,
                    new ContainerResizeParameters
                    {
                        Width = msg.Cols.Value,
                        Height = msg.Rows.Value
                    },
                    ct);
            }
            catch (DockerApiException ex)
            {
                // Resizing is best-effort: a not-yet-ready or already-exited exec must not kill the session.
                logger.LogDebug(ex, "TTY resize failed for exec {ExecId} ({Cols}x{Rows})", execId, msg.Cols.Value, msg.Rows.Value);
            }
        }
        else if (msg.Type.Equals("ping", StringComparison.OrdinalIgnoreCase) &&
                 ws.State == WebSocketState.Open)
        {
            var pong = Encoding.UTF8.GetBytes("""{"type":"pong"}""");
            await SendWsAsync(ws, sendLock, pong, WebSocketMessageType.Text, ct);
        }
    }
}
