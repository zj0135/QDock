using System.Net;
using System.Runtime.InteropServices;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;
using QDock.Core.Domain;
using QDock.Core.Runtime;

namespace QDock.Runtime.Docker;

public sealed class DockerUserModeProvider(
    IDockerClient dockerClient,
    IOptions<QDockOptions> options,
    ILogger<DockerUserModeProvider> logger) : IRuntimeProvider
{
    private readonly QDockOptions _options = options.Value;

    public RuntimeMode SupportedMode => RuntimeMode.UserModeBuild;

    public async Task EnsureEnvironmentAsync(string arch, CancellationToken ct = default)
    {
        var normalizedArch = NormalizeArch(arch);
        var hostArch = GetHostArch();
        if (normalizedArch == hostArch)
        {
            return;
        }

        // Windows Docker Desktop (WSL 2) ships with qemu-user binfmt pre-registered.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var binfmtEntry = normalizedArch switch
        {
            "amd64" => "qemu-x86_64",
            "arm64" => "qemu-aarch64",
            "riscv64" => "qemu-riscv64",
            "mips64le" => "qemu-mips64el",
            "loong64" => "qemu-loongarch64",
            _ => $"qemu-{normalizedArch}"
        };

        var binfmtPath = Path.Combine("/proc/sys/fs/binfmt_misc", binfmtEntry);
        if (File.Exists(binfmtPath))
        {
            return;
        }

        logger.LogInformation("Registering binfmt_misc handler for {Arch} via tonistiigi/binfmt", normalizedArch);

        var binfmtImage = ResolveImageRef("tonistiigi/binfmt:latest");
        await PullImageAsync("tonistiigi/binfmt:latest", hostArch, null, ct);

        var created = await dockerClient.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Image = binfmtImage,
            Cmd = ["--install", normalizedArch],
            HostConfig = new HostConfig
            {
                Privileged = true,
                AutoRemove = true
            }
        }, ct);

        await dockerClient.Containers.StartContainerAsync(created.ID, new ContainerStartParameters(), ct);
        await dockerClient.Containers.WaitContainerAsync(created.ID, ct);
    }

    public string ResolveImageRef(string imageRef)
    {
        if (string.IsNullOrWhiteSpace(_options.RegistryMirror))
        {
            return imageRef;
        }

        var mirror = _options.RegistryMirror.Trim();
        if (mirror.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            mirror = mirror["https://".Length..];
        }
        else if (mirror.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            mirror = mirror["http://".Length..];
        }
        mirror = mirror.TrimEnd('/');

        if (string.IsNullOrWhiteSpace(mirror))
        {
            return imageRef;
        }

        var firstSlash = imageRef.IndexOf('/');
        if (firstSlash < 0)
        {
            // Official Docker Hub image (e.g. "ubuntu:20.04") -> "{mirror}/library/ubuntu:20.04"
            return $"{mirror}/library/{imageRef}";
        }

        var firstSegment = imageRef[..firstSlash];
        if (firstSegment.Contains('.') || firstSegment.Contains(':') || firstSegment.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            // Already has an explicit registry domain, keep as-is.
            return imageRef;
        }

        // Community Docker Hub image (e.g. "tonistiigi/binfmt:latest") -> "{mirror}/tonistiigi/binfmt:latest"
        return $"{mirror}/{imageRef}";
    }

    public async Task<bool> IsImageReadyAsync(string imageRef, CancellationToken ct = default)
    {
        var resolvedRef = ResolveImageRef(imageRef);
        try
        {
            await dockerClient.Images.InspectImageAsync(resolvedRef, ct);
            return true;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task PullImageAsync(
        string imageRef,
        string arch,
        IProgress<JSONMessage>? progress = null,
        CancellationToken ct = default)
    {
        var resolvedRef = ResolveImageRef(imageRef);
        var (fromImage, tag) = SplitImageRef(resolvedRef);
        var platform = $"linux/{NormalizeArch(arch)}";

        logger.LogInformation("Pulling image {ImageRef} for platform {Platform}", resolvedRef, platform);

        await dockerClient.Images.CreateImageAsync(
            new ImagesCreateParameters
            {
                FromImage = fromImage,
                Tag = tag,
                Platform = platform
            },
            authConfig: null,
            progress: progress ?? new Progress<JSONMessage>(),
            cancellationToken: ct);
    }

    public async Task<RuntimeEndpoint> StartAsync(InstanceSpec spec, CancellationToken ct = default)
    {
        await EnsureEnvironmentAsync(spec.Arch, ct);

        if (!await IsImageReadyAsync(spec.ImageRef, ct))
        {
            await PullImageAsync(spec.ImageRef, spec.Arch, null, ct);
        }

        var resolvedImageRef = ResolveImageRef(spec.ImageRef);
        var normalizedArch = NormalizeArch(spec.Arch);
        var artifactHostPath = string.IsNullOrWhiteSpace(spec.ArtifactHostPath)
            ? Path.Combine(_options.ArtifactsDir, spec.InstanceId)
            : Path.GetFullPath(spec.ArtifactHostPath);

        Directory.CreateDirectory(artifactHostPath);

        List<Mount> mounts =
        [
            new()
            {
                Type = "bind",
                Source = artifactHostPath,
                Target = "/workspace/dist"
            },
            new()
            {
                Type = "volume",
                Source = $"qdock-cache-{normalizedArch}",
                Target = "/workspace/.cache"
            }
        ];

        if (!string.IsNullOrWhiteSpace(spec.SourceHostPath))
        {
            var sourcePath = Path.GetFullPath(spec.SourceHostPath);
            if (!Directory.Exists(sourcePath))
            {
                throw new DirectoryNotFoundException($"Source directory does not exist: {sourcePath}");
            }

            mounts.Add(new Mount
            {
                Type = "bind",
                Source = sourcePath,
                Target = "/workspace/src"
            });
        }

        var cmd = string.IsNullOrWhiteSpace(spec.EntryCommand)
            ? new List<string> { "sleep", "infinity" }
            : new List<string> { "/bin/sh", "-c", spec.EntryCommand };

        var proxyEnv = BuildContainerProxyEnv();

        var createParams = new CreateContainerParameters
        {
            Name = $"qdock-{spec.InstanceId}",
            Image = resolvedImageRef,
            Platform = $"linux/{normalizedArch}",
            WorkingDir = "/workspace",
            Cmd = cmd,
            Env = proxyEnv.Count > 0 ? proxyEnv : null,
            Tty = true,
            OpenStdin = true,
            Labels = new Dictionary<string, string>
            {
                ["managed-by"] = "qdock",
                ["instance-id"] = spec.InstanceId,
                ["mode"] = "user-build",
                ["arch"] = normalizedArch
            },
            HostConfig = new HostConfig
            {
                Mounts = mounts,
                ExtraHosts = proxyEnv.Count > 0 ? ["host.docker.internal:host-gateway"] : null,
                NanoCPUs = spec.CpuCores * 1_000_000_000L,
                Memory = spec.MemoryMb * 1024L * 1024L
            }
        };

        var created = await dockerClient.Containers.CreateContainerAsync(createParams, ct);
        await dockerClient.Containers.StartContainerAsync(created.ID, new ContainerStartParameters(), ct);

        logger.LogInformation("Started user-mode container {ContainerId} for instance {InstanceId} ({Arch})",
            created.ID, spec.InstanceId, normalizedArch);

        return new RuntimeEndpoint(created.ID, null, null, null);
    }

    public async Task<bool> ProbeReadyAsync(RuntimeEndpoint endpoint, CancellationToken ct = default)
    {
        try
        {
            var inspect = await dockerClient.Containers.InspectContainerAsync(endpoint.ContainerId, ct);
            return inspect.State?.Running == true;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task StopAsync(RuntimeEndpoint endpoint, bool graceful, CancellationToken ct = default)
    {
        try
        {
            if (graceful)
            {
                await dockerClient.Containers.StopContainerAsync(
                    endpoint.ContainerId,
                    new ContainerStopParameters { WaitBeforeKillSeconds = 10 },
                    ct);
            }
            else
            {
                await dockerClient.Containers.KillContainerAsync(
                    endpoint.ContainerId,
                    new ContainerKillParameters(),
                    ct);
            }
        }
        catch (DockerApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotModified)
        {
            // Already stopped or removed.
        }
    }

    public async Task DestroyAsync(RuntimeEndpoint endpoint, CancellationToken ct = default)
    {
        try
        {
            await dockerClient.Containers.RemoveContainerAsync(
                endpoint.ContainerId,
                new ContainerRemoveParameters { Force = true, RemoveVolumes = false },
                ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Already removed.
        }
    }

    private List<string> BuildContainerProxyEnv()
    {
        var httpProxy = ResolveProxyUrl(_options.HttpProxy, "http://registry-1.docker.io/");
        var httpsProxy = ResolveProxyUrl(_options.HttpsProxy, "https://registry-1.docker.io/");

        List<string> env = [];
        if (!string.IsNullOrWhiteSpace(httpProxy))
        {
            env.Add($"HTTP_PROXY={httpProxy}");
            env.Add($"http_proxy={httpProxy}");
        }

        if (!string.IsNullOrWhiteSpace(httpsProxy))
        {
            env.Add($"HTTPS_PROXY={httpsProxy}");
            env.Add($"https_proxy={httpsProxy}");
        }

        if (env.Count > 0 && !string.IsNullOrWhiteSpace(_options.NoProxy))
        {
            env.Add($"NO_PROXY={_options.NoProxy}");
            env.Add($"no_proxy={_options.NoProxy}");
        }

        return env;
    }

    private string? ResolveProxyUrl(string? configuredProxy, string probeTargetUrl)
    {
        string? rawProxy = configuredProxy;
        if (string.IsNullOrWhiteSpace(rawProxy) && _options.UseSystemProxy)
        {
            var probeUri = new Uri(probeTargetUrl);
            var systemProxy = WebRequest.DefaultWebProxy;
            if (systemProxy is not null && !systemProxy.IsBypassed(probeUri))
            {
                var proxyUri = systemProxy.GetProxy(probeUri);
                if (proxyUri is not null && proxyUri != probeUri)
                {
                    rawProxy = proxyUri.ToString().TrimEnd('/');
                }
            }
        }

        if (string.IsNullOrWhiteSpace(rawProxy))
        {
            return null;
        }

        if (Uri.TryCreate(rawProxy, UriKind.Absolute, out var parsed) &&
            (parsed.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
             parsed.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            var builder = new UriBuilder(parsed) { Host = "host.docker.internal" };
            return builder.Uri.ToString().TrimEnd('/');
        }

        return rawProxy.TrimEnd('/');
    }

    private static string GetHostArch() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "arm64",
        Architecture.X64 => "amd64",
        Architecture.RiscV64 => "riscv64",
        Architecture.LoongArch64 => "loong64",
        var other => other.ToString().ToLowerInvariant()
    };

    private static string NormalizeArch(string arch) => arch.Trim().ToLowerInvariant() switch
    {
        "aarch64" or "arm64" => "arm64",
        "x86_64" or "amd64" => "amd64",
        "riscv64" => "riscv64",
        "mips64le" or "mips64el" => "mips64le",
        "loong64" or "loongarch64" => "loong64",
        var other => other
    };

    private static (string FromImage, string Tag) SplitImageRef(string imageRef)
    {
        var lastColon = imageRef.LastIndexOf(':');
        var lastSlash = imageRef.LastIndexOf('/');
        if (lastColon > lastSlash)
        {
            return (imageRef[..lastColon], imageRef[(lastColon + 1)..]);
        }

        return (imageRef, "latest");
    }
}
