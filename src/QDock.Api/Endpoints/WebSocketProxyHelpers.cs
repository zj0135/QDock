using System.Net.WebSockets;
using Microsoft.EntityFrameworkCore;
using QDock.Core.Persistence;

namespace QDock.Api.Endpoints;

internal sealed class ByteCounter
{
    private long _value;

    public long Value => Interlocked.Read(ref _value);

    public void Add(int count) => Interlocked.Add(ref _value, count);
}

/// <summary>
/// 节流刷新实例 LastActiveAt（15 秒一次，独立 scope 更新，失败忽略），供 TTY / VNC WebSocket 会话共用。
/// </summary>
internal sealed class ActivityToucher(IServiceScopeFactory scopeFactory, string instanceId)
{
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(15);
    private long _lastTouchTicks;

    public void Touch()
    {
        var nowTicks = DateTimeOffset.UtcNow.Ticks;
        var prev = Interlocked.Read(ref _lastTouchTicks);
        if (nowTicks - prev < FlushInterval.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastTouchTicks, nowTicks, prev) == prev)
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
}

internal static class WebSocketProxyHelpers
{
    public static async Task SendWsAsync(
        WebSocket ws,
        SemaphoreSlim sendLock,
        ReadOnlyMemory<byte> payload,
        WebSocketMessageType messageType,
        CancellationToken ct)
    {
        // WebSocket allows only one outstanding send at a time; all senders share this lock.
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

    public static async Task TryCloseOutputAsync(WebSocket ws, SemaphoreSlim sendLock, CancellationToken ct)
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

    public static async Task TryCloseAsync(WebSocket ws, SemaphoreSlim sendLock, CancellationToken ct)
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
}
