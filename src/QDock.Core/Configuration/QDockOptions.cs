namespace QDock.Core.Configuration;

public sealed class QDockOptions
{
    public const string SectionName = "QDock";

    public string DataRoot
    {
        get => field;
        set => field = string.IsNullOrWhiteSpace(value) ? GetDefaultDataRoot() : Path.GetFullPath(value);
    } = GetDefaultDataRoot();

    /// <summary>
    /// Optional Docker Engine endpoint override. When null, auto-detects Windows Named Pipe or Linux Unix Socket.
    /// </summary>
    public string? DockerEndpoint { get; set; }

    /// <summary>
    /// Optional Docker Hub registry mirror host (e.g. "docker.m.daocloud.io").
    /// When set, Docker Hub image refs are automatically rewritten to pull from this mirror.
    /// </summary>
    public string? RegistryMirror { get; set; }

    /// <summary>
    /// 系统级 QEMU 桌面轨道使用的 qemu-runner 镜像（linux/amd64，容器内包含 qemu-system-* 与 qemu-img）。
    /// </summary>
    public string QemuRunnerImage { get; set; } = "qdock/qemu-runner:latest";

    /// <summary>
    /// QMP JSON-RPC 连接/读写超时（秒）。
    /// </summary>
    public int QmpTimeoutSeconds { get; set; } = 5;

    /// <summary>
    /// 系统级虚拟机 SSH 终端桥接使用的 Guest 登录用户名。
    /// </summary>
    public string SystemSshUsername { get; set; } = "qdock";

    /// <summary>
    /// 系统级虚拟机 SSH 终端桥接使用的 Guest 登录密码（不得写入日志）。
    /// </summary>
    public string SystemSshPassword { get; set; } = "qdock";

    /// <summary>
    /// 系统级虚拟机 SSH 连接/Shell 创建超时（秒）。
    /// </summary>
    public int SystemSshConnectTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// 系统级实例启动就绪探测超时（秒），超时后标记 Error 并停止容器。
    /// </summary>
    public int SystemStartupTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// When true, automatically detects the host OS system proxy and injects it into build containers
    /// (rewriting localhost/127.0.0.1 to host.docker.internal).
    /// </summary>
    public bool UseSystemProxy { get; set; } = true;

    public string? HttpProxy { get; set; }
    public string? HttpsProxy { get; set; }
    public string? NoProxy { get; set; } = "localhost,127.0.0.1,host.docker.internal";

    public double MaxMemoryRatio { get; set; } = 0.75;
    public int MaxSystemInstances { get; set; } = 2;
    public int UserInstanceIdleMinutes { get; set; } = 30;
    public int SystemInstanceIdleMinutes { get; set; } = 120;

    public string[] AllowedOrigins { get; set; } =
    [
        "http://localhost:5173",
        "http://127.0.0.1:5173"
    ];

    public string? SessionToken { get; set; }

    public string DbDir => Path.Combine(DataRoot, "db");
    public string BaseImagesDir => Path.Combine(DataRoot, "base-images");
    public string OverlaysDir => Path.Combine(DataRoot, "overlays");
    public string RuntimeDir => Path.Combine(DataRoot, "runtime");
    public string CachesDir => Path.Combine(DataRoot, "caches");
    public string ArtifactsDir => Path.Combine(DataRoot, "artifacts");
    public string LogsDir => Path.Combine(DataRoot, "logs");
    public string DatabasePath => Path.Combine(DbDir, "qdock.db");

    public void EnsureDirectoriesCreated()
    {
        string[] directories =
        [
            DataRoot,
            DbDir,
            BaseImagesDir,
            OverlaysDir,
            RuntimeDir,
            CachesDir,
            ArtifactsDir,
            LogsDir
        ];

        foreach (var dir in directories)
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static string GetDefaultDataRoot()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(baseDir)
            ? Path.Combine(AppContext.BaseDirectory, "data")
            : Path.Combine(baseDir, "QDock");
    }
}
