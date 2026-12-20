namespace QDock.Core.Orchestration;

/// <summary>
/// 串口引导日志通知抽象：由上层（SignalR）实现，Worker 不依赖具体传输方式。
/// </summary>
public interface ISerialLogNotifier
{
    Task SerialLogReceivedAsync(string instanceId, string line, CancellationToken ct = default);
}
