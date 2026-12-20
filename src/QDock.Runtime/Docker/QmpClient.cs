using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;

namespace QDock.Runtime.Docker;

/// <summary>
/// 纯 TcpClient 实现的 QMP JSON-RPC 客户端，全平台统一通过 127.0.0.1:{QmpHostPort} 与 QEMU 通信。
/// 每次调用建立独立连接并完成 QMP 握手，跳过异步 event 消息，返回业务命令的 "return" 结果。
/// </summary>
public sealed class QmpClient(
    IOptions<QDockOptions> options,
    ILogger<QmpClient> logger)
{
    private const string LoopbackHost = "127.0.0.1";
    private const int MaxLoggedPayloadLength = 200;

    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(
        options.Value.QmpTimeoutSeconds > 0 ? options.Value.QmpTimeoutSeconds : 5);

    public async Task<JsonElement> ExecuteAsync(
        int port,
        string command,
        object? arguments = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (port is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "QMP port must be between 1 and 65535.");
        }

        using var tcpClient = new TcpClient { NoDelay = true };
        await ConnectAsync(tcpClient, port, ct);

        using var stream = tcpClient.GetStream();
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true)
        {
            NewLine = "\n"
        };

        // 1. 读取 QMP 问候行 {"QMP": ...}；连接建立瞬间可能先收到异步 event（如 VNC_DISCONNECTED），需跳过。
        while (true)
        {
            var greeting = await ReadLineAsync(reader, port, ct);
            if (string.IsNullOrWhiteSpace(greeting))
            {
                continue;
            }

            using var greetingDoc = JsonDocument.Parse(greeting);
            if (greetingDoc.RootElement.TryGetProperty("event", out _))
            {
                continue;
            }

            if (greetingDoc.RootElement.TryGetProperty("QMP", out _))
            {
                break;
            }

            throw new InvalidOperationException(
                $"Unexpected QMP greeting from {LoopbackHost}:{port}: {Truncate(greeting)}");
        }

        // 2. 发送 qmp_capabilities 并等待确认
        await SendAsync(writer, "{\"execute\":\"qmp_capabilities\"}", port, ct);
        await ReadResponseAsync(reader, port, "qmp_capabilities", ct);

        // 3. 发送业务命令并读取匹配结果
        var payload = arguments is null
            ? JsonSerializer.Serialize(new { execute = command })
            : JsonSerializer.Serialize(new { execute = command, arguments });
        await SendAsync(writer, payload, port, ct);

        logger.LogDebug("Sent QMP command '{Command}' to {Host}:{Port}.", command, LoopbackHost, port);
        return await ReadResponseAsync(reader, port, command, ct);
    }

    public async Task SystemPowerDownAsync(int port, CancellationToken ct = default)
    {
        await ExecuteAsync(port, "system_powerdown", null, ct);
    }

    public Task<JsonElement> QueryStatusAsync(int port, CancellationToken ct = default)
        => ExecuteAsync(port, "query-status", null, ct);

    private async Task ConnectAsync(TcpClient tcpClient, int port, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);
        try
        {
            await tcpClient.ConnectAsync(IPAddress.Loopback, port, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {(int)_timeout.TotalSeconds}s connecting to QMP at {LoopbackHost}:{port}.");
        }
        catch (SocketException ex)
        {
            throw new IOException(
                $"Failed to connect to QMP at {LoopbackHost}:{port}: {ex.Message}",
                ex);
        }
    }

    private async Task SendAsync(StreamWriter writer, string json, int port, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);
        try
        {
            await writer.WriteLineAsync(json.AsMemory(), timeoutCts.Token);
            await writer.FlushAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {(int)_timeout.TotalSeconds}s sending data to QMP at {LoopbackHost}:{port}.");
        }
    }

    private async Task<string> ReadLineAsync(StreamReader reader, int port, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);
        try
        {
            var line = await reader.ReadLineAsync(timeoutCts.Token);
            return line ?? throw new IOException($"QMP at {LoopbackHost}:{port} closed the connection unexpectedly.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {(int)_timeout.TotalSeconds}s waiting for a response from QMP at {LoopbackHost}:{port}.");
        }
    }

    private async Task<JsonElement> ReadResponseAsync(
        StreamReader reader,
        int port,
        string command,
        CancellationToken ct)
    {
        while (true)
        {
            var line = await ReadLineAsync(reader, port, ct);
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"QMP at {LoopbackHost}:{port} returned invalid JSON for '{command}': {Truncate(line)}",
                    ex);
            }

            using (document)
            {
                var root = document.RootElement;

                // 跳过异步事件消息（如 POWERDOWN / SHUTDOWN / RESET 等）。
                if (root.TryGetProperty("event", out _))
                {
                    continue;
                }

                if (root.TryGetProperty("error", out var error))
                {
                    var desc = error.TryGetProperty("desc", out var descElement) ? descElement.GetString() : null;
                    var errorClass = error.TryGetProperty("class", out var classElement) ? classElement.GetString() : null;
                    var classSuffix = string.IsNullOrWhiteSpace(errorClass) ? string.Empty : $" (class={errorClass})";
                    throw new InvalidOperationException(
                        $"QMP command '{command}' failed at {LoopbackHost}:{port}: {desc ?? error.GetRawText()}{classSuffix}");
                }

                if (root.TryGetProperty("return", out var result))
                {
                    return result.Clone();
                }

                throw new InvalidOperationException(
                    $"Unexpected QMP message for '{command}' at {LoopbackHost}:{port}: {Truncate(line)}");
            }
        }
    }

    private static string Truncate(string value) =>
        value.Length <= MaxLoggedPayloadLength ? value : value[..MaxLoggedPayloadLength] + "...";
}
