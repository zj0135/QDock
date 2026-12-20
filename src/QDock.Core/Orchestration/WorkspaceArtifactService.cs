using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;
using QDock.Core.Domain;
using QDock.Core.Persistence;
using QDock.Core.Runtime;

namespace QDock.Core.Orchestration;

/// <summary>
/// 工作区与产物闭环服务：统一管理构建任务输出目录、构建日志路径、宿主机源码路径校验、
/// 构建后产物递归扫描与 SHA-256 计算，以及防路径穿越的物理路径安全解析。
/// </summary>
public sealed class WorkspaceArtifactService(
    IOptions<QDockOptions> options,
    ILogger<WorkspaceArtifactService> logger)
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly QDockOptions _options = options.Value;

    /// <summary>
    /// 解析并校验构建任务的宿主机产物目录（DATA_ROOT/artifacts/{jobId}）。
    /// </summary>
    public string GetJobArtifactDir(string jobId)
    {
        var safeJobId = ValidateSafeSegment(jobId, nameof(jobId));
        var root = Path.GetFullPath(_options.ArtifactsDir);
        var target = Path.GetFullPath(Path.Combine(root, safeJobId));
        EnsureWithinDirectory(root, target);
        return target;
    }

    /// <summary>
    /// 创建并返回构建任务的宿主机产物目录（DATA_ROOT/artifacts/{jobId}）。
    /// </summary>
    public string EnsureJobArtifactDir(string jobId)
    {
        var dir = GetJobArtifactDir(jobId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// 解析构建任务的日志物理路径（DATA_ROOT/logs/{jobId}.log）并确保 logs 目录存在。
    /// </summary>
    public string GetJobLogFilePath(string jobId)
    {
        var safeJobId = ValidateSafeSegment(jobId, nameof(jobId));
        var root = Path.GetFullPath(_options.LogsDir);
        Directory.CreateDirectory(root);
        var target = Path.GetFullPath(Path.Combine(root, $"{safeJobId}.log"));
        EnsureWithinDirectory(root, target);
        return target;
    }

    /// <summary>
    /// 规范化并校验宿主机源码目录；required=true 时空字符串返回错误，required=false 时空字符串返回 null。
    /// </summary>
    public string? ValidateAndNormalizeSourcePath(string? rawPath, bool required, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            if (required)
            {
                error = "sourcePath is required and must point to an existing host directory.";
            }

            return null;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(rawPath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid sourcePath: {ex.Message}";
            return null;
        }

        if (!Directory.Exists(fullPath))
        {
            error = $"Source directory does not exist: {fullPath}";
            return null;
        }

        return fullPath;
    }

    /// <summary>
    /// 递归扫描 DATA_ROOT/artifacts/{jobId}/ 中的常规文件（跳过空目录、符号链接/重解析点与越界路径），
    /// 计算 SizeBytes 与小写十六进制 SHA-256，并以 POSIX 风格相对路径（相对于 DATA_ROOT/artifacts，如 "{jobId}/app.deb"）写入 Artifacts 表。
    /// </summary>
    public async Task<IReadOnlyList<Artifact>> ScanAndRecordArtifactsAsync(
        QDockDbContext db,
        BuildJob job,
        CancellationToken ct = default)
    {
        var artifactsRoot = Path.GetFullPath(_options.ArtifactsDir);
        var jobDir = GetJobArtifactDir(job.Id);
        if (!Directory.Exists(jobDir))
        {
            return [];
        }

        var normalizedArch = ArchitectureNormalizer.Normalize(job.Arch);
        var discoveredFiles = EnumerateRegularFilesSafely(jobDir, job.Id);
        if (discoveredFiles.Count == 0)
        {
            return [];
        }

        var createdAt = DateTimeOffset.UtcNow;
        List<Artifact> artifacts = new(discoveredFiles.Count);

        foreach (var filePath in discoveredFiles)
        {
            ct.ThrowIfCancellationRequested();

            var fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists || IsReparsePointOrLink(fileInfo))
            {
                continue;
            }

            var relativeToArtifactsRoot = Path.GetRelativePath(artifactsRoot, filePath);
            if (!IsSafeRelativePath(relativeToArtifactsRoot))
            {
                logger.LogWarning(
                    "Skipping artifact outside artifacts root for job {JobId}: {FilePath}",
                    job.Id, filePath);
                continue;
            }

            var sha256 = await ComputeSha256HexAsync(filePath, ct);
            var posixRelativePath = relativeToArtifactsRoot.Replace('\\', '/');

            artifacts.Add(new Artifact
            {
                Id = $"art_{Guid.NewGuid():N}"[..16],
                BuildJobId = job.Id,
                Arch = normalizedArch,
                FileName = fileInfo.Name,
                RelativePath = posixRelativePath,
                SizeBytes = fileInfo.Length,
                Sha256 = sha256,
                CreatedAt = createdAt
            });
        }

        if (artifacts.Count > 0)
        {
            db.Artifacts.AddRange(artifacts);
            await db.SaveChangesAsync(ct);
        }

        return artifacts;
    }

    /// <summary>
    /// 按 Artifact 解析宿主机安全物理路径，严格校验不逃逸出 DATA_ROOT/artifacts 且不是符号链接。
    /// 路径非法或越界时返回 false。
    /// </summary>
    public bool TryResolveArtifactPhysicalPath(Artifact artifact, out string physicalPath)
    {
        physicalPath = string.Empty;
        if (artifact is null || string.IsNullOrWhiteSpace(artifact.RelativePath))
        {
            return false;
        }

        var rawRelative = artifact.RelativePath.Trim();
        // 拒绝任何绝对路径（含 POSIX 前导 '/'、UNC '\\'、Windows 盘符前缀 'C:' 等）。
        if (Path.IsPathRooted(rawRelative) ||
            rawRelative.StartsWith('/') ||
            rawRelative.StartsWith('\\'))
        {
            return false;
        }

        var artifactsRoot = Path.GetFullPath(_options.ArtifactsDir);
        var segments = rawRelative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var candidate = artifactsRoot;
        foreach (var segment in segments)
        {
            if (segment is "." or ".." || segment.Contains('\0') || segment.Contains(':'))
            {
                return false;
            }

            candidate = Path.Combine(candidate, segment);
        }

        string resolved;
        try
        {
            resolved = Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!IsWithinDirectory(artifactsRoot, resolved))
        {
            return false;
        }

        // 若目标存在，额外校验链路本身及最终目标不是指向仓库外部的符号链接。
        if (File.Exists(resolved))
        {
            var info = new FileInfo(resolved);
            if (IsReparsePointOrLink(info) || HasSymlinkAncestorWithinRoot(artifactsRoot, resolved))
            {
                return false;
            }
        }

        physicalPath = resolved;
        return true;
    }

    /// <summary>
    /// 校验构建日志文件路径仍在 DATA_ROOT/logs 下（防数据库被篡改导致读取任意宿主机文件）。
    /// </summary>
    public bool TryResolveLogFilePath(string? storedLogPath, string jobId, out string physicalPath)
    {
        physicalPath = string.Empty;
        var logsRoot = Path.GetFullPath(_options.LogsDir);
        string candidate;
        if (string.IsNullOrWhiteSpace(storedLogPath))
        {
            try
            {
                candidate = GetJobLogFilePath(jobId);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
        else
        {
            try
            {
                candidate = Path.IsPathRooted(storedLogPath)
                    ? Path.GetFullPath(storedLogPath)
                    : Path.GetFullPath(Path.Combine(logsRoot, storedLogPath));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        if (!IsWithinDirectory(logsRoot, candidate))
        {
            return false;
        }

        if (File.Exists(candidate))
        {
            var info = new FileInfo(candidate);
            if (IsReparsePointOrLink(info))
            {
                return false;
            }
        }

        physicalPath = candidate;
        return true;
    }

    private List<string> EnumerateRegularFilesSafely(string jobDir, string jobId)
    {
        var jobRoot = Path.GetFullPath(jobDir);
        List<string> results = [];
        Queue<string> pendingDirs = new();
        pendingDirs.Enqueue(jobRoot);

        while (pendingDirs.Count > 0)
        {
            var currentDir = pendingDirs.Dequeue();
            DirectoryInfo dirInfo;
            try
            {
                dirInfo = new DirectoryInfo(currentDir);
                if (!dirInfo.Exists)
                {
                    continue;
                }

                if (!string.Equals(dirInfo.FullName, jobRoot, PathComparison) && IsReparsePointOrLink(dirInfo))
                {
                    logger.LogWarning("Skipping symlink directory during artifact scan for job {JobId}: {Dir}", jobId, currentDir);
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Skipping unreadable directory during artifact scan for job {JobId}: {Dir}", jobId, currentDir);
                continue;
            }

            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = dirInfo.EnumerateFileSystemInfos();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Failed to enumerate directory during artifact scan for job {JobId}: {Dir}", jobId, currentDir);
                continue;
            }

            foreach (var entry in entries)
            {
                if (IsReparsePointOrLink(entry))
                {
                    logger.LogWarning("Skipping symlink/reparse point during artifact scan for job {JobId}: {Path}", jobId, entry.FullName);
                    continue;
                }

                var fullEntryPath = Path.GetFullPath(entry.FullName);
                if (!IsWithinDirectory(jobRoot, fullEntryPath))
                {
                    logger.LogWarning("Skipping out-of-bounds entry during artifact scan for job {JobId}: {Path}", jobId, fullEntryPath);
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    pendingDirs.Enqueue(fullEntryPath);
                }
                else if (entry is FileInfo)
                {
                    results.Add(fullEntryPath);
                }
            }
        }

        results.Sort(StringComparer.Ordinal);
        return results;
    }

    private static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexStringLower(hash);
    }

    private static bool IsReparsePointOrLink(FileSystemInfo info) =>
        info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null;

    private static bool HasSymlinkAncestorWithinRoot(string rootFullPath, string targetFullPath)
    {
        var current = Path.GetDirectoryName(targetFullPath);
        while (!string.IsNullOrEmpty(current) &&
               !string.Equals(TrimTrailingSeparators(current), TrimTrailingSeparators(rootFullPath), PathComparison) &&
               IsWithinDirectory(rootFullPath, current))
        {
            var dirInfo = new DirectoryInfo(current);
            if (dirInfo.Exists && IsReparsePointOrLink(dirInfo))
            {
                return true;
            }

            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    private static string ValidateSafeSegment(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Identifier cannot be empty.", paramName);
        }

        var trimmed = value.Trim();
        if (trimmed is "." or ".." ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains('\0'))
        {
            throw new ArgumentException($"Invalid path segment '{value}'.", paramName);
        }

        return trimmed;
    }

    private static bool IsSafeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            return false;
        }

        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0 && segments.All(s => s is not "." and not "..");
    }

    private static void EnsureWithinDirectory(string rootDir, string candidatePath)
    {
        if (!IsWithinDirectory(rootDir, candidatePath))
        {
            throw new InvalidOperationException($"Path '{candidatePath}' escapes root directory '{rootDir}'.");
        }
    }

    private static bool IsWithinDirectory(string rootDir, string candidatePath)
    {
        var normalizedRoot = TrimTrailingSeparators(Path.GetFullPath(rootDir));
        var normalizedCandidate = TrimTrailingSeparators(Path.GetFullPath(candidatePath));

        if (string.Equals(normalizedCandidate, normalizedRoot, PathComparison))
        {
            return false;
        }

        var rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(rootPrefix, PathComparison);
    }

    private static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path);
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.IsNullOrEmpty(trimmed) && !string.IsNullOrEmpty(root) ? root : trimmed;
    }
}
