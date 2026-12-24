using System;
using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwA.Arc.Terminal;
using AwAUI.UI;
using QDock.Desktop.Models;

namespace QDock.Desktop.Services;

public enum TerminalConnState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2
}

/// <summary>
/// 长生命周期纯 C# 终端会话：持有 ManagedVtBackend 与 ClientWebSocket（/ws/tty/{instanceId}）。
/// 由 App 持有而非面板持有，确保在 DockLayout 切换标签或拖拽浮动窗口时不断线、不丢失屏幕缓冲。
/// </summary>
public sealed class TerminalSession : IDisposable
{
    private readonly WorkspaceStore _store;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _stateLock = new();

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _sessionCts;
    private int _cols = 120;
    private int _rows = 36;
    private bool _disposed;

    public TerminalSession(WorkspaceStore store)
    {
        _store = store;
        Backend = new ManagedVtBackend(_cols, _rows);
    }

    public ManagedVtBackend Backend { get; }
    public State<TerminalConnState> ConnState { get; } = new(TerminalConnState.Disconnected);
    public State<string?> ConnectedInstanceId { get; } = new((string?)null);
    public State<string?> LastError { get; } = new((string?)null);

    public void EnsureConnected(string instanceId)
    {
        if (ConnectedInstanceId.Peek() == instanceId && ConnState.Peek() is TerminalConnState.Connected or TerminalConnState.Connecting)
        {
            return;
        }
        Connect(instanceId);
    }

    public void Connect(string instanceId)
    {
        Disconnect(writeNotice: false);
        if (_disposed) return;

        Backend.Reset();
        var cts = new CancellationTokenSource();
        var socket = new ClientWebSocket();

        lock (_stateLock)
        {
            _sessionCts = cts;
            _ws = socket;
        }

        _store.PostToUi(() =>
        {
            ConnectedInstanceId.Value = instanceId;
            ConnState.Value = TerminalConnState.Connecting;
            LastError.Value = null;
        });

        _ = RunLoopAsync(instanceId, socket, cts);
    }

    public void Disconnect(bool writeNotice = true)
    {
        ClientWebSocket? socket;
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            socket = _ws;
            cts = _sessionCts;
            _ws = null;
            _sessionCts = null;
        }

        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
        if (socket is not null)
        {
            socket.Dispose();
        }

        if (writeNotice)
        {
            _store.PostToUi(() =>
            {
                Backend.Feed("\r\n\x1b[33m[QDock] Terminal session disconnected.\x1b[0m\r\n");
                ConnState.Value = TerminalConnState.Disconnected;
            });
        }
        else
        {
            _store.PostToUi(() => ConnState.Value = TerminalConnState.Disconnected);
        }
    }

    public void SendInput(byte[] data)
    {
        if (data.Length == 0) return;
        ClientWebSocket? socket;
        CancellationToken ct;
        lock (_stateLock)
        {
            socket = _ws;
            ct = _sessionCts?.Token ?? CancellationToken.None;
        }
        if (socket is null || socket.State != WebSocketState.Open) return;

        _ = SendFrameAsync(socket, data, WebSocketMessageType.Binary, ct);
    }

    public void Resize(int cols, int rows)
    {
        cols = Math.Clamp(cols, 10, 1000);
        rows = Math.Clamp(rows, 4, 500);
        if (cols == _cols && rows == _rows) return;

        _cols = cols;
        _rows = rows;
        Backend.Resize(cols, rows);

        ClientWebSocket? socket;
        CancellationToken ct;
        lock (_stateLock)
        {
            socket = _ws;
            ct = _sessionCts?.Token ?? CancellationToken.None;
        }
        if (socket is null || socket.State != WebSocketState.Open) return;

        var json = JsonSerializer.SerializeToUtf8Bytes(
            TerminalResizeMessage.Create(cols, rows), QDockJsonContext.Default.TerminalResizeMessage);
        _ = SendFrameAsync(socket, json, WebSocketMessageType.Text, ct);
    }

    private async Task RunLoopAsync(string instanceId, ClientWebSocket socket, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var wsUri = _store.Api.BuildTtyWsUri(instanceId);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);

        try
        {
            await socket.ConnectAsync(wsUri, ct).ConfigureAwait(false);
            _store.PostToUi(() =>
            {
                if (!IsCurrentSocket(socket)) return;
                ConnState.Value = TerminalConnState.Connected;
            });

            // 连接建立后立即同步一次当前视口尺寸
            var resizePayload = JsonSerializer.SerializeToUtf8Bytes(
                TerminalResizeMessage.Create(_cols, _rows), QDockJsonContext.Default.TerminalResizeMessage);
            await SendFrameAsync(socket, resizePayload, WebSocketMessageType.Text, ct).ConfigureAwait(false);

            var pendingUtf8 = new byte[4];
            var pendingUtf8Len = 0;

            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.Count == 0) continue;

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    byte[] combined;
                    if (pendingUtf8Len > 0)
                    {
                        combined = new byte[pendingUtf8Len + result.Count];
                        pendingUtf8.AsSpan(0, pendingUtf8Len).CopyTo(combined);
                        buffer.AsSpan(0, result.Count).CopyTo(combined.AsSpan(pendingUtf8Len));
                        pendingUtf8Len = 0;
                    }
                    else
                    {
                        combined = buffer.AsSpan(0, result.Count).ToArray();
                    }

                    var completeLen = FindCompleteUtf8PrefixLength(combined);
                    var tailLen = combined.Length - completeLen;
                    if (tailLen > 0)
                    {
                        combined.AsSpan(completeLen, tailLen).CopyTo(pendingUtf8);
                        pendingUtf8Len = tailLen;
                    }

                    if (completeLen > 0)
                    {
                        var chunk = tailLen == 0 ? combined : combined.AsSpan(0, completeLen).ToArray();
                        _store.PostToUi(() =>
                        {
                            if (!IsCurrentSocket(socket)) return;
                            Backend.Feed(chunk);
                        });
                    }
                }
                else if (result.MessageType == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    if (!text.Contains("\"pong\"", StringComparison.OrdinalIgnoreCase))
                    {
                        _store.PostToUi(() =>
                        {
                            if (!IsCurrentSocket(socket)) return;
                            Backend.Feed(text);
                        });
                    }
                }
            }

            if (pendingUtf8Len > 0 && IsCurrentSocket(socket))
            {
                var leftover = pendingUtf8.AsSpan(0, pendingUtf8Len).ToArray();
                _store.PostToUi(() =>
                {
                    if (!IsCurrentSocket(socket)) return;
                    Backend.Feed(leftover);
                });
            }

            if (IsCurrentSocket(socket))
            {
                _store.PostToUi(() =>
                {
                    ConnState.Value = TerminalConnState.Disconnected;
                    Backend.Feed("\r\n\x1b[33m[QDock] Terminal session closed.\x1b[0m\r\n");
                });
            }
        }
        catch (OperationCanceledException)
        {
            // 主动重连或退出
        }
        catch (Exception ex)
        {
            if (IsCurrentSocket(socket))
            {
                _store.PostToUi(() =>
                {
                    ConnState.Value = TerminalConnState.Disconnected;
                    LastError.Value = ex.Message;
                    Backend.Feed($"\r\n\x1b[31m[QDock] Terminal error: {ex.Message}\x1b[0m\r\n");
                });
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task SendFrameAsync(ClientWebSocket socket, byte[] payload, WebSocketMessageType type, CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open) return;
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(new ArraySegment<byte>(payload), type, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // 连接断开期间忽略瞬时发送失败，接收循环会更新状态
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// 返回字节序列末尾最后一个完整 UTF-8 字符边界长度，防止中文/emoji 跨 WebSocket 分片时被截断。
    /// 非法字节序列或超过 3 字节的连续续字节会立即放行，避免流长期阻塞。
    /// </summary>
    public static int FindCompleteUtf8PrefixLength(ReadOnlySpan<byte> bytes)
    {
        var len = bytes.Length;
        if (len == 0 || bytes[len - 1] < 0x80) return len;

        var searchStart = Math.Max(0, len - 4);
        for (int i = len - 1; i >= searchStart; i--)
        {
            var b = bytes[i];
            if ((b & 0xC0) == 0x80) continue;

            var expected = b switch
            {
                >= 0xC2 and <= 0xDF => 2,
                >= 0xE0 and <= 0xEF => 3,
                >= 0xF0 and <= 0xF4 => 4,
                _ => 1
            };

            return (len - i) < expected ? i : len;
        }

        return len;
    }

    private bool IsCurrentSocket(ClientWebSocket socket)
    {
        lock (_stateLock)
        {
            return ReferenceEquals(_ws, socket);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect(writeNotice: false);
        Backend.Dispose();
        _sendLock.Dispose();
    }
}
