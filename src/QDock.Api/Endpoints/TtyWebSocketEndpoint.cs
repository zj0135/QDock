using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;
using QDock.Core.Domain;
using QDock.Core.Orchestration;
using QDock.Core.Persistence;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace QDock.Api.Endpoints;

public static class TtyWebSocketEndpoint
{
    private const int BufferSize = 16 * 1024;
    private const int MaxControlMessageBytes = 64 * 1024;
    private const string SshTerminalType = "xterm-256color";
    private const uint SshInitialColumns = 120;
    private const uint SshInitialRows = 36;
    private const int SshBufferSize = 4096;
    private static readonly TimeSpan PumpShutdownTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);

    private sealed record ControlMessage(string? Type, int? Cols, int? Rows);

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
        IOptions<QDockOptions> options,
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

        if (instance.Mode == RuntimeMode.SystemModeDesktop)
        {
            await HandleSystemModeAsync(context, instance, scopeFactory, activeSessions, options.Value, loggerFactory);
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
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new { error = $"Instance '{instanceId}' has unsupported runtime mode '{instance.Mode}'." });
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

            var toucher = new ActivityToucher(scopeFactory, instanceId);
            toucher.Touch();
            logger.LogInformation("TTY WebSocket attached to instance {InstanceId} (exec {ExecId})", instanceId, execId);

            var wsToContainerBytes = new ByteCounter();
            var containerToWsBytes = new ByteCounter();

            var containerToWs = PumpContainerToWsAsync(stream, ws, sendLock, containerToWsBytes, toucher, ct);
            var wsToContainer = PumpWsToContainerAsync(ws, stream, dockerClient, execId, sendLock, wsToContainerBytes, toucher, logger, ct);

            var completed = await Task.WhenAny(containerToWs, wsToContainer);

            if (completed == containerToWs && ws.State == WebSocketState.Open)
            {
                // Container PTY ended (e.g. the user typed `exit`). Send a graceful close frame before
                // cancelling the receive pump: cancelling ReceiveAsync aborts the WebSocket (client sees 1006).
                using var closeCts = new CancellationTokenSource(CloseTimeout);
                await WebSocketProxyHelpers.TryCloseOutputAsync(ws, sendLock, closeCts.Token);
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
                await WebSocketProxyHelpers.TryCloseAsync(ws, sendLock, closeCts.Token);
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

    private static async Task HandleSystemModeAsync(
        HttpContext context,
        Instance instance,
        IServiceScopeFactory scopeFactory,
        ActiveSessionTracker activeSessions,
        QDockOptions options,
        ILoggerFactory loggerFactory)
    {
        var instanceId = instance.Id;
        var logger = loggerFactory.CreateLogger("QDock.TtyProxy");

        if (instance.Status != InstanceStatus.Running)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Instance '{instanceId}' is not running (status: {instance.Status}); the SSH terminal is only available after the desktop instance reaches Running."
            });
            return;
        }

        if (instance.SshHostPort is not > 0)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Instance '{instanceId}' does not have a valid SSH host port assigned."
            });
            return;
        }

        var sshPort = instance.SshHostPort.Value;
        var username = options.SystemSshUsername;
        var password = options.SystemSshPassword;
        var connectTimeout = TimeSpan.FromSeconds(Math.Max(1, options.SystemSshConnectTimeoutSeconds));

        var connectionInfo = new Renci.SshNet.ConnectionInfo(
            "127.0.0.1",
            sshPort,
            username,
            new PasswordAuthenticationMethod(username, password))
        {
            Timeout = connectTimeout
        };

        PreferChaCha20Cipher(connectionInfo);

        var sshClient = new SshClient(connectionInfo);
        var connectAbandoned = 0;
        var lateShellDisposed = 0;
        Task<ShellStream>? connectTask = null;

        void DisposeLateShellOnce(ShellStream shell)
        {
            if (Interlocked.Exchange(ref lateShellDisposed, 1) != 0)
            {
                return;
            }

            try
            {
                shell.Dispose();
            }
            catch
            {
                // Best-effort cleanup of a shell that completed after cancellation/timeout.
            }
        }

        void AbandonConnect()
        {
            Interlocked.Exchange(ref connectAbandoned, 1);
            if (connectTask is { IsCompletedSuccessfully: true })
            {
                DisposeLateShellOnce(connectTask.Result);
            }
        }

        ShellStream? connectedShell;
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            connectCts.CancelAfter(connectTimeout);
            using var cancelRegistration = connectCts.Token.Register(static state =>
            {
                try
                {
                    ((SshClient)state!).Dispose();
                }
                catch
                {
                    // Best-effort cancellation of a blocking Connect().
                }
            }, sshClient);

            connectTask = Task.Run(() =>
            {
                sshClient.Connect();
                return sshClient.CreateShellStream(SshTerminalType, SshInitialColumns, SshInitialRows, 0, 0, SshBufferSize);
            });
            ObserveFault(connectTask);

            // 若连接在超时/取消后后台任务才成功返回 ShellStream，也由续延负责释放，避免泄漏。
            _ = connectTask.ContinueWith(
                t =>
                {
                    if (Volatile.Read(ref connectAbandoned) != 0 && t.IsCompletedSuccessfully)
                    {
                        DisposeLateShellOnce(t.Result);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            connectedShell = await connectTask.WaitAsync(connectCts.Token);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            AbandonConnect();
            sshClient.Dispose();
            logger.LogWarning(
                "Timed out after {TimeoutSeconds}s connecting to SSH backend for instance {InstanceId} at 127.0.0.1:{SshPort}",
                connectTimeout.TotalSeconds, instanceId, sshPort);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Timed out connecting to SSH on instance '{instanceId}' at 127.0.0.1:{sshPort}."
            });
            return;
        }
        catch (OperationCanceledException)
        {
            AbandonConnect();
            sshClient.Dispose();
            return;
        }
        catch (Exception ex)
        {
            AbandonConnect();
            sshClient.Dispose();
            if (context.RequestAborted.IsCancellationRequested)
            {
                return;
            }

            logger.LogWarning(
                ex,
                "Failed to connect to SSH backend for instance {InstanceId} at 127.0.0.1:{SshPort}",
                instanceId, sshPort);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new
            {
                error = $"Failed to connect to SSH on instance '{instanceId}' at 127.0.0.1:{sshPort}: {ex.Message}"
            });
            return;
        }

        var shellStream = connectedShell;
        WebSocket ws;
        try
        {
            ws = await context.WebSockets.AcceptWebSocketAsync();
        }
        catch
        {
            DisposeSshQuietly(sshClient, shellStream);
            throw;
        }

        using var wsScope = ws;
        activeSessions.Enter(instanceId);
        var resourcesDisposed = 0;
        void DisposeSshResources()
        {
            if (Interlocked.Exchange(ref resourcesDisposed, 1) == 0)
            {
                DisposeSshQuietly(sshClient, shellStream);
            }
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            using var sendLock = new SemaphoreSlim(1, 1);
            var ct = linkedCts.Token;

            var toucher = new ActivityToucher(scopeFactory, instanceId);
            toucher.Touch();
            logger.LogInformation(
                "TTY WebSocket attached to system-mode instance {InstanceId} via SSH 127.0.0.1:{SshPort}",
                instanceId, sshPort);

            var wsToSshBytes = new ByteCounter();
            var sshToWsBytes = new ByteCounter();

            var sshToWs = PumpSshToWsAsync(shellStream, ws, sendLock, sshToWsBytes, toucher, ct);
            var wsToSsh = PumpWsToSshAsync(ws, shellStream, sendLock, wsToSshBytes, toucher, logger, instanceId, ct);

            var completed = await Task.WhenAny(sshToWs, wsToSsh);

            if (completed == sshToWs && ws.State == WebSocketState.Open)
            {
                // SSH shell ended (e.g. the user typed `exit`). Send a graceful close frame before
                // cancelling the receive pump: cancelling ReceiveAsync aborts the WebSocket (client sees 1006).
                using var closeCts = new CancellationTokenSource(CloseTimeout);
                await WebSocketProxyHelpers.TryCloseOutputAsync(ws, sendLock, closeCts.Token);
            }

            await linkedCts.CancelAsync();

            // ShellStream.Read is a blocking synchronous call that ignores cancellation; dispose the SSH
            // session right away so the output pump unblocks and the SSH channel is closed promptly.
            DisposeSshResources();

            var pumps = Task.WhenAll(sshToWs, wsToSsh);
            try
            {
                await pumps.WaitAsync(PumpShutdownTimeout);
            }
            catch (TimeoutException)
            {
                logger.LogDebug(
                    "SSH TTY pumps did not stop within {Timeout} (instance {InstanceId})",
                    PumpShutdownTimeout, instanceId);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException or SshException)
            {
                // Expected on normal disconnect.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "TTY session error on instance {InstanceId}", instanceId);
            }

            if (!pumps.IsCompleted)
            {
                try
                {
                    await pumps.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or WebSocketException or ObjectDisposedException or IOException or SshException)
                {
                    logger.LogDebug(ex, "SSH TTY pumps ended with an expected error during shutdown (instance {InstanceId})", instanceId);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "TTY session cleanup error on instance {InstanceId}", instanceId);
                }
            }

            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(CloseTimeout);
                await WebSocketProxyHelpers.TryCloseAsync(ws, sendLock, closeCts.Token);
            }

            logger.LogInformation(
                "TTY WebSocket detached from instance {InstanceId} (ws->ssh {WsToSshBytes} bytes, ssh->ws {SshToWsBytes} bytes)",
                instanceId, wsToSshBytes.Value, sshToWsBytes.Value);
        }
        finally
        {
            activeSessions.Exit(instanceId);
            DisposeSshResources();
        }
    }

    // 部分虚拟化客户机（如 QEMU TCG 下的 LoongArch Loongnix 20.3）AES 加密在握手后会出现
    // MAC/长度校验失败，仅 chacha20-poly1305 可用；SSH.NET 默认优先 AES，故将其提到首位，
    // 不支持该算法的服务器仍会按原顺序回退到 AES。
    private static void PreferChaCha20Cipher(Renci.SshNet.ConnectionInfo connectionInfo)
    {
        const string preferred = "chacha20-poly1305@openssh.com";
        var ciphers = connectionInfo.Encryptions;
        if (!ciphers.ContainsKey(preferred) || ciphers.Keys.FirstOrDefault() == preferred)
        {
            return;
        }

        var entries = ciphers.ToList();
        ciphers.Clear();
        ciphers[preferred] = entries.First(e => e.Key == preferred).Value;
        foreach (var entry in entries)
        {
            if (entry.Key != preferred)
            {
                ciphers[entry.Key] = entry.Value;
            }
        }
    }

    private static void DisposeSshQuietly(SshClient sshClient, ShellStream shellStream)
    {
        try
        {
            shellStream.Dispose();
        }
        catch
        {
            // Best-effort cleanup.
        }

        try
        {
            sshClient.Dispose();
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async Task PumpContainerToWsAsync(
        MultiplexedStream stream,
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
                var result = await stream.ReadOutputAsync(buffer, 0, buffer.Length, ct);
                if (result.EOF)
                {
                    break;
                }

                if (result.Count > 0)
                {
                    toucher.Touch();
                    totalBytes.Add(result.Count);
                    await WebSocketProxyHelpers.SendWsAsync(ws, sendLock, buffer.AsMemory(0, result.Count), WebSocketMessageType.Binary, ct);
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
        ActivityToucher toucher,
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
                        toucher.Touch();
                        totalBytes.Add(result.Count);
                        await stream.WriteAsync(buffer, 0, result.Count, ct);
                    }
                }
                else if (result.MessageType == WebSocketMessageType.Text)
                {
                    toucher.Touch();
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

    private static async Task PumpSshToWsAsync(
        ShellStream stream,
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
                // ShellStream.Read is synchronous and does not accept a cancellation token; run it off the
                // request thread. Shutdown unblocks it by disposing the ShellStream/SshClient.
                var read = await Task.Run(() => stream.Read(buffer, 0, BufferSize));
                if (read <= 0)
                {
                    break;
                }

                toucher.Touch();
                totalBytes.Add(read);
                await WebSocketProxyHelpers.SendWsAsync(ws, sendLock, buffer.AsMemory(0, read), WebSocketMessageType.Binary, ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task PumpWsToSshAsync(
        WebSocket ws,
        ShellStream stream,
        SemaphoreSlim sendLock,
        ByteCounter totalBytes,
        ActivityToucher toucher,
        ILogger logger,
        string instanceId,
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
                    // Fragments of a binary message arrive in order, so they can be forwarded to the shell immediately.
                    if (result.Count > 0)
                    {
                        toucher.Touch();
                        totalBytes.Add(result.Count);
                        await stream.WriteAsync(buffer.AsMemory(0, result.Count), ct);
                        // ShellStream.WriteAsync only buffers small writes; flush explicitly so keystrokes reach the shell.
                        stream.Flush();
                    }
                }
                else if (result.MessageType == WebSocketMessageType.Text)
                {
                    toucher.Touch();
                    controlBuffer.Write(buffer, 0, result.Count);

                    if (controlBuffer.Length > MaxControlMessageBytes)
                    {
                        logger.LogWarning(
                            "TTY WS->SSH control frame exceeds {MaxBytes} bytes, closing session (instance {InstanceId})",
                            MaxControlMessageBytes, instanceId);
                        break;
                    }

                    if (result.EndOfMessage)
                    {
                        var text = Encoding.UTF8.GetString(controlBuffer.GetBuffer(), 0, (int)controlBuffer.Length);
                        controlBuffer.SetLength(0);
                        await HandleSshControlFrameAsync(text, ws, stream, sendLock, logger, instanceId, ct);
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
            await WebSocketProxyHelpers.SendWsAsync(ws, sendLock, pong, WebSocketMessageType.Text, ct);
        }
    }

    private static async Task HandleSshControlFrameAsync(
        string json,
        WebSocket ws,
        ShellStream stream,
        SemaphoreSlim sendLock,
        ILogger logger,
        string instanceId,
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
                stream.ChangeWindowSize((uint)msg.Cols.Value, (uint)msg.Rows.Value, 0, 0);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Resizing is best-effort: a closing shell must not kill the session.
                logger.LogDebug(ex, "SSH resize failed for instance {InstanceId} ({Cols}x{Rows})", instanceId, msg.Cols.Value, msg.Rows.Value);
            }
        }
        else if (msg.Type.Equals("ping", StringComparison.OrdinalIgnoreCase) &&
                 ws.State == WebSocketState.Open)
        {
            var pong = Encoding.UTF8.GetBytes("""{"type":"pong"}""");
            await WebSocketProxyHelpers.SendWsAsync(ws, sendLock, pong, WebSocketMessageType.Text, ct);
        }
    }
}
