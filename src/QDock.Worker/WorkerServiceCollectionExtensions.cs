using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QDock.Core.Orchestration;

namespace QDock.Worker;

public static class WorkerServiceCollectionExtensions
{
    public static IServiceCollection AddQDockWorkers(this IServiceCollection services)
    {
        services.TryAddSingleton<ActiveSessionTracker>();

        // 按顺序注册：先完成启动对账，再启动就绪探测、空闲回收与 Docker 事件监听。
        services.AddHostedService<StartupReconciliationService>();
        services.AddSingleton<ReadinessProbeService>();
        services.AddHostedService(sp => sp.GetRequiredService<ReadinessProbeService>());
        services.AddHostedService<IdleReaperService>();
        services.AddHostedService<DockerEventListenerService>();
        services.AddHostedService<HostMetricsService>();

        return services;
    }
}
