using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.EntityFrameworkCore;
using QDock.Core.Domain;
using QDock.Core.Orchestration;
using QDock.Core.Persistence;

namespace QDock.Api.Endpoints;

public static class VncWebSocketEndpoint
{
    private const int BufferSize = 16 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PumpShutdownTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);

    public static void MapVncWebSocket(this IEndpointRouteBuilder app)
    {
        app.Map("/ws/vnc/{instanceId}", HandleAsync);
    }

    private static async Task HandleAsync(
        HttpContext context,
        string instanceId,
        QDockDbContext db,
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
            .FirstOrDefaultAsync(i => i.Id == instanceId, context.RequestAborted);

        if (instance is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = $"Instance '{instanceId}' not found." });
            return;
        }

        if (instance.Mode != RuntimeMode.SystemModeDesktop)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Instance '{instanceId}' is not a system-mode desktop instance; VNC is only available for system-mode desktop instances."
            });
            return;
        }

        if (instance.Status is not (InstanceStatus.Starting or InstanceStatus.Running))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Instance '{instanceId}' is not ready for VNC (status: {instance.Status}); VNC is only available while Starting or Running."
            });
            return;
        }

        if (instance.VncHostPort is not > 0)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Instance '{instanceId}' does not have a valid VNC host port assigned."
            });
            return;
        }

        var vncPort = instance.VncHostPort.Value;
        var logger = loggerFactory.CreateLogger("QDock.VncProxy");

        // 固定连接宿主机回环地址，禁止客户端指定 host/port。
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            connectCts.CancelAfter(ConnectTimeout);
            await tcp.ConnectAsync(IPAddress.Loopback, vncPort, connectCts.Token);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            tcp.Dispose();
            logger.LogWarning(
                "Timed out after {TimeoutSeconds}s connecting to VNC backend for instance {InstanceId} at 127.0.0.1:{VncPort}",
                ConnectTimeout.TotalSeconds, instanceId, vncPort);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Timed out connecting to VNC backend for instance '{instanceId}' at 127.0.0.1:{vncPort}."
            });
            return;
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            tcp.Dispose();
            if (context.RequestAborted.IsCancellationRequested)
            {
                return;
            }

            logger.LogWarning(
                ex,
                "Failed to connect to VNC backend for instance {InstanceId} at 127.0.0.1:{VncPort}",
                instanceId, vncPort);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Failed to connect to VNC backend for instance '{instanceId}' at 127.0.0.1:{vncPort}: {ex.Message}"
            });
            return;
        }

        WebSocket ws;
        try
        {
            ws = await context.WebSockets.AcceptWebSocketAsync();
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        using var tcpScope = tcp;
        using var wsScope = ws;
        activeSessions.Enter(instanceId);
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            using var sendLock = new SemaphoreSlim(1, 1);
            var ct = linkedCts.Token;

            var toucher = new ActivityToucher(scopeFactory, instanceId);
            toucher.Touch();
            logger.LogInformation(
                "VNC WebSocket attached to instance {InstanceId} (127.0.0.1:{VncPort})",
                instanceId, vncPort);

            var networkStream = tcp.GetStream();
            var wsToTcpBytes = new ByteCounter();
            var tcpToWsBytes = new ByteCounter();

            var tcpToWs = PumpTcpToWsAsync(networkStream, ws, sendLock, tcpToWsBytes, toucher, ct);
            var wsToTcp = PumpWsToTcpAsync(ws, networkStream, wsToTcpBytes, toucher, logger, instanceId, ct);

            var completed = await Task.WhenAny(tcpToWs, wsToTcp);

            if (completed == tcpToWs && ws.State == WebSocketState.Open)
            {
                // VNC backend closed (e.g. VM shut down). Send a graceful close frame before cancelling the
                // receive pump: cancelling ReceiveAsync aborts the WebSocket (client sees 1006).
                using var closeCts = new CancellationTokenSource(CloseTimeout);
                await WebSocketProxyHelpers.TryCloseOutputAsync(ws, sendLock, closeCts.Token);
            }

            await linkedCts.CancelAsync();

            var pumps = Task.WhenAll(tcpToWs, wsToTcp);
            try
            {
                await pumps.WaitAsync(PumpShutdownTimeout);
            }
            catch (TimeoutException)
            {
                logger.LogDebug(
                    "VNC pumps did not stop within {Timeout}; disposing TCP connection to unblock them (instance {InstanceId})",
                    PumpShutdownTimeout, instanceId);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or SocketException or ObjectDisposedException)
            {
                // Expected on normal disconnect.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "VNC session error on instance {InstanceId}", instanceId);
            }

            if (!pumps.IsCompleted)
            {
                // Disposing the TCP connection unblocks a pending socket read.
                tcp.Dispose();
                try
                {
                    await pumps.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or WebSocketException or ObjectDisposedException or IOException or SocketException)
                {
                    logger.LogDebug(ex, "VNC pumps ended with an expected error during shutdown (instance {InstanceId})", instanceId);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "VNC session cleanup error on instance {InstanceId}", instanceId);
                }
            }

            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(CloseTimeout);
                await WebSocketProxyHelpers.TryCloseAsync(ws, sendLock, closeCts.Token);
            }

            logger.LogInformation(
                "VNC WebSocket detached from instance {InstanceId} (ws->tcp {WsToTcpBytes} bytes, tcp->ws {TcpToWsBytes} bytes)",
                instanceId, wsToTcpBytes.Value, tcpToWsBytes.Value);
        }
        finally
        {
            activeSessions.Exit(instanceId);
        }
    }

    private static async Task PumpTcpToWsAsync(
        NetworkStream stream,
        WebSocket ws,
        SemaphoreSlim sendLock,
        ByteCounter totalBytes,
        ActivityToucher toucher,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), ct);
                if (read == 0)
                {
                    break;
                }

                toucher.Touch();
                totalBytes.Add(read);
                await WebSocketProxyHelpers.SendWsAsync(
                    ws, sendLock, buffer.AsMemory(0, read), WebSocketMessageType.Binary, ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task PumpWsToTcpAsync(
        WebSocket ws,
        NetworkStream stream,
        ByteCounter totalBytes,
        ActivityToucher toucher,
        ILogger logger,
        string instanceId,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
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
                    // 分片按到达顺序立即透传，不做 RFB 解析或改写。
                    if (result.Count > 0)
                    {
                        toucher.Touch();
                        totalBytes.Add(result.Count);
                        await stream.WriteAsync(buffer.AsMemory(0, result.Count), ct);
                    }
                }
                else if (result.MessageType == WebSocketMessageType.Text)
                {
                    // VNC 仅使用 Binary 帧；Text 帧记录后忽略。
                    logger.LogDebug(
                        "Ignoring text frame on VNC WebSocket for instance {InstanceId} ({ByteCount} bytes)",
                        instanceId, result.Count);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
