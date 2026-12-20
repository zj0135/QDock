using System.Collections.Concurrent;

namespace QDock.Core.Orchestration;

/// <summary>
/// 轻量线程安全会话计数器：追踪每个实例当前活跃的 WebSocket 会话数量，供空闲回收服务避免误杀活跃连接。
/// </summary>
public sealed class ActiveSessionTracker
{
    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

    public void Enter(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        _counts.AddOrUpdate(instanceId, 1, static (_, current) => current + 1);
    }

    public void Exit(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        while (_counts.TryGetValue(instanceId, out var current))
        {
            if (current <= 1)
            {
                if (_counts.TryRemove(new KeyValuePair<string, int>(instanceId, current)))
                {
                    return;
                }
            }
            else if (_counts.TryUpdate(instanceId, current - 1, current))
            {
                return;
            }
        }
    }

    public bool HasActiveSessions(string instanceId) => GetActiveCount(instanceId) > 0;

    public int GetActiveCount(string instanceId) =>
        string.IsNullOrWhiteSpace(instanceId)
            ? 0
            : _counts.TryGetValue(instanceId, out var count)
                ? count
                : 0;
}
