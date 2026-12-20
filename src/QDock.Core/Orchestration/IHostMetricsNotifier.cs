namespace QDock.Core.Orchestration;

/// <summary>
/// 宿主机资源监控通知抽象：由上层（SignalR）实现，Worker 不依赖具体传输方式。
/// </summary>
public interface IHostMetricsNotifier
{
    Task HostMetricsUpdatedAsync(
        double cpuUsage,
        double memUsedMb,
        double memTotalMb,
        CancellationToken ct = default);
}
