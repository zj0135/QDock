using System.Collections.Concurrent;
using System.Text;
using Microsoft.EntityFrameworkCore;
using QDock.Api.Hubs;
using QDock.Core.Domain;
using QDock.Core.Orchestration;
using QDock.Core.Persistence;
using QDock.Core.Runtime;
using QDock.Runtime.Docker;

namespace QDock.Api.Services;

public sealed record SubmitBuildJobCommand(
    string TemplateId,
    string Command,
    string? SourcePath = null,
    int? CpuCores = null,
    long? MemoryMb = null
);

public enum BuildSubmissionErrorKind
{
    Validation,
    NotFound
}

public sealed record BuildSubmissionResult(
    BuildJob? Job,
    ImageTemplate? Template,
    string? Error,
    BuildSubmissionErrorKind? ErrorKind)
{
    public bool Succeeded => Job is not null;
}

public enum BuildCancelResult
{
    Accepted,
    NotFound,
    AlreadyFinished
}

/// <summary>
/// 一键自动化交叉打包后台编排服务：
/// 提交时即刻落盘 Pending 任务并返回，实际执行在独立后台任务中运行（取消令牌仅绑定应用停机与单任务取消，绝不绑定 HTTP RequestAborted）。
/// 全程通过 HostQuotaGuard 预扣配额、TemplatePullService 等待镜像就绪、DockerUserModeProvider 流式采集日志并落盘/经 SignalR 推送，
/// 无论成功、失败或取消均在 finally 中销毁临时容器、关闭日志句柄并释放配额。
/// </summary>
public sealed class BuildJobService(
    IServiceScopeFactory scopeFactory,
    DockerUserModeProvider userModeProvider,
    HostQuotaGuard quotaGuard,
    TemplatePullService pullService,
    WorkspaceArtifactService artifactService,
    WorkspaceEventPublisher eventPublisher,
    IHostApplicationLifetime lifetime,
    ILogger<BuildJobService> logger)
{
    private const int MinCpuCores = 1;
    private const int MaxCpuCores = 64;
    private const long MinMemoryMb = 256;
    private const long MaxMemoryMb = 1024 * 1024;

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeJobCts = new(StringComparer.Ordinal);

    /// <summary>
    /// 校验并创建一条 Pending 状态的 BuildJob，然后异步派发后台执行。
    /// </summary>
    public async Task<BuildSubmissionResult> SubmitAsync(SubmitBuildJobCommand input, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.TemplateId))
        {
            return new BuildSubmissionResult(null, null, "templateId is required.", BuildSubmissionErrorKind.Validation);
        }

        if (string.IsNullOrWhiteSpace(input.Command))
        {
            return new BuildSubmissionResult(null, null, "command is required.", BuildSubmissionErrorKind.Validation);
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();

        var template = await db.ImageTemplates
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == input.TemplateId.Trim() && t.IsEnabled, ct);

        if (template is null)
        {
            return new BuildSubmissionResult(
                null,
                null,
                $"Template '{input.TemplateId}' not found or disabled.",
                BuildSubmissionErrorKind.NotFound);
        }

        if (template.Mode != RuntimeMode.UserModeBuild)
        {
            return new BuildSubmissionResult(
                null,
                null,
                $"Template '{template.Id}' has mode '{template.Mode}'; automated builds only support UserModeBuild templates.",
                BuildSubmissionErrorKind.Validation);
        }

        var cpu = input.CpuCores ?? template.DefaultCpu;
        if (cpu is < MinCpuCores or > MaxCpuCores)
        {
            return new BuildSubmissionResult(
                null,
                null,
                $"cpuCores must be between {MinCpuCores} and {MaxCpuCores}.",
                BuildSubmissionErrorKind.Validation);
        }

        var memoryMb = input.MemoryMb ?? template.DefaultMemoryMb;
        if (memoryMb is < MinMemoryMb or > MaxMemoryMb)
        {
            return new BuildSubmissionResult(
                null,
                null,
                $"memoryMb must be between {MinMemoryMb} and {MaxMemoryMb}.",
                BuildSubmissionErrorKind.Validation);
        }

        // SourcePath 实体为非空字符串：传值时严格校验宿主机目录存在且合法；留空时允许无源码挂载的独立构建（以空字符串落库）。
        var normalizedSourcePath = artifactService.ValidateAndNormalizeSourcePath(
            input.SourcePath,
            required: false,
            out var pathError);
        if (pathError is not null)
        {
            return new BuildSubmissionResult(null, null, pathError, BuildSubmissionErrorKind.Validation);
        }

        var now = DateTimeOffset.UtcNow;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var jobId = $"job_{now:yyyyMMddHHmmss}_{suffix}";
        var ephemeralInstanceId = $"build_{suffix}";
        var logFilePath = artifactService.GetJobLogFilePath(jobId);

        var job = new BuildJob
        {
            Id = jobId,
            InstanceId = ephemeralInstanceId,
            TemplateId = template.Id,
            Arch = ArchitectureNormalizer.Normalize(template.Arch),
            SourcePath = normalizedSourcePath ?? string.Empty,
            Command = input.Command.Trim(),
            Status = BuildJobStatus.Pending,
            LogFilePath = logFilePath,
            StartedAt = now
        };

        db.BuildJobs.Add(job);
        await db.SaveChangesAsync(ct);

        var jobCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        _activeJobCts[jobId] = jobCts;

        // 后台任务不绑定 HTTP 请求令牌，也不向调用方传播异常；异常全部在 RunJobAsync 内部消化并落盘。
        var executionContext = new BuildExecutionContext(
            job.Id,
            ephemeralInstanceId,
            template.Id,
            template.ImageRef,
            job.Arch,
            template.ShellPath,
            cpu,
            memoryMb,
            normalizedSourcePath,
            job.Command,
            logFilePath);

        _ = Task.Run(() => RunJobSafelyAsync(executionContext, jobCts), CancellationToken.None);

        return new BuildSubmissionResult(job, template, null, null);
    }

    /// <summary>
    /// 请求取消一个正在排队的或运行中的构建任务。
    /// </summary>
    public async Task<BuildCancelResult> CancelAsync(string jobId, CancellationToken ct = default)
    {
        if (_activeJobCts.TryGetValue(jobId, out var cts))
        {
            try
            {
                await cts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // 任务刚刚结束并释放了 CTS，下面按数据库终态判定返回结果。
            }

            return BuildCancelResult.Accepted;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
        var status = await db.BuildJobs
            .AsNoTracking()
            .Where(j => j.Id == jobId)
            .Select(j => (BuildJobStatus?)j.Status)
            .FirstOrDefaultAsync(ct);

        if (status is null)
        {
            return BuildCancelResult.NotFound;
        }

        return status is BuildJobStatus.Pending or BuildJobStatus.Running
            ? BuildCancelResult.Accepted
            : BuildCancelResult.AlreadyFinished;
    }

    private async Task RunJobSafelyAsync(BuildExecutionContext ctx, CancellationTokenSource jobCts)
    {
        try
        {
            await ExecuteJobAsync(ctx, jobCts.Token);
        }
        catch (Exception ex)
        {
            // 兜底防线：绝不让后台任务抛出未观察异常。
            logger.LogError(ex, "Unhandled exception while executing build job {JobId}", ctx.JobId);
        }
        finally
        {
            _activeJobCts.TryRemove(ctx.JobId, out _);
            jobCts.Dispose();
        }
    }

    private async Task ExecuteJobAsync(BuildExecutionContext ctx, CancellationToken ct)
    {
        Guid? quotaReservationId = null;
        StreamWriter? logWriter = null;
        var finalStatus = BuildJobStatus.Failed;
        int? exitCode = null;
        var artifactCount = 0;
        string? finalMessage = null;

        try
        {
            // 提前打开日志文件句柄（共享读权限，支持构建过程中同步查看日志），便于记录配额/拉取/构建全流程日志。
            var logStream = new FileStream(
                ctx.LogFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: 4096,
                useAsync: true);
            logWriter = new StreamWriter(logStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true
            };

            async Task EmitLogAsync(string line)
            {
                try
                {
                    await logWriter.WriteLineAsync(line);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to append build log line for job {JobId}", ctx.JobId);
                }

                await eventPublisher.BuildLogReceivedAsync(ctx.JobId, line, CancellationToken.None);
            }

            await EmitLogAsync($"[QDock] Build job {ctx.JobId} queued (arch={ctx.Arch}, image={ctx.ImageRef}, cpu={ctx.CpuCores}, mem={ctx.MemoryMb}MB).");

            // 1. 通过 HostQuotaGuard 预扣宿主机配额（与交互式实例共享配额保护，防止并发构建导致 OOM）。
            var quota = await quotaGuard.TryReserveAsync(ctx.InstanceId, RuntimeMode.UserModeBuild, ctx.MemoryMb, ct);
            if (!quota.Allowed)
            {
                finalStatus = BuildJobStatus.Failed;
                finalMessage = quota.RejectionReason ?? "Host resource quota exceeded.";
                await EmitLogAsync($"[QDock] Quota rejected: {finalMessage}");
                return;
            }

            quotaReservationId = quota.ReservationId;

            await UpdateJobRunningAsync(ctx.JobId);
            await eventPublisher.BuildJobStatusChangedAsync(
                ctx.JobId,
                BuildJobStatus.Running,
                exitCode: null,
                artifactCount: 0,
                message: "构建任务已开始执行",
                CancellationToken.None);

            // 2. 复用/等待后台镜像拉取完成（避免重复拉取或同步阻塞）。
            await EmitLogAsync($"[QDock] Ensuring target image {ctx.ImageRef} (linux/{ctx.Arch})...");
            await pullService.WaitForImageAsync(ctx.TemplateId, ctx.ImageRef, ctx.Arch, ct);

            // 3. 准备宿主机产物目录并执行一次性构建容器（内部 finally 保证任何路径下可靠销毁容器）。
            var artifactDir = artifactService.EnsureJobArtifactDir(ctx.JobId);
            await EmitLogAsync($"[QDock] Starting build container (output -> /workspace/dist)...");

            var buildRequest = new OneShotBuildRequest(
                BuildJobId: ctx.JobId,
                InstanceId: ctx.InstanceId,
                Arch: ctx.Arch,
                ImageRef: ctx.ImageRef,
                CpuCores: ctx.CpuCores,
                MemoryMb: ctx.MemoryMb,
                SourceHostPath: ctx.SourceHostPath,
                ArtifactHostPath: artifactDir,
                Command: ctx.Command,
                ShellPath: ctx.ShellPath);

            var result = await userModeProvider.RunOneShotBuildAsync(buildRequest, EmitLogAsync, ct);
            exitCode = result.ExitCode;

            if (result.ExitCode == 0)
            {
                await EmitLogAsync("[QDock] Build exited with code 0. Scanning /workspace/dist for artifacts...");

                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
                var jobEntity = await db.BuildJobs.FirstOrDefaultAsync(j => j.Id == ctx.JobId, CancellationToken.None);
                if (jobEntity is not null)
                {
                    var recorded = await artifactService.ScanAndRecordArtifactsAsync(db, jobEntity, CancellationToken.None);
                    artifactCount = recorded.Count;
                }

                finalStatus = BuildJobStatus.Succeeded;
                finalMessage = $"构建成功，共采集 {artifactCount} 个产物文件。";
                await EmitLogAsync($"[QDock] Succeeded. Recorded {artifactCount} artifact(s).");
            }
            else
            {
                finalStatus = BuildJobStatus.Failed;
                finalMessage = $"构建进程异常退出（退出码 {result.ExitCode}）。";
                await EmitLogAsync($"[QDock] Build failed with exit code {result.ExitCode}.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            finalStatus = BuildJobStatus.Cancelled;
            finalMessage = lifetime.ApplicationStopping.IsCancellationRequested
                ? "应用正在停止，构建任务已取消。"
                : "构建任务已被用户取消。";

            if (logWriter is not null)
            {
                try
                {
                    await logWriter.WriteLineAsync($"[QDock] {finalMessage}");
                }
                catch
                {
                    // Best-effort log flush.
                }
            }

            await eventPublisher.BuildLogReceivedAsync(ctx.JobId, $"[QDock] {finalMessage}", CancellationToken.None);
            logger.LogInformation("Build job {JobId} cancelled: {Reason}", ctx.JobId, finalMessage);
        }
        catch (Exception ex)
        {
            finalStatus = BuildJobStatus.Failed;
            finalMessage = ex.Message;

            if (logWriter is not null)
            {
                try
                {
                    await logWriter.WriteLineAsync($"[QDock] Error: {ex.Message}");
                }
                catch
                {
                    // Best-effort log flush.
                }
            }

            await eventPublisher.BuildLogReceivedAsync(ctx.JobId, $"[QDock] Error: {ex.Message}", CancellationToken.None);
            logger.LogWarning(ex, "Build job {JobId} failed", ctx.JobId);
        }
        finally
        {
            if (logWriter is not null)
            {
                try
                {
                    await logWriter.FlushAsync();
                    await logWriter.DisposeAsync();
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to close log writer for build job {JobId}", ctx.JobId);
                }
            }

            await quotaGuard.ReleaseAsync(ctx.InstanceId, quotaReservationId);
            await FinalizeJobAsync(ctx.JobId, finalStatus, exitCode);
            await eventPublisher.BuildJobStatusChangedAsync(
                ctx.JobId,
                finalStatus,
                exitCode,
                artifactCount,
                finalMessage,
                CancellationToken.None);
        }
    }

    private async Task UpdateJobRunningAsync(string jobId)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
            await db.BuildJobs
                .Where(j => j.Id == jobId && j.Status == BuildJobStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, BuildJobStatus.Running), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to transition build job {JobId} to Running", jobId);
        }
    }

    private async Task FinalizeJobAsync(string jobId, BuildJobStatus status, int? exitCode)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
            var finishedAt = DateTimeOffset.UtcNow;
            await db.BuildJobs
                .Where(j => j.Id == jobId)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(j => j.Status, status)
                        .SetProperty(j => j.ExitCode, exitCode)
                        .SetProperty(j => j.FinishedAt, finishedAt),
                    CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to persist terminal status {Status} for build job {JobId}", status, jobId);
        }
    }

    private sealed record BuildExecutionContext(
        string JobId,
        string InstanceId,
        string TemplateId,
        string ImageRef,
        string Arch,
        string ShellPath,
        int CpuCores,
        long MemoryMb,
        string? SourceHostPath,
        string Command,
        string LogFilePath);
}
