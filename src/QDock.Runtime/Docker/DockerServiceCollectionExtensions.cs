using Docker.DotNet;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;
using QDock.Core.Runtime;

namespace QDock.Runtime.Docker;

public static class DockerServiceCollectionExtensions
{
    public static IServiceCollection AddQDockDockerRuntime(this IServiceCollection services)
    {
        services.AddSingleton<IDockerClient>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<QDockOptions>>().Value;
            var endpoint = ResolveEndpoint(options.DockerEndpoint);
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Docker.DotNet");
            return new DockerClientBuilder()
                .WithEndpoint(new Uri(endpoint))
                .WithLogger(logger)
                .Build();
        });

        services.AddSingleton<Qcow2DiskService>();
        services.AddSingleton<QmpClient>();
        services.AddSingleton<DockerUserModeProvider>();
        services.AddSingleton<IRuntimeProvider>(sp => sp.GetRequiredService<DockerUserModeProvider>());
        services.AddSingleton<DockerQemuSystemProvider>();
        services.AddSingleton<IRuntimeProvider>(sp => sp.GetRequiredService<DockerQemuSystemProvider>());

        return services;
    }

    public static string ResolveEndpoint(string? configuredEndpoint)
    {
        if (!string.IsNullOrWhiteSpace(configuredEndpoint))
        {
            return configuredEndpoint;
        }

        return OperatingSystem.IsWindows()
            ? "npipe://./pipe/docker_engine"
            : "unix:///var/run/docker.sock";
    }
}
