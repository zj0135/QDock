using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwA.Arc;
using AwAUI.UI;
using QDock.Desktop.Models;

namespace QDock.Desktop.Services;

public sealed record LogBuffer(IReadOnlyList<string> Lines, bool Truncated, bool Loaded);

public sealed record BoundArtifactInfo(string BuildJobId, string Arch, string FileName, string RelativePath);

/// <summary>
/// 工作区集中状态仓库（AwAUI State&lt;T&gt; 细粒度信号），统一承接后端托管、REST、SignalR 与 Dock 面板联动。
/// 所有对 State&lt;T&gt; 的写操作统一通过 PostToUi 调度回 UI 线程。
/// </summary>
public sealed class WorkspaceStore : IAsyncDisposable
{
    public const int MaxBuildLogLines = 5000;
    public const int MaxSerialLogLines = 3000;
    public const int DefaultLogTail = 2000;

    private readonly BackendHostService _host;
    private readonly QDockApiClient _api;
    private readonly WorkspaceRealtimeClient _realtime = new();
    private readonly Dictionary<string, List<string>> _pendingRealtimeBuildLines = new();
    private readonly Dictionary<string, int> _logLoadSequence = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _hostLogLock = new();
    private readonly List<string> _hostLogs = [];

    private Action<Action>? _uiPost;
    private bool _disposed;
    private bool _initialized;

    public WorkspaceStore(BackendHostService host)
    {
        _host = host;
        _api = new QDockApiClient(host);

        _host.LogLineReceived += OnHostLogLine;
        _realtime.ConnectionStateChanged += s => PostToUi(() => SignalRState.Value = s);
        _realtime.InstanceStatusChanged += ev => PostToUi(() => OnInstanceStatusChanged(ev));
        _realtime.TemplatePullProgress += ev => PostToUi(() => OnTemplatePullProgress(ev));
        _realtime.BuildLogReceived += ev => PostToUi(() => OnBuildLogReceived(ev));
        _realtime.BuildJobStatusChanged += ev => PostToUi(() => OnBuildJobStatusChanged(ev));
        _realtime.SerialLogReceived += ev => PostToUi(() => OnSerialLogReceived(ev));
        _realtime.HostMetricsUpdated += ev => PostToUi(() => OnHostMetricsUpdated(ev));
    }

    public BackendHostService Host => _host;
    public QDockApiClient Api => _api;
    public ToastStore Toasts { get; } = new();

    public string? ExternalApiUrl { get; set; }
    public string? ExplicitToken { get; set; }
    public Action<string, string, bool>? OsNotificationHandler { get; set; }

    // 后端托管与全局连接状态
    public State<BackendHostState> BackendState { get; } = new(BackendHostState.Starting);
    public State<string> BackendStatusText { get; } = new("正在启动本地 QDock.Api 后端服务...");
    public State<string?> BackendError { get; } = new((string?)null);
    public State<IReadOnlyList<string>> BackendLogs { get; } = new([]);
    public State<RealtimeConnectionState> SignalRState { get; } = new(RealtimeConnectionState.Disconnected);
    public State<HealthResponse?> Health { get; } = new((HealthResponse?)null);
    public State<HostMetricsUpdatedEvent?> HostMetrics { get; } = new((HostMetricsUpdatedEvent?)null);
    public State<IReadOnlyList<double>> CpuHistory { get; } = new([]);
    public State<string?> ErrorMessage { get; } = new((string?)null);
    public State<bool> IsRefreshing { get; } = new(false);
    public State<bool> TokenDialogOpen { get; } = new(false);
    public State<string> TokenDialogError { get; } = new(string.Empty);

    // 领域数据（不可变集合替换，符合 AwAUI 响应规则）
    public State<IReadOnlyList<ImageTemplateDto>> Templates { get; } = new([]);
    public State<IReadOnlyList<InstanceDto>> Instances { get; } = new([]);
    public State<IReadOnlyList<BuildJobDto>> BuildJobs { get; } = new([]);
    public State<IReadOnlyList<ArtifactDto>> Artifacts { get; } = new([]);
    public State<int> TotalArtifactCount { get; } = new(0);
    public State<IReadOnlyDictionary<string, TemplateStatusResponse>> TemplateStatuses { get; } =
        new(new Dictionary<string, TemplateStatusResponse>());
    public State<IReadOnlyDictionary<string, TemplatePullProgressEvent>> PullStates { get; } =
        new(new Dictionary<string, TemplatePullProgressEvent>());
    public State<IReadOnlyDictionary<string, bool>> BusyInstanceIds { get; } =
        new(new Dictionary<string, bool>());
    public State<IReadOnlyDictionary<string, bool>> CancellingJobIds { get; } =
        new(new Dictionary<string, bool>());
    public State<IReadOnlyDictionary<string, LogBuffer>> BuildLogBuffers { get; } =
        new(new Dictionary<string, LogBuffer>());
    public State<IReadOnlyDictionary<string, LogBuffer>> SerialLogBuffers { get; } =
        new(new Dictionary<string, LogBuffer>());
    public State<IReadOnlyDictionary<string, IReadOnlyList<ArtifactDto>>> JobArtifactsMap { get; } =
        new(new Dictionary<string, IReadOnlyList<ArtifactDto>>());

    // 当前选中状态
    public State<string?> ActiveInstanceId { get; } = new((string?)null);
    public State<string?> ActiveJobId { get; } = new((string?)null);
    public State<BoundArtifactInfo?> BoundArtifact { get; } = new((BoundArtifactInfo?)null);
    public State<string> ArtifactFilterArch { get; } = new(string.Empty);
    public State<string> ArtifactFilterJobId { get; } = new(string.Empty);

    // 固定双栏面板切换状态（禁用自由拖拽，防止标签丢失）
    public State<string> ActiveLeftPane { get; } = new(PaneInstances);
    public State<string> ActiveRightPane { get; } = new(PaneTerminal);

    // 面板 ID 常量
    public const string PaneInstances = "pane-instances";
    public const string PaneBuilds = "pane-builds";
    public const string PaneArtifacts = "pane-artifacts";
    public const string PaneDesktop = "pane-desktop";
    public const string PaneTerminal = "pane-terminal";
    public const string PaneBuildLog = "pane-build-log";

    public void AttachUiDispatcher(Action<Action> post)
    {
        _uiPost = post;
    }

    public void PostToUi(Action action)
    {
        if (_disposed) return;
        if (_uiPost is { } post)
        {
            post(action);
        }
        else
        {
            action();
        }
    }

    public void EnsureStarted()
    {
        if (_initialized) return;
        _initialized = true;
        _ = StartBackendAndConnectAsync();
    }

    public async Task StartBackendAndConnectAsync()
    {
        PostToUi(() =>
        {
            BackendState.Value = BackendHostState.Starting;
            BackendError.Value = null;
            BackendStatusText.Value = string.IsNullOrWhiteSpace(ExternalApiUrl)
                ? "正在自动拉起本地 QDock.Api 后端..."
                : $"正在连接后端 {ExternalApiUrl}...";
        });

        try
        {
            await _host.StartAsync(ExternalApiUrl, ExplicitToken, _lifetimeCts.Token).ConfigureAwait(false);
            PostToUi(() =>
            {
                BackendState.Value = BackendHostState.Ready;
                BackendStatusText.Value = $"后端已就绪 · {_host.BaseUrl}";
            });

            await RefreshAllAsync().ConfigureAwait(false);

            try
            {
                await _realtime.ConnectAsync(_host.BaseUrl, _host.SessionToken, _lifetimeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                NotifyError("实时通道连接失败", ex.Message);
            }
        }
        catch (OperationCanceledException)
        {
            // 应用正在退出
        }
        catch (QDockApiException ex) when (ex.StatusCode is 401 or 403)
        {
            PostToUi(() =>
            {
                BackendState.Value = BackendHostState.Failed;
                BackendError.Value = ex.Message;
                BackendStatusText.Value = "需要有效的会话 Token";
                RequestTokenPrompt(ex.Message);
            });
        }
        catch (Exception ex)
        {
            PostToUi(() =>
            {
                BackendState.Value = BackendHostState.Failed;
                BackendError.Value = ex.Message;
                BackendStatusText.Value = "后端启动失败";
            });
        }
    }

    public void RequestTokenPrompt(string? reason = null)
    {
        PostToUi(() =>
        {
            TokenDialogError.Value = reason ?? string.Empty;
            TokenDialogOpen.Value = true;
        });
    }

    public async Task SubmitTokenAsync(string token)
    {
        var trimmed = token?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            PostToUi(() => TokenDialogError.Value = "请输入有效的 QDock 会话 Token");
            return;
        }

        ExplicitToken = trimmed;
        _api.UpdateExternalToken(trimmed);
        PostToUi(() =>
        {
            TokenDialogOpen.Value = false;
            TokenDialogError.Value = string.Empty;
        });

        if (BackendState.Peek() == BackendHostState.Ready)
        {
            await RefreshAllAsync().ConfigureAwait(false);
            try
            {
                await _realtime.ConnectAsync(_host.BaseUrl, _host.SessionToken, _lifetimeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                NotifyError("实时通道重连失败", ex.Message);
            }
        }
        else
        {
            await StartBackendAndConnectAsync().ConfigureAwait(false);
        }
    }

    public void ActivatePane(string paneId)
    {
        PostToUi(() =>
        {
            if (paneId is PaneInstances or PaneBuilds or PaneArtifacts)
            {
                ActiveLeftPane.Value = paneId;
            }
            else if (paneId is PaneTerminal or PaneDesktop or PaneBuildLog)
            {
                ActiveRightPane.Value = paneId;
            }
        });
    }

    public async Task RefreshAllAsync()
    {
        if (BackendState.Peek() != BackendHostState.Ready) return;
        PostToUi(() =>
        {
            IsRefreshing.Value = true;
            ErrorMessage.Value = null;
        });

        try
        {
            var arch = ArtifactFilterArch.Peek().Trim();
            var jobId = ArtifactFilterJobId.Peek().Trim();

            // /api/health 在 Docker 未启动时会等待管道超时，单独异步更新避免阻塞模板/实例/任务加载
            _ = RefreshHealthAsync();

            var tplsTask = _api.GetTemplatesAsync(null, _lifetimeCts.Token);
            var instsTask = _api.GetInstancesAsync(_lifetimeCts.Token);
            var jobsTask = _api.GetBuildsAsync(_lifetimeCts.Token);
            var artsTask = _api.GetArtifactsAsync(
                string.IsNullOrEmpty(arch) ? null : arch,
                string.IsNullOrEmpty(jobId) ? null : jobId,
                _lifetimeCts.Token);

            await Task.WhenAll(tplsTask, instsTask, jobsTask, artsTask).ConfigureAwait(false);

            var tpls = await tplsTask;
            var insts = await instsTask;
            var jobs = await jobsTask;
            var arts = await artsTask;

            PostToUi(() => Reactive.Batch(() =>
            {
                Templates.Value = tpls;
                Instances.Value = insts;
                BuildJobs.Value = jobs;
                Artifacts.Value = arts;
                if (string.IsNullOrEmpty(arch) && string.IsNullOrEmpty(jobId))
                {
                    TotalArtifactCount.Value = arts.Count;
                }
                if (ActiveInstanceId.Peek() is { } activeId && !insts.Any(i => i.Id == activeId))
                {
                    ActiveInstanceId.Value = null;
                }
            }));
        }
        catch (QDockApiException ex) when (ex.StatusCode is 401 or 403)
        {
            PostToUi(() => ErrorMessage.Value = ex.Message);
            RequestTokenPrompt(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PostToUi(() => ErrorMessage.Value = ex.Message);
        }
        finally
        {
            PostToUi(() => IsRefreshing.Value = false);
        }
    }

    private async Task RefreshHealthAsync()
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            var health = await _api.GetHealthAsync(cts.Token).ConfigureAwait(false);
            PostToUi(() => Health.Value = health);
        }
        catch (OperationCanceledException) when (!_lifetimeCts.IsCancellationRequested)
        {
            PostToUi(() => Health.Value = new HealthResponse(
                "degraded",
                string.Empty,
                null,
                new DockerHealthInfo(false, "auto", null, null, null, null, "Docker 响应超时")));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PostToUi(() => Health.Value = new HealthResponse(
                "degraded",
                string.Empty,
                null,
                new DockerHealthInfo(false, "auto", null, null, null, null, ex.Message)));
        }
    }

    public async Task RefreshInstancesAsync()
    {
        try
        {
            var insts = await _api.GetInstancesAsync(_lifetimeCts.Token).ConfigureAwait(false);
            PostToUi(() => Reactive.Batch(() =>
            {
                Instances.Value = insts;
                if (ActiveInstanceId.Peek() is { } activeId && !insts.Any(i => i.Id == activeId))
                {
                    ActiveInstanceId.Value = null;
                }
            }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NotifyError("刷新实例列表失败", ex.Message);
        }
    }

    public async Task RefreshBuildJobsAsync()
    {
        try
        {
            var jobs = await _api.GetBuildsAsync(_lifetimeCts.Token).ConfigureAwait(false);
            PostToUi(() => BuildJobs.Value = jobs);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NotifyError("刷新构建任务失败", ex.Message);
        }
    }

    public async Task RefreshArtifactsAsync()
    {
        try
        {
            var arch = ArtifactFilterArch.Peek().Trim();
            var jobId = ArtifactFilterJobId.Peek().Trim();
            var list = await _api.GetArtifactsAsync(
                string.IsNullOrEmpty(arch) ? null : arch,
                string.IsNullOrEmpty(jobId) ? null : jobId,
                _lifetimeCts.Token).ConfigureAwait(false);
            PostToUi(() => Reactive.Batch(() =>
            {
                Artifacts.Value = list;
                if (string.IsNullOrEmpty(arch) && string.IsNullOrEmpty(jobId))
                {
                    TotalArtifactCount.Value = list.Count;
                }
            }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NotifyError("刷新产物台账失败", ex.Message);
        }
    }

    public async Task RefreshTemplateStatusAsync(string templateId)
    {
        try
        {
            var status = await _api.GetTemplateStatusAsync(templateId, _lifetimeCts.Token).ConfigureAwait(false);
            PostToUi(() =>
            {
                var next = new Dictionary<string, TemplateStatusResponse>(TemplateStatuses.Peek())
                {
                    [templateId] = status
                };
                TemplateStatuses.Value = next;

                if (!string.IsNullOrEmpty(status.PullStatus) && status.PullStatus != "idle")
                {
                    var nextPull = new Dictionary<string, TemplatePullProgressEvent>(PullStates.Peek())
                    {
                        [templateId] = new TemplatePullProgressEvent(
                            templateId,
                            status.PullStatus,
                            status.PullProgress ?? 0,
                            status.PullError ?? status.PullMessage)
                    };
                    PullStates.Value = nextPull;
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PostToUi(() =>
            {
                var next = new Dictionary<string, TemplateStatusResponse>(TemplateStatuses.Peek())
                {
                    [templateId] = new TemplateStatusResponse(templateId, RuntimeMode.UserModeBuild, "", false, null, ex.Message, null, null, null, null)
                };
                TemplateStatuses.Value = next;
            });
        }
    }

    public void UpsertInstance(InstanceDto instance)
    {
        PostToUi(() =>
        {
            var list = Instances.Peek();
            var idx = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Id == instance.Id) { idx = i; break; }
            }
            if (idx >= 0)
            {
                var next = list.ToList();
                next[idx] = instance;
                Instances.Value = next;
            }
            else
            {
                Instances.Value = [instance, .. list];
            }
        });
    }

    public void UpsertBuildJob(BuildJobDto job)
    {
        PostToUi(() =>
        {
            var list = BuildJobs.Peek();
            var idx = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Id == job.Id) { idx = i; break; }
            }
            if (idx >= 0)
            {
                var next = list.ToList();
                next[idx] = job;
                BuildJobs.Value = next;
            }
            else
            {
                BuildJobs.Value = [job, .. list];
            }

            if (job.Artifacts is { } arts)
            {
                var nextMap = new Dictionary<string, IReadOnlyList<ArtifactDto>>(JobArtifactsMap.Peek())
                {
                    [job.Id] = arts
                };
                JobArtifactsMap.Value = nextMap;
            }
        });
    }

    public void SetInstanceBusy(string instanceId, bool busy)
    {
        PostToUi(() =>
        {
            var next = new Dictionary<string, bool>(BusyInstanceIds.Peek());
            if (busy) next[instanceId] = true;
            else next.Remove(instanceId);
            BusyInstanceIds.Value = next;
        });
    }

    public void SetJobCancelling(string jobId, bool cancelling)
    {
        PostToUi(() =>
        {
            var next = new Dictionary<string, bool>(CancellingJobIds.Peek());
            if (cancelling) next[jobId] = true;
            else next.Remove(jobId);
            CancellingJobIds.Value = next;
        });
    }

    public void SelectInstance(string instanceId)
    {
        var inst = Instances.Peek().FirstOrDefault(i => i.Id == instanceId);
        ActiveInstanceId.Value = instanceId;
        if (inst?.Mode == RuntimeMode.SystemModeDesktop)
        {
            ActivatePane(PaneDesktop);
        }
        else
        {
            ActivatePane(PaneTerminal);
        }
    }

    public async Task OpenBuildJobLogAsync(string jobId)
    {
        ActiveJobId.Value = jobId;
        ActivatePane(PaneBuildLog);
        await LoadBuildLogsAsync(jobId).ConfigureAwait(false);
    }

    public async Task LoadBuildLogsAsync(string jobId)
    {
        int seq;
        lock (_logLoadSequence)
        {
            seq = _logLoadSequence.TryGetValue(jobId, out var prev) ? prev + 1 : 1;
            _logLoadSequence[jobId] = seq;
            _pendingRealtimeBuildLines[jobId] = [];
        }

        try
        {
            var resp = await _api.GetBuildLogsAsync(jobId, DefaultLogTail, _lifetimeCts.Token).ConfigureAwait(false);
            if (_disposed) return;

            List<string> realtime;
            lock (_logLoadSequence)
            {
                if (_logLoadSequence.TryGetValue(jobId, out var latest) && latest != seq) return;
                realtime = _pendingRealtimeBuildLines.TryGetValue(jobId, out var pending) ? pending : [];
                _pendingRealtimeBuildLines.Remove(jobId);
            }

            var (lines, trimmed) = MergeLines(resp.Lines, realtime, MaxBuildLogLines);
            PostToUi(() =>
            {
                var next = new Dictionary<string, LogBuffer>(BuildLogBuffers.Peek())
                {
                    [jobId] = new LogBuffer(lines, resp.Truncated || trimmed, true)
                };
                BuildLogBuffers.Value = next;
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NotifyError($"加载构建日志失败 ({jobId})", ex.Message);
        }
    }

    public void ClearBuildLogBuffer(string jobId)
    {
        var next = new Dictionary<string, LogBuffer>(BuildLogBuffers.Peek())
        {
            [jobId] = new LogBuffer([], false, true)
        };
        BuildLogBuffers.Value = next;
    }

    public void NotifyInfo(string title, string? detail = null) =>
        PostToUi(() => Toasts.Show(title, detail, ToastTone.Info));

    public void NotifySuccess(string title, string? detail = null) =>
        PostToUi(() => Toasts.Show(title, detail, ToastTone.Success));

    public void NotifyWarning(string title, string? detail = null) =>
        PostToUi(() => Toasts.Show(title, detail, ToastTone.Warning));

    public void NotifyError(string title, string? detail = null) =>
        PostToUi(() => Toasts.Show(title, detail, ToastTone.Danger));

    private void OnHostLogLine(string line)
    {
        IReadOnlyList<string> snapshot;
        lock (_hostLogLock)
        {
            _hostLogs.Add(line);
            if (_hostLogs.Count > 60)
            {
                _hostLogs.RemoveRange(0, _hostLogs.Count - 60);
            }
            snapshot = [.. _hostLogs];
        }
        PostToUi(() => BackendLogs.Value = snapshot);
    }

    private void OnInstanceStatusChanged(InstanceStatusChangedEvent ev)
    {
        var list = Instances.Peek();
        var found = false;
        var next = list.ToList();
        for (int i = 0; i < next.Count; i++)
        {
            if (next[i].Id == ev.InstanceId)
            {
                next[i] = next[i] with
                {
                    Status = ev.Status,
                    LastError = ev.Status == InstanceStatus.Error ? (ev.Message ?? next[i].LastError) : next[i].LastError
                };
                found = true;
                break;
            }
        }
        if (found)
        {
            Instances.Value = next;
        }
        else
        {
            _ = RefreshInstancesAsync();
        }

        if (ev.Status == InstanceStatus.Running)
        {
            NotifySuccess("实例已就绪", ev.Message ?? ev.InstanceId);
            OsNotificationHandler?.Invoke("QDock · 实例已就绪", ev.Message ?? ev.InstanceId, false);
        }
        else if (ev.Status == InstanceStatus.Error)
        {
            NotifyError("实例运行异常", ev.Message ?? ev.InstanceId);
            OsNotificationHandler?.Invoke("QDock · 实例运行异常", ev.Message ?? ev.InstanceId, true);
        }
    }

    private void OnTemplatePullProgress(TemplatePullProgressEvent ev)
    {
        var next = new Dictionary<string, TemplatePullProgressEvent>(PullStates.Peek())
        {
            [ev.TemplateId] = ev
        };
        PullStates.Value = next;

        if (ev.Status is "succeeded" or "failed")
        {
            _ = RefreshTemplateStatusAsync(ev.TemplateId);
            if (ev.Status == "succeeded")
            {
                NotifySuccess("镜像拉取完成", ev.TemplateId);
                OsNotificationHandler?.Invoke("QDock · 镜像拉取完成", ev.TemplateId, false);
            }
            else
            {
                NotifyError("镜像拉取失败", ev.Message ?? ev.TemplateId);
                OsNotificationHandler?.Invoke("QDock · 镜像拉取失败", ev.Message ?? ev.TemplateId, true);
            }
        }
    }

    private void OnBuildLogReceived(BuildLogReceivedEvent ev)
    {
        lock (_logLoadSequence)
        {
            if (_pendingRealtimeBuildLines.TryGetValue(ev.JobId, out var pending))
            {
                pending.Add(ev.Line);
            }
        }

        var map = BuildLogBuffers.Peek();
        var current = map.TryGetValue(ev.JobId, out var buf) ? buf : new LogBuffer([], false, false);
        var list = new List<string>(current.Lines.Count + 1);
        list.AddRange(current.Lines);
        list.Add(ev.Line);
        var trimmed = current.Truncated;
        if (list.Count > MaxBuildLogLines)
        {
            list.RemoveRange(0, list.Count - MaxBuildLogLines);
            trimmed = true;
        }

        var next = new Dictionary<string, LogBuffer>(map)
        {
            [ev.JobId] = new LogBuffer(list, trimmed, current.Loaded)
        };
        BuildLogBuffers.Value = next;
    }

    private void OnBuildJobStatusChanged(BuildJobStatusChangedEvent ev)
    {
        var list = BuildJobs.Peek().ToList();
        var found = false;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Id == ev.JobId)
            {
                list[i] = list[i] with
                {
                    Status = ev.Status,
                    ExitCode = ev.ExitCode ?? list[i].ExitCode,
                    ArtifactCount = ev.ArtifactCount,
                    FinishedAt = StatusDisplay.IsActive(ev.Status) ? list[i].FinishedAt : DateTimeOffset.UtcNow
                };
                found = true;
                break;
            }
        }

        if (found) BuildJobs.Value = list;
        else _ = RefreshBuildJobsAsync();

        if (ev.Status == BuildJobStatus.Succeeded)
        {
            NotifySuccess($"构建成功 ({ev.JobId})", $"产出 {ev.ArtifactCount} 个产物");
            OsNotificationHandler?.Invoke($"QDock · 构建成功 ({ev.JobId})", $"产出 {ev.ArtifactCount} 个产物", false);
            _ = RefreshArtifactsAsync();
            _ = RefreshBuildJobDetailAsync(ev.JobId);
        }
        else if (ev.Status == BuildJobStatus.Failed)
        {
            NotifyError($"构建失败 ({ev.JobId})", ev.Message ?? $"退出码 {ev.ExitCode}");
            OsNotificationHandler?.Invoke($"QDock · 构建失败 ({ev.JobId})", ev.Message ?? $"退出码 {ev.ExitCode}", true);
        }
    }

    private async Task RefreshBuildJobDetailAsync(string jobId)
    {
        try
        {
            var detail = await _api.GetBuildAsync(jobId, _lifetimeCts.Token).ConfigureAwait(false);
            UpsertBuildJob(detail);
        }
        catch
        {
            // 忽略瞬时详情拉取失败
        }
    }

    private void OnSerialLogReceived(SerialLogReceivedEvent ev)
    {
        var map = SerialLogBuffers.Peek();
        var current = map.TryGetValue(ev.InstanceId, out var buf) ? buf : new LogBuffer([], false, true);
        var list = new List<string>(current.Lines.Count + 1);
        list.AddRange(current.Lines);
        list.Add(ev.Line);
        var trimmed = current.Truncated;
        if (list.Count > MaxSerialLogLines)
        {
            list.RemoveRange(0, list.Count - MaxSerialLogLines);
            trimmed = true;
        }
        var next = new Dictionary<string, LogBuffer>(map)
        {
            [ev.InstanceId] = new LogBuffer(list, trimmed, true)
        };
        SerialLogBuffers.Value = next;
    }

    private void OnHostMetricsUpdated(HostMetricsUpdatedEvent ev)
    {
        HostMetrics.Value = ev;
        var cpu = Math.Clamp(ev.CpuUsage, 0, 100);
        var hist = CpuHistory.Peek();
        var next = hist.Count >= 30 ? hist.Skip(hist.Count - 29).Append(cpu).ToList() : [.. hist, cpu];
        CpuHistory.Value = next;
    }

    public static (List<string> Lines, bool Trimmed) MergeLines(IReadOnlyList<string> history, IReadOnlyList<string> realtime, int maxLines)
    {
        var combined = new List<string>(history.Count + realtime.Count);
        combined.AddRange(history);

        if (realtime.Count > 0)
        {
            int overlap = 0;
            int maxOverlap = Math.Min(history.Count, realtime.Count);
            for (int k = maxOverlap; k >= 1; k--)
            {
                bool match = true;
                for (int i = 0; i < k; i++)
                {
                    if (history[history.Count - k + i] != realtime[i])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) { overlap = k; break; }
            }
            for (int i = overlap; i < realtime.Count; i++)
            {
                combined.Add(realtime[i]);
            }
        }

        if (combined.Count > maxLines)
        {
            combined.RemoveRange(0, combined.Count - maxLines);
            return (combined, true);
        }
        return (combined, false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _host.LogLineReceived -= OnHostLogLine;
        await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        await _realtime.DisposeAsync().ConfigureAwait(false);
        _api.Dispose();
        await _host.DisposeAsync().ConfigureAwait(false);
        _lifetimeCts.Dispose();
    }
}
