using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;
using QDock.Core.Domain;
using QDock.Core.Runtime;

namespace QDock.Runtime.Docker;

public sealed record OneShotBuildRequest(
    string BuildJobId,
    string InstanceId,
    string Arch,
    string ImageRef,
    int CpuCores,
    long MemoryMb,
    string? SourceHostPath,
    string ArtifactHostPath,
    string Command,
    string? ShellPath = null
);

public sealed record OneShotBuildResult(string ContainerId, int ExitCode);

public sealed class DockerUserModeProvider(
    IDockerClient dockerClient,
    IOptions<QDockOptions> options,
    ILogger<DockerUserModeProvider> logger) : IRuntimeProvider
{
    private const string BinfmtImageRef = "tonistiigi/binfmt:latest";
    private const string LocalImageRepositoryPrefix = "qdock-local";

    private static readonly HashSet<string> SupportedArchitectures =
        new(StringComparer.Ordinal) { "amd64", "arm64", "riscv64", "mips64le", "loong64" };

    private static string ValidateSupportedArchitecture(string arch)
    {
        var normalizedArch = ArchitectureNormalizer.Normalize(arch);
        if (!SupportedArchitectures.Contains(normalizedArch))
        {
            throw new NotSupportedException(
                $"User-mode build track does not support architecture '{normalizedArch}'. " +
                "Supported architectures: amd64, arm64, riscv64, mips64le, loong64.");
        }

        return normalizedArch;
    }

    private static readonly string[] CacheEnvironmentVariables =
    [
        "XDG_CACHE_HOME=/workspace/.cache",
        "CCACHE_DIR=/workspace/.cache/ccache",
        "CARGO_HOME=/workspace/.cache/cargo",
        "PIP_CACHE_DIR=/workspace/.cache/pip",
        "NPM_CONFIG_CACHE=/workspace/.cache/npm",
        "GOCACHE=/workspace/.cache/go-build",
        "GOMODCACHE=/workspace/.cache/go-mod"
    ];

    private readonly QDockOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _environmentLocks = new();

    public RuntimeMode SupportedMode => RuntimeMode.UserModeBuild;

    public async Task EnsureEnvironmentAsync(string arch, CancellationToken ct = default)
    {
        var normalizedArch = ValidateSupportedArchitecture(arch);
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
        if (IsBinfmtHandlerRegistered(binfmtPath))
        {
            return;
        }

        // Serialize registration per architecture so concurrent instance creations don't race.
        var archLock = _environmentLocks.GetOrAdd(normalizedArch, _ => new SemaphoreSlim(1, 1));
        await archLock.WaitAsync(ct);
        try
        {
            if (IsBinfmtHandlerRegistered(binfmtPath))
            {
                return;
            }

            logger.LogInformation("Registering binfmt_misc handler for {Arch} via tonistiigi/binfmt", normalizedArch);

            var binfmtResolvedRef = ResolveImageRef(BinfmtImageRef);
            var (binfmtRepository, binfmtTag) = BuildArchScopedImageRef(binfmtResolvedRef, hostArch);
            var binfmtLocalRef = $"{binfmtRepository}:{binfmtTag}";

            await PullImageAsync(BinfmtImageRef, hostArch, null, ct);

            // Do not use AutoRemove: the daemon may delete the container before WaitContainerAsync observes it.
            var created = await dockerClient.Containers.CreateContainerAsync(new CreateContainerParameters
            {
                Image = binfmtLocalRef,
                Cmd = ["--install", normalizedArch],
                Labels = new Dictionary<string, string>
                {
                    ["managed-by"] = "qdock",
                    ["instance-id"] = $"binfmt-{normalizedArch}",
                    ["purpose"] = "binfmt-registration"
                },
                HostConfig = new HostConfig
                {
                    Privileged = true
                }
            }, ct);

            try
            {
                var started = await dockerClient.Containers.StartContainerAsync(
                    created.ID,
                    new ContainerStartParameters(),
                    ct);
                if (!started)
                {
                    throw new InvalidOperationException(
                        $"Docker failed to start binfmt registration container {created.ID}.");
                }

                var waitResponse = await dockerClient.Containers.WaitContainerAsync(created.ID, ct);
                if (waitResponse.StatusCode != 0)
                {
                    throw new InvalidOperationException(
                        $"binfmt_misc registration for '{normalizedArch}' failed with exit code {waitResponse.StatusCode}.");
                }
            }
            finally
            {
                await RemoveContainerQuietlyAsync(created.ID, "binfmt registration");
            }

            if (!IsBinfmtHandlerRegistered(binfmtPath))
            {
                throw new InvalidOperationException(
                    $"binfmt_misc handler '{binfmtEntry}' is not enabled with the F (fix-binary) flag after registration.");
            }
        }
        finally
        {
            archLock.Release();
        }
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

    public async Task<bool> IsImageReadyAsync(string imageRef, string arch, CancellationToken ct = default)
    {
        var normalizedArch = ValidateSupportedArchitecture(arch);
        var resolvedRef = ResolveImageRef(imageRef);
        var (repository, tag) = BuildArchScopedImageRef(resolvedRef, normalizedArch);
        var archScopedRef = $"{repository}:{tag}";

        // The arch-scoped tag is only created after a successful pull with Platform=linux/{arch},
        // so its presence is the authoritative signal (inspect.Architecture is unreliable for
        // multi-platform indexes on the containerd image store).
        if (await ImageExistsAsync(archScopedRef, ct))
        {
            return true;
        }

        return await IsImageArchReadyAsync(resolvedRef, normalizedArch, ct);
    }

    public async Task PullImageAsync(
        string imageRef,
        string arch,
        IProgress<JSONMessage>? progress = null,
        CancellationToken ct = default)
    {
        var normalizedArch = ValidateSupportedArchitecture(arch);
        var resolvedRef = ResolveImageRef(imageRef);
        var (fromImage, tag) = SplitImageRef(resolvedRef);
        var platform = $"linux/{normalizedArch}";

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

        // Keep a deterministic arch-scoped local tag so pulling another architecture for the same
        // upstream tag can never retag or overwrite this architecture's image reference.
        var (repository, localTag) = BuildArchScopedImageRef(resolvedRef, normalizedArch);
        await dockerClient.Images.TagImageAsync(
            resolvedRef,
            new ImageTagParameters { RepositoryName = repository, Tag = localTag },
            ct);
    }

    public async Task<RuntimeEndpoint> StartAsync(InstanceSpec spec, CancellationToken ct = default)
    {
        await EnsureEnvironmentAsync(spec.Arch, ct);

        var normalizedArch = ArchitectureNormalizer.Normalize(spec.Arch);
        var imageForContainer = await EnsureImageAsync(spec.ImageRef, spec.Arch, ct);
        var artifactHostPath = string.IsNullOrWhiteSpace(spec.ArtifactHostPath)
            ? Path.Combine(_options.ArtifactsDir, spec.InstanceId)
            : Path.GetFullPath(spec.ArtifactHostPath);

        Directory.CreateDirectory(artifactHostPath);

        var mounts = BuildMounts(artifactHostPath, normalizedArch, spec.SourceHostPath);

        var cmd = string.IsNullOrWhiteSpace(spec.EntryCommand)
            ? new List<string> { "sleep", "infinity" }
            : new List<string> { "/bin/sh", "-c", spec.EntryCommand };

        var proxyEnv = BuildContainerProxyEnv();
        List<string> env = [.. proxyEnv, .. CacheEnvironmentVariables];

        var createParams = new CreateContainerParameters
        {
            Name = $"qdock-{spec.InstanceId}",
            Image = imageForContainer,
            Platform = $"linux/{normalizedArch}",
            WorkingDir = "/workspace",
            Cmd = cmd,
            Env = env,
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
                Init = true,
                NanoCPUs = spec.CpuCores * 1_000_000_000L,
                Memory = spec.MemoryMb * 1024L * 1024L
            }
        };

        var created = await dockerClient.Containers.CreateContainerAsync(createParams, ct);
        try
        {
            var started = await dockerClient.Containers.StartContainerAsync(
                created.ID,
                new ContainerStartParameters(),
                ct);
            if (!started)
            {
                throw new InvalidOperationException(
                    $"Docker failed to start container {created.ID} for instance {spec.InstanceId}.");
            }
        }
        catch
        {
            // Never leak an orphan container when the start call fails or is cancelled.
            await RemoveContainerQuietlyAsync(created.ID, "instance");
            throw;
        }

        logger.LogInformation("Started user-mode container {ContainerId} for instance {InstanceId} ({Arch})",
            created.ID, spec.InstanceId, normalizedArch);

        return new RuntimeEndpoint(created.ID, null, null, null);
    }

    /// <summary>
    /// 启动一次性交叉打包容器、实时解复用读取 stdout/stderr 行日志并等待容器退出码。
    /// 不启用 AutoRemove，确保日志与退出码读取完毕后由本方法（或异常/取消时的 finally）可靠强制销毁容器。
    /// </summary>
    public async Task<OneShotBuildResult> RunOneShotBuildAsync(
        OneShotBuildRequest request,
        Func<string, Task> onLogLine,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onLogLine);

        await EnsureEnvironmentAsync(request.Arch, ct);

        var normalizedArch = ArchitectureNormalizer.Normalize(request.Arch);
        var imageForContainer = await EnsureImageAsync(request.ImageRef, request.Arch, ct);
        var artifactHostPath = Path.GetFullPath(request.ArtifactHostPath);
        Directory.CreateDirectory(artifactHostPath);

        // 交叉构建工具链（如 cmake/npm/cargo/make）常在源码树中写入构建缓存或临时文件，源码目录按读写挂载至 /workspace/src。
        var mounts = BuildMounts(artifactHostPath, normalizedArch, request.SourceHostPath);
        var proxyEnv = BuildContainerProxyEnv();
        List<string> env = [.. proxyEnv, .. CacheEnvironmentVariables];
        var shellPath = string.IsNullOrWhiteSpace(request.ShellPath) ? "/bin/sh" : request.ShellPath.Trim();

        var createParams = new CreateContainerParameters
        {
            Name = $"qdock-{request.InstanceId}",
            Image = imageForContainer,
            Platform = $"linux/{normalizedArch}",
            WorkingDir = string.IsNullOrWhiteSpace(request.SourceHostPath) ? "/workspace" : "/workspace/src",
            Cmd = [shellPath, "-c", request.Command],
            Env = env,
            // 一次性非交互构建关闭 TTY，使用 Docker 标准 8 字节多路复用帧并经由 MultiplexedStream 解复用，
            // 避免 PTY 把 \n 改写为 \r\n 或输出 ANSI 控制序列，同时保证 stdout/stderr 不含帧头乱码。
            Tty = false,
            OpenStdin = false,
            Labels = new Dictionary<string, string>
            {
                ["managed-by"] = "qdock",
                ["instance-id"] = request.InstanceId,
                ["build-job-id"] = request.BuildJobId,
                ["mode"] = "user-build",
                ["arch"] = normalizedArch
            },
            HostConfig = new HostConfig
            {
                Mounts = mounts,
                ExtraHosts = proxyEnv.Count > 0 ? ["host.docker.internal:host-gateway"] : null,
                Init = true,
                NanoCPUs = request.CpuCores * 1_000_000_000L,
                Memory = request.MemoryMb * 1024L * 1024L
            }
        };

        var created = await dockerClient.Containers.CreateContainerAsync(createParams, ct);
        var containerId = created.ID;
        try
        {
            var started = await dockerClient.Containers.StartContainerAsync(
                containerId,
                new ContainerStartParameters(),
                ct);
            if (!started)
            {
                throw new InvalidOperationException(
                    $"Docker failed to start build container {containerId} for job {request.BuildJobId}.");
            }

            logger.LogInformation(
                "Started one-shot build container {ContainerId} for job {BuildJobId} (instance {InstanceId}, {Arch})",
                containerId, request.BuildJobId, request.InstanceId, normalizedArch);

            var waitTask = dockerClient.Containers.WaitContainerAsync(containerId, ct);
            var logTask = StreamContainerLogLinesAsync(containerId, onLogLine, ct);

            try
            {
                await logTask;
                var waitResponse = await waitTask;

                if (!string.IsNullOrWhiteSpace(waitResponse.Error?.Message))
                {
                    throw new InvalidOperationException(
                        $"Docker container wait error for job {request.BuildJobId}: {waitResponse.Error.Message}");
                }

                return new OneShotBuildResult(containerId, checked((int)waitResponse.StatusCode));
            }
            catch
            {
                // 确保另一个并行任务的异常也被观察，避免 GC 阶段触发 UnobservedTaskException。
                _ = waitTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                _ = logTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }
        }
        finally
        {
            await RemoveContainerQuietlyAsync(containerId, $"build job {request.BuildJobId}");
        }
    }

    private List<Mount> BuildMounts(string artifactHostPath, string normalizedArch, string? sourceHostPath)
    {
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

        if (!string.IsNullOrWhiteSpace(sourceHostPath))
        {
            var fullSourcePath = Path.GetFullPath(sourceHostPath);
            if (!Directory.Exists(fullSourcePath))
            {
                throw new DirectoryNotFoundException($"Source directory does not exist: {fullSourcePath}");
            }

            mounts.Add(new Mount
            {
                Type = "bind",
                Source = fullSourcePath,
                Target = "/workspace/src"
            });
        }

        return mounts;
    }

    private async Task StreamContainerLogLinesAsync(
        string containerId,
        Func<string, Task> onLogLine,
        CancellationToken ct)
    {
        using var multiplexedStream = await dockerClient.Containers.GetContainerLogsAsync(
            containerId,
            new ContainerLogsParameters
            {
                ShowStdout = true,
                ShowStderr = true,
                Follow = true,
                Timestamps = false
            },
            ct);

        // 分别维护 stdout/stderr 的行解码与行缓冲，防止多路复用交替到达的半行字节互相拼接。
        var stdoutDecoder = new Utf8LineAccumulator();
        var stderrDecoder = new Utf8LineAccumulator();

        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await multiplexedStream.ReadOutputAsync(buffer, 0, buffer.Length, ct);
                if (read.EOF)
                {
                    break;
                }

                if (read.Count <= 0)
                {
                    continue;
                }

                var accumulator = read.Target == MultiplexedStream.TargetStream.StandardError
                    ? stderrDecoder
                    : stdoutDecoder;
                await accumulator.AppendAsync(buffer.AsSpan(0, read.Count), onLogLine);
            }

            await stdoutDecoder.FlushAsync(onLogLine);
            await stderrDecoder.FlushAsync(onLogLine);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class Utf8LineAccumulator
    {
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private readonly StringBuilder _line = new();
        private char[] _charBuffer = new char[4096];

        public Task AppendAsync(ReadOnlySpan<byte> bytes, Func<string, Task> onLine)
        {
            var maxChars = Encoding.UTF8.GetMaxCharCount(bytes.Length);
            if (_charBuffer.Length < maxChars)
            {
                _charBuffer = new char[maxChars];
            }

            var charCount = _decoder.GetChars(bytes, _charBuffer, flush: false);
            return EmitCompleteLinesAsync(_charBuffer.AsMemory(0, charCount), onLine);
        }

        public async Task FlushAsync(Func<string, Task> onLine)
        {
            var charCount = _decoder.GetChars(ReadOnlySpan<byte>.Empty, _charBuffer, flush: true);
            if (charCount > 0)
            {
                await EmitCompleteLinesAsync(_charBuffer.AsMemory(0, charCount), onLine);
            }

            if (_line.Length > 0)
            {
                var trailing = TrimTrailingCarriageReturn(_line);
                _line.Clear();
                await onLine(trailing);
            }
        }

        private async Task EmitCompleteLinesAsync(ReadOnlyMemory<char> chars, Func<string, Task> onLine)
        {
            var start = 0;
            while (start < chars.Length)
            {
                var newlineOffset = chars.Span[start..].IndexOf('\n');
                if (newlineOffset < 0)
                {
                    _line.Append(chars.Span[start..]);
                    return;
                }

                _line.Append(chars.Span.Slice(start, newlineOffset));
                var lineText = TrimTrailingCarriageReturn(_line);
                _line.Clear();
                await onLine(lineText);

                start += newlineOffset + 1;
            }
        }

        private static string TrimTrailingCarriageReturn(StringBuilder sb)
        {
            var length = sb.Length;
            if (length > 0 && sb[length - 1] == '\r')
            {
                length--;
            }

            return sb.ToString(0, length);
        }
    }

    public async Task<bool> StartExistingAsync(RuntimeEndpoint endpoint, CancellationToken ct = default)
    {
        try
        {
            var started = await dockerClient.Containers.StartContainerAsync(
                endpoint.ContainerId,
                new ContainerStartParameters(),
                ct);
            return started || await ProbeReadyAsync(endpoint, ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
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

    private async Task<string> EnsureImageAsync(string imageRef, string arch, CancellationToken ct)
    {
        var normalizedArch = ArchitectureNormalizer.Normalize(arch);
        var resolvedRef = ResolveImageRef(imageRef);
        var (repository, tag) = BuildArchScopedImageRef(resolvedRef, normalizedArch);
        var archScopedRef = $"{repository}:{tag}";

        if (await ImageExistsAsync(archScopedRef, ct))
        {
            return archScopedRef;
        }

        // A single-architecture image pulled manually for the matching platform can be reused as-is.
        if (await IsImageArchReadyAsync(resolvedRef, normalizedArch, ct))
        {
            await dockerClient.Images.TagImageAsync(
                resolvedRef,
                new ImageTagParameters { RepositoryName = repository, Tag = tag },
                ct);
            return archScopedRef;
        }

        // PullImageAsync pulls with Platform=linux/{arch} and tags the result with the arch-scoped tag.
        await PullImageAsync(imageRef, arch, null, ct);

        if (!await ImageExistsAsync(archScopedRef, ct))
        {
            throw new InvalidOperationException(
                $"Image '{resolvedRef}' is not available for platform linux/{normalizedArch}.");
        }

        return archScopedRef;
    }

    private async Task<bool> ImageExistsAsync(string imageRef, CancellationToken ct)
    {
        try
        {
            await dockerClient.Images.InspectImageAsync(imageRef, ct);
            return true;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private async Task<bool> IsImageArchReadyAsync(string imageRef, string normalizedArch, CancellationToken ct)
    {
        try
        {
            var inspect = await dockerClient.Images.InspectImageAsync(imageRef, ct);
            var architectureMatches = string.Equals(
                ArchitectureNormalizer.Normalize(inspect.Architecture ?? string.Empty),
                normalizedArch,
                StringComparison.Ordinal);
            var osMatches = string.IsNullOrEmpty(inspect.Os) ||
                inspect.Os.Equals("linux", StringComparison.OrdinalIgnoreCase);
            return architectureMatches && osMatches;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private static bool IsBinfmtHandlerRegistered(string binfmtPath)
    {
        try
        {
            if (!File.Exists(binfmtPath))
            {
                return false;
            }

            var lines = File.ReadAllLines(binfmtPath);
            var enabled = lines.Any(line => line.Trim().Equals("enabled", StringComparison.OrdinalIgnoreCase));
            var fixBinary = lines.Any(line =>
                line.TrimStart().StartsWith("flags:", StringComparison.OrdinalIgnoreCase) &&
                line.Contains('F'));
            return enabled && fixBinary;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task RemoveContainerQuietlyAsync(string containerId, string purpose)
    {
        try
        {
            await dockerClient.Containers.RemoveContainerAsync(
                containerId,
                new ContainerRemoveParameters { Force = true },
                CancellationToken.None);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Already removed.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove {Purpose} container {ContainerId}", purpose, containerId);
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

    private static (string Repository, string Tag) BuildArchScopedImageRef(string resolvedRef, string normalizedArch)
    {
        string fromImage;
        string tagPart;

        var atIndex = resolvedRef.IndexOf('@');
        if (atIndex >= 0)
        {
            fromImage = resolvedRef[..atIndex];
            var digest = resolvedRef[(atIndex + 1)..];
            var colon = digest.IndexOf(':');
            var hex = colon >= 0 ? digest[(colon + 1)..] : digest;
            tagPart = "digest-" + (hex.Length > 16 ? hex[..16] : hex);
        }
        else
        {
            (fromImage, tagPart) = SplitImageRef(resolvedRef);
        }

        var repository = SanitizeRepository(fromImage);
        var tag = SanitizeTag(tagPart);
        return ($"{LocalImageRepositoryPrefix}/{normalizedArch}/{repository}", tag);
    }

    private static string SanitizeRepository(string value)
    {
        var chars = value
            .ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/' ? c : '-')
            .ToArray();
        var sanitized = new string(chars).Trim('/');
        return string.IsNullOrEmpty(sanitized) ? "image" : sanitized;
    }

    private static string SanitizeTag(string value)
    {
        var chars = value
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-')
            .ToArray();
        var sanitized = new string(chars).TrimStart('.', '-');
        return string.IsNullOrEmpty(sanitized) ? "latest" : sanitized;
    }

    private static (string FromImage, string Tag) SplitImageRef(string imageRef)
    {
        // Digest-pinned references (repo@sha256:...) pass the digest as the API "tag" parameter.
        var atIndex = imageRef.IndexOf('@');
        if (atIndex >= 0)
        {
            return (imageRef[..atIndex], imageRef[(atIndex + 1)..]);
        }

        var lastColon = imageRef.LastIndexOf(':');
        var lastSlash = imageRef.LastIndexOf('/');
        if (lastColon > lastSlash)
        {
            return (imageRef[..lastColon], imageRef[(lastColon + 1)..]);
        }

        return (imageRef, "latest");
    }
}
