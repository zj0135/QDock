using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using CliWrap;

namespace QDock.Desktop.Services;

/// <summary>
/// 负责在桌面端启动时自动拉起本地 QDock.Api 子进程（也可通过 --api-url 接入外部后端），
/// 注入临时随机 SessionToken 与自定义协议 Origin 白名单，并在退出时安全终止子进程。
/// </summary>
public sealed class BackendHostService : IAsyncDisposable
{
    public const string CustomSchemeOrigin = "app://qdock";

    private readonly object _logLock = new();
    private readonly Queue<string> _recentLogs = new();
    private const int MaxLogLines = 80;

    private CancellationTokenSource? _processCts;
    private Task? _processTask;
    private HttpClient? _probeClient;
    private bool _ownsProcess;

    public string BaseUrl { get; private set; } = string.Empty;
    public string SessionToken { get; private set; } = string.Empty;
    public bool IsExternal { get; private set; }
    public string? LastError { get; private set; }

    public void UpdateSessionToken(string token)
    {
        SessionToken = token?.Trim() ?? string.Empty;
    }

    public event Action<string>? LogLineReceived;

    public string[] AllowedWebViewOrigins { get; } =
    [
        CustomSchemeOrigin,
        "https://app.qdock",
        "http://app.qdock",
        "http://qdock.localhost",
        "https://qdock.localhost"
    ];

    public IReadOnlyList<string> GetRecentLogs()
    {
        lock (_logLock)
        {
            return [.. _recentLogs];
        }
    }

    public async Task StartAsync(string? externalApiUrl, string? explicitToken, CancellationToken ct)
    {
        LastError = null;
        _probeClient ??= new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        if (!string.IsNullOrWhiteSpace(externalApiUrl))
        {
            IsExternal = true;
            _ownsProcess = false;
            BaseUrl = externalApiUrl.Trim().TrimEnd('/');
            SessionToken = ResolveExternalToken(explicitToken);
            AppendLog($"连接外部后端: {BaseUrl}");
            await WaitForHealthyAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            return;
        }

        IsExternal = false;
        var port = PickLoopbackPort(preferredPort: 5000);
        BaseUrl = $"http://127.0.0.1:{port}";
        SessionToken = !string.IsNullOrWhiteSpace(explicitToken)
            ? explicitToken.Trim()
            : Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        var launchTarget = ResolveApiLaunchTarget();
        if (launchTarget is null)
        {
            LastError = "未找到 QDock.Api 可执行文件、DLL 或项目目录，请先执行 dotnet build 或通过 --api-url 指定后端地址。";
            throw new FileNotFoundException(LastError);
        }

        var env = new Dictionary<string, string?>
        {
            ["ASPNETCORE_URLS"] = BaseUrl,
            ["DOTNET_URLS"] = BaseUrl,
            ["QDock__SessionToken"] = SessionToken
        };
        for (int i = 0; i < AllowedWebViewOrigins.Length; i++)
        {
            env[$"QDock__AllowedOrigins__{i}"] = AllowedWebViewOrigins[i];
        }

        AppendLog($"正在自动拉起后端 ({launchTarget.Description}) -> {BaseUrl}");

        var command = Cli.Wrap(launchTarget.Executable)
            .WithArguments(launchTarget.Arguments)
            .WithWorkingDirectory(launchTarget.WorkingDirectory)
            .WithEnvironmentVariables(env)
            .WithValidation(CommandResultValidation.None)
            .WithStandardOutputPipe(PipeTarget.ToDelegate(AppendLog))
            .WithStandardErrorPipe(PipeTarget.ToDelegate(line => AppendLog($"[stderr] {line}")));

        _processCts = new CancellationTokenSource();
        _ownsProcess = true;
        _processTask = Task.Run(async () =>
        {
            try
            {
                var result = await command.ExecuteAsync(_processCts.Token).ConfigureAwait(false);
                AppendLog($"QDock.Api 已退出 (ExitCode={result.ExitCode})");
            }
            catch (OperationCanceledException)
            {
                AppendLog("QDock.Api 已按桌面端请求停止。");
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                AppendLog($"[error] 后端进程异常: {ex.Message}");
            }
        });

        try
        {
            await WaitForHealthyAsync(TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
            AppendLog("QDock.Api 健康检查通过。");
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync()
    {
        if (!_ownsProcess || _processCts is null)
        {
            return;
        }

        try
        {
            await _processCts.CancelAsync().ConfigureAwait(false);
            if (_processTask is not null)
            {
                await _processTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            AppendLog("等待 QDock.Api 退出超时。");
        }
        catch (OperationCanceledException)
        {
            // 正常取消路径
        }
        finally
        {
            _processCts.Dispose();
            _processCts = null;
            _processTask = null;
            _ownsProcess = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _probeClient?.Dispose();
        _probeClient = null;
    }

    private async Task WaitForHealthyAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        // 优先探测仅依赖 SQLite 的 /api/templates（带 Token）或无 Token 时的 /api/health，
        // 避免 Docker 未启动时 /api/health 等待 Docker 管道超时而拖慢桌面端启动。
        var probeUrl = string.IsNullOrWhiteSpace(SessionToken)
            ? $"{BaseUrl}/api/health"
            : $"{BaseUrl}/api/templates";
        Exception? lastEx = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            if (_ownsProcess && _processTask is { IsCompleted: true })
            {
                throw new InvalidOperationException(
                    $"QDock.Api 启动后提前退出。\n最近日志：\n{string.Join('\n', GetRecentLogs())}");
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, probeUrl);
                if (!string.IsNullOrWhiteSpace(SessionToken))
                {
                    req.Headers.TryAddWithoutValidation("X-QDock-Token", SessionToken);
                }
                using var resp = await _probeClient!.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    return;
                }
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new QDockApiException((int)resp.StatusCode, $"会话 Token 无效或已过期 (HTTP {(int)resp.StatusCode})");
                }
                lastEx = new HttpRequestException($"就绪探测返回 HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                lastEx = ex;
            }

            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"等待后端就绪超时 ({timeout.TotalSeconds:F0}s): {lastEx?.Message}\n最近日志：\n{string.Join('\n', GetRecentLogs())}");
    }

    private void AppendLog(string line)
    {
        // 严禁把 SessionToken 写进界面或日志缓冲
        if (!string.IsNullOrEmpty(SessionToken) && line.Contains(SessionToken, StringComparison.OrdinalIgnoreCase))
        {
            line = line.Replace(SessionToken, "***", StringComparison.OrdinalIgnoreCase);
        }

        lock (_logLock)
        {
            _recentLogs.Enqueue(line);
            while (_recentLogs.Count > MaxLogLines)
            {
                _recentLogs.Dequeue();
            }
        }

        LogLineReceived?.Invoke(line);
    }

    private static int PickLoopbackPort(int preferredPort)
    {
        if (IsPortAvailable(preferredPort))
        {
            return preferredPort;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static bool IsPortAvailable(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static string ResolveExternalToken(string? explicitToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitToken))
        {
            return explicitToken.Trim();
        }

        var envToken = Environment.GetEnvironmentVariable("QDOCK_TOKEN");
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            return envToken.Trim();
        }

        var dataRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var defaultRoot = string.IsNullOrWhiteSpace(dataRoot)
            ? Path.Combine(AppContext.BaseDirectory, "data")
            : Path.Combine(dataRoot, "QDock");
        var tokenFile = Path.Combine(defaultRoot, "runtime", "session-token");
        return File.Exists(tokenFile) ? File.ReadAllText(tokenFile).Trim() : string.Empty;
    }

    private sealed record LaunchTarget(string Executable, string[] Arguments, string WorkingDirectory, string Description);

    private static LaunchTarget? ResolveApiLaunchTarget()
    {
        var baseDir = AppContext.BaseDirectory;
        var exeName = OperatingSystem.IsWindows() ? "QDock.Api.exe" : "QDock.Api";

        // 1. 同级发布目录（打包分发模式）
        var siblingExe = Path.Combine(baseDir, exeName);
        if (File.Exists(siblingExe))
        {
            return new LaunchTarget(siblingExe, [], baseDir, siblingExe);
        }

        var siblingDll = Path.Combine(baseDir, "QDock.Api.dll");
        if (File.Exists(siblingDll))
        {
            return new LaunchTarget("dotnet", [siblingDll], baseDir, siblingDll);
        }

        // 2. 向上查找仓库根目录中的 src/QDock.Api（开发运行模式）
        var dir = new DirectoryInfo(baseDir);
        while (dir is not null)
        {
            var apiDir = Path.Combine(dir.FullName, "src", "QDock.Api");
            var apiProj = Path.Combine(apiDir, "QDock.Api.csproj");
            if (File.Exists(apiProj))
            {
                string[] configs =
                [
#if DEBUG
                    "Debug", "Release"
#else
                    "Release", "Debug"
#endif
                ];

                foreach (var cfg in configs)
                {
                    var dllPath = Path.Combine(apiDir, "bin", cfg, "net10.0", "QDock.Api.dll");
                    if (File.Exists(dllPath))
                    {
                        return new LaunchTarget("dotnet", [dllPath], apiDir, dllPath);
                    }
                }

                return new LaunchTarget(
                    "dotnet",
                    ["run", "--project", apiProj, "--no-launch-profile"],
                    dir.FullName,
                    apiProj);
            }

            dir = dir.Parent;
        }

        return null;
    }
}
