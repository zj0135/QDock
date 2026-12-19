using System.Collections.Concurrent;
using Docker.DotNet.Models;
using QDock.Api.Hubs;
using QDock.Runtime.Docker;

namespace QDock.Api.Services;

public sealed record TemplatePullSnapshot(
    string TemplateId,
    string ImageRef,
    string Arch,
    string Status,
    double Progress,
    string? Message,
    string? Error);

/// <summary>
/// 后台镜像拉取服务：状态仅保存在内存（不落库），拉取任务绑定应用生命周期而非 HTTP 请求；
/// 同一模板并发请求复用同一个任务，进度通过 SignalR 节流广播。
/// </summary>
public sealed class TemplatePullService(
    DockerUserModeProvider provider,
    WorkspaceEventPublisher publisher,
    IHostApplicationLifetime lifetime,
    ILogger<TemplatePullService> logger)
{
    public const string StatusPulling = "pulling";
    public const string StatusSucceeded = "succeeded";
    public const string StatusFailed = "failed";

    private const int ProgressBroadcastIntervalMs = 300;
    private const double ProgressBroadcastDelta = 5d;

    private readonly ConcurrentDictionary<string, PullJob> _jobs = new(StringComparer.Ordinal);

    public TemplatePullSnapshot? GetSnapshot(string templateId) =>
        _jobs.TryGetValue(templateId, out var job) ? job.Snapshot() : null;

    /// <summary>
    /// 启动或复用指定模板的拉取任务，立即返回当前状态快照（不等待拉取完成）。
    /// </summary>
    public async Task<TemplatePullSnapshot> StartPullAsync(
        string templateId,
        string imageRef,
        string arch,
        CancellationToken ct = default)
    {
        var job = await GetOrCreateJobAsync(templateId, imageRef, arch, ct);
        return job.Snapshot();
    }

    /// <summary>
    /// 供创建实例复用/等待进行中的拉取任务；等待取消只影响调用方，不会中断后台拉取。
    /// 若无进行中任务且本地镜像已就绪，则直接返回，不写入伪拉取记录也不触发额外广播。
    /// </summary>
    public async Task<TemplatePullSnapshot> WaitForImageAsync(
        string templateId,
        string imageRef,
        string arch,
        CancellationToken ct = default)
    {
        if (!_jobs.TryGetValue(templateId, out var existing) || existing.Snapshot().Status != StatusPulling)
        {
            if (await IsImageReadySafeAsync(imageRef, arch, ct))
            {
                return new TemplatePullSnapshot(templateId, imageRef, arch, StatusSucceeded, 100, "镜像已就绪", null);
            }
        }

        var job = await GetOrCreateJobAsync(templateId, imageRef, arch, ct);
        if (job.Snapshot().Status == StatusPulling)
        {
            await job.Completion.Task.WaitAsync(ct);
        }

        var snapshot = job.Snapshot();
        if (snapshot.Status == StatusFailed)
        {
            throw new InvalidOperationException(
                $"拉取镜像 '{imageRef}' ({arch}) 失败：{snapshot.Error ?? snapshot.Message}");
        }

        return snapshot;
    }

    private async Task<PullJob> GetOrCreateJobAsync(
        string templateId,
        string imageRef,
        string arch,
        CancellationToken ct)
    {
        while (true)
        {
            if (_jobs.TryGetValue(templateId, out var existing))
            {
                var snapshot = existing.Snapshot();
                if (snapshot.Status == StatusPulling)
                {
                    return existing;
                }

                // 已有终态任务：镜像仍就绪则直接复用（重复 POST /pull 幂等）。
                if (await IsImageReadySafeAsync(imageRef, arch, ct))
                {
                    if (snapshot.Status != StatusSucceeded)
                    {
                        await CompleteJobAsync(existing, "镜像已就绪");
                    }

                    return existing;
                }

                // 上次失败或镜像已被移除：替换为新任务后重试。
                var replacement = new PullJob(templateId, imageRef, arch);
                if (_jobs.TryUpdate(templateId, replacement, existing))
                {
                    StartBackground(replacement);
                    return replacement;
                }

                continue;
            }

            var ready = await IsImageReadySafeAsync(imageRef, arch, ct);
            var job = new PullJob(templateId, imageRef, arch);
            if (ready)
            {
                job.MarkSucceeded("镜像已就绪", 100);
            }

            if (!_jobs.TryAdd(templateId, job))
            {
                continue;
            }

            if (ready)
            {
                await EnqueuePublishAsync(job, job.Snapshot());
            }
            else
            {
                StartBackground(job);
            }

            return job;
        }
    }

    private void StartBackground(PullJob job)
    {
        _ = Task.Run(() => RunPullAsync(job));
    }

    private async Task RunPullAsync(PullJob job)
    {
        logger.LogInformation(
            "Background image pull started: {ImageRef} ({Arch}) for template {TemplateId}",
            job.ImageRef, job.Arch, job.TemplateId);

        await EnqueuePublishAsync(job, job.Snapshot());

        var stoppingToken = lifetime.ApplicationStopping;
        var reporter = new DockerPullProgressReporter(job, OnProgressReported);
        try
        {
            await provider.PullImageAsync(job.ImageRef, job.Arch, reporter, stoppingToken);

            if (!string.IsNullOrWhiteSpace(reporter.ErrorMessage))
            {
                throw new InvalidOperationException(reporter.ErrorMessage);
            }

            if (!await provider.IsImageReadyAsync(job.ImageRef, job.Arch, CancellationToken.None))
            {
                throw new InvalidOperationException(
                    $"镜像 '{job.ImageRef}' ({job.Arch}) 拉取完成后仍未就绪。");
            }

            await CompleteJobAsync(job, "镜像拉取完成");
            logger.LogInformation(
                "Background image pull succeeded: {ImageRef} ({Arch}) for template {TemplateId}",
                job.ImageRef, job.Arch, job.TemplateId);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await FailJobAsync(job, "应用正在停止，镜像拉取已取消。");
            logger.LogInformation(
                "Background image pull cancelled because application is stopping: {ImageRef} ({Arch})",
                job.ImageRef, job.Arch);
        }
        catch (Exception ex)
        {
            await FailJobAsync(job, ex.Message);
            logger.LogWarning(ex, "Background image pull failed: {ImageRef} ({Arch})", job.ImageRef, job.Arch);
        }
    }

    private async Task CompleteJobAsync(PullJob job, string message)
    {
        if (job.MarkSucceeded(message, 100))
        {
            await EnqueuePublishAsync(job, job.Snapshot());
        }
    }

    private async Task FailJobAsync(PullJob job, string error)
    {
        if (job.MarkFailed(error))
        {
            await EnqueuePublishAsync(job, job.Snapshot());
        }
    }

    private void OnProgressReported(PullJob job, double progress, string? message)
    {
        var snapshot = job.UpdateProgress(progress, message);
        if (snapshot is not null)
        {
            _ = EnqueuePublishAsync(job, snapshot);
        }
    }

    private Task EnqueuePublishAsync(PullJob job, TemplatePullSnapshot snapshot) =>
        job.EnqueuePublish(() => publisher.TemplatePullProgressAsync(
            snapshot.TemplateId,
            snapshot.Status,
            snapshot.Progress,
            snapshot.Message));

    private async Task<bool> IsImageReadySafeAsync(string imageRef, string arch, CancellationToken ct)
    {
        try
        {
            return await provider.IsImageReadyAsync(imageRef, arch, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to inspect image readiness for {ImageRef} ({Arch})", imageRef, arch);
            return false;
        }
    }

    private sealed class PullJob
    {
        private readonly Lock _lock = new();
        private string _status = StatusPulling;
        private double _progress;
        private string? _message = "准备拉取镜像...";
        private string? _error;
        private double _lastBroadcastProgress;
        private string? _lastBroadcastMessage;
        private long _lastBroadcastMs;
        private Task _publishChain = Task.CompletedTask;

        public PullJob(string templateId, string imageRef, string arch)
        {
            TemplateId = templateId;
            ImageRef = imageRef;
            Arch = arch;
            Completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public string TemplateId { get; }
        public string ImageRef { get; }
        public string Arch { get; }
        public TaskCompletionSource Completion { get; }

        /// <summary>
        /// 按任务串行化 SignalR 广播，确保在途的 pulling 进度不会晚于终态（succeeded/failed）到达客户端。
        /// </summary>
        public Task EnqueuePublish(Func<Task> publish)
        {
            lock (_lock)
            {
                _publishChain = _publishChain.ContinueWith(
                    static (_, state) => ((Func<Task>)state!)(),
                    publish,
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default).Unwrap();
                return _publishChain;
            }
        }

        public TemplatePullSnapshot Snapshot()
        {
            lock (_lock)
            {
                return new TemplatePullSnapshot(
                    TemplateId,
                    ImageRef,
                    Arch,
                    _status,
                    Math.Round(_progress, 1),
                    _message,
                    _error);
            }
        }

        public bool MarkSucceeded(string message, double progress)
        {
            lock (_lock)
            {
                if (_status == StatusSucceeded)
                {
                    return false;
                }

                _status = StatusSucceeded;
                _progress = progress;
                _message = message;
                _error = null;
                Completion.TrySetResult();
                return true;
            }
        }

        public bool MarkFailed(string error)
        {
            lock (_lock)
            {
                if (_status != StatusPulling)
                {
                    return false;
                }

                _status = StatusFailed;
                _message = error;
                _error = error;
                Completion.TrySetResult();
                return true;
            }
        }

        public TemplatePullSnapshot? UpdateProgress(double progress, string? message)
        {
            lock (_lock)
            {
                if (_status != StatusPulling)
                {
                    return null;
                }

                var clamped = Math.Clamp(progress, 0d, 99d);
                if (clamped > _progress)
                {
                    _progress = clamped;
                }

                if (!string.IsNullOrWhiteSpace(message))
                {
                    _message = message;
                }

                var nowMs = Environment.TickCount64;
                var elapsedMs = nowMs - _lastBroadcastMs;
                var progressDelta = Math.Abs(_progress - _lastBroadcastProgress);
                var messageChanged = !string.Equals(_message, _lastBroadcastMessage, StringComparison.Ordinal);
                if (progressDelta < ProgressBroadcastDelta)
                {
                    if (elapsedMs < ProgressBroadcastIntervalMs)
                    {
                        return null;
                    }

                    // 进度未变化且状态文本未变化时不重复广播，避免拉取耗时较长时刷屏。
                    if (!messageChanged && progressDelta < 0.5)
                    {
                        return null;
                    }
                }

                _lastBroadcastMs = nowMs;
                _lastBroadcastProgress = _progress;
                _lastBroadcastMessage = _message;
                return new TemplatePullSnapshot(
                    TemplateId,
                    ImageRef,
                    Arch,
                    _status,
                    Math.Round(_progress, 1),
                    _message,
                    _error);
            }
        }
    }

    /// <summary>
    /// 聚合 Docker 拉取流中各层 Downloading（75%）与 Extracting（25%）进度；无 total 时降级为 0 进度 + 状态文本。
    /// </summary>
    private sealed class DockerPullProgressReporter(PullJob job, Action<PullJob, double, string?> onProgress)
        : IProgress<JSONMessage>
    {
        private const double DownloadWeight = 0.75;
        private const double ExtractWeight = 0.25;

        private sealed class LayerProgress
        {
            public long DownloadCurrent;
            public long DownloadTotal;
            public bool DownloadComplete;
            public long ExtractCurrent;
            public long ExtractTotal;
            public bool PullComplete;
        }

        private readonly Lock _lock = new();
        private readonly Dictionary<string, LayerProgress> _layers = new(StringComparer.Ordinal);
        private string? _errorMessage;

        public string? ErrorMessage
        {
            get
            {
                lock (_lock)
                {
                    return _errorMessage;
                }
            }
        }

        public void Report(JSONMessage value)
        {
            if (value is null)
            {
                return;
            }

            var errorText = value.Error?.Message;
            if (!string.IsNullOrWhiteSpace(errorText))
            {
                lock (_lock)
                {
                    _errorMessage = errorText;
                }

                return;
            }

            var statusText = value.Status?.Trim();
            double progress;
            lock (_lock)
            {
                var layerId = string.IsNullOrWhiteSpace(value.ID) ? "__root__" : value.ID;
                if (!_layers.TryGetValue(layerId, out var layer))
                {
                    layer = new LayerProgress();
                    _layers[layerId] = layer;
                }

                var isExtracting = string.Equals(statusText, "Extracting", StringComparison.OrdinalIgnoreCase);
                var isDownloadDone = !string.IsNullOrEmpty(statusText) &&
                    (statusText.Contains("Download complete", StringComparison.OrdinalIgnoreCase) ||
                     statusText.Contains("Verifying Checksum", StringComparison.OrdinalIgnoreCase));
                var isPullDone = !string.IsNullOrEmpty(statusText) &&
                    (statusText.Contains("Pull complete", StringComparison.OrdinalIgnoreCase) ||
                     statusText.Contains("Already exists", StringComparison.OrdinalIgnoreCase));

                if (value.Progress is { Total: > 0 } detail)
                {
                    var current = Math.Max(detail.Current ?? 0, 0);
                    var layerTotal = detail.Total ?? 0;
                    if (isExtracting)
                    {
                        layer.DownloadComplete = true;
                        layer.ExtractTotal = Math.Max(layer.ExtractTotal, layerTotal);
                        layer.ExtractCurrent = Math.Max(layer.ExtractCurrent, current);
                    }
                    else
                    {
                        layer.DownloadTotal = Math.Max(layer.DownloadTotal, layerTotal);
                        layer.DownloadCurrent = Math.Max(layer.DownloadCurrent, current);
                    }
                }

                if (isDownloadDone)
                {
                    layer.DownloadComplete = true;
                }

                if (isPullDone)
                {
                    layer.DownloadComplete = true;
                    layer.PullComplete = true;
                }

                long totalSize = 0;
                double weightedDone = 0;
                foreach (var item in _layers.Values)
                {
                    var size = Math.Max(item.DownloadTotal, item.ExtractTotal);
                    if (size <= 0)
                    {
                        continue;
                    }

                    double ratio;
                    if (item.PullComplete)
                    {
                        ratio = 1d;
                    }
                    else
                    {
                        var dlRatio = item.DownloadComplete
                            ? 1d
                            : item.DownloadTotal > 0
                                ? Math.Clamp((double)item.DownloadCurrent / item.DownloadTotal, 0d, 1d)
                                : 0d;
                        var exRatio = item.ExtractTotal > 0
                            ? Math.Clamp((double)item.ExtractCurrent / item.ExtractTotal, 0d, 1d)
                            : 0d;
                        ratio = dlRatio * DownloadWeight + exRatio * ExtractWeight;
                    }

                    totalSize += size;
                    weightedDone += size * ratio;
                }

                // PullJob 保持进度单调递增且封顶 99%（校验就绪后置为 100%）；无 total 时降级为 0 + 状态文本。
                progress = totalSize > 0 ? weightedDone * 100d / totalSize : 0;
            }

            onProgress(job, progress, string.IsNullOrWhiteSpace(statusText) ? null : statusText);
        }
    }
}
