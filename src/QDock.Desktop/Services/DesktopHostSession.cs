using System;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.UI;
using QDock.Desktop.Models;

namespace QDock.Desktop.Services;

public enum DesktopConnState
{
    Idle = 0,
    Connecting = 1,
    Connected = 2,
    Disconnected = 3,
    Error = 4
}

/// <summary>
/// 长生命周期纯 C# VNC/RFB 会话控制器（由 App 持有，固定双栏切换标签页不断开、不丢失帧缓冲）。
/// </summary>
public sealed class DesktopHostSession : IDisposable
{
    private const int MaxStartingRetries = 12;

    private readonly WorkspaceStore _store;
    private readonly object _sessionLock = new();

    private RfbClient? _client;
    private CancellationTokenSource? _sessionCts;
    private Task? _runTask;
    private string? _connectedInstanceId;
    private InstanceStatus? _lastInstanceStatus;
    private volatile bool _viewOnly = true;
    private int _paintScheduled;
    private bool _disposed;

    public DesktopHostSession(WorkspaceStore store)
    {
        _store = store;
    }

    public State<DesktopConnState> ConnState { get; } = new(DesktopConnState.Idle);
    public State<string?> ConnError { get; } = new((string?)null);
    public State<string> DesktopName { get; } = new(string.Empty);

    public bool IsViewOnly => _viewOnly;

    public RfbClient? Client
    {
        get { lock (_sessionLock) return _client; }
    }

    public event Action? FrameUpdated;
    public event Action? FocusRequested;

    public void EnsureConnected(InstanceDto instance)
    {
        if (_disposed) return;

        var canConnect = instance.Status is InstanceStatus.Starting or InstanceStatus.Running;
        if (!canConnect)
        {
            _lastInstanceStatus = instance.Status;
            if (_connectedInstanceId is not null)
            {
                Disconnect();
            }
            return;
        }

        var viewOnly = instance.Status != InstanceStatus.Running;
        var transitionedToRunning = _lastInstanceStatus == InstanceStatus.Starting && instance.Status == InstanceStatus.Running;
        _lastInstanceStatus = instance.Status;

        if (_connectedInstanceId == instance.Id)
        {
            SetViewOnly(viewOnly);
            var state = ConnState.Peek();
            // Starting 阶段重试耗尽后若实例进入 Running，自动发起一次全新连接；
            // Running 阶段异常断开后不再自动死循环重连，等待用户点击「重连桌面」。
            if (state is DesktopConnState.Connected or DesktopConnState.Connecting)
            {
                return;
            }
            if (!transitionedToRunning)
            {
                return;
            }
        }

        Connect(instance.Id, viewOnly);
    }

    public void Connect(string instanceId, bool viewOnly)
    {
        if (_disposed) return;

        CancelAndDisposeSession(releaseInput: true);

        var cts = new CancellationTokenSource();
        var client = new RfbClient();
        client.DesktopNameChanged += name =>
        {
            _store.PostToUi(() =>
            {
                if (IsCurrentClient(client))
                {
                    DesktopName.Value = name;
                }
            });
        };
        client.Connected += () =>
        {
            _store.PostToUi(() =>
            {
                if (!IsCurrentClient(client)) return;
                ConnState.Value = DesktopConnState.Connected;
                ConnError.Value = null;
            });
        };
        client.FrameUpdated += ScheduleFrameUpdated;

        lock (_sessionLock)
        {
            _connectedInstanceId = instanceId;
            _viewOnly = viewOnly;
            _sessionCts = cts;
            _client = client;
        }

        _store.PostToUi(() =>
        {
            ConnState.Value = DesktopConnState.Connecting;
            ConnError.Value = null;
            DesktopName.Value = string.Empty;
        });

        var runTask = RunSessionLoopAsync(instanceId, client, cts);
        lock (_sessionLock)
        {
            if (ReferenceEquals(_client, client))
            {
                _runTask = runTask;
            }
        }
    }

    public void Disconnect()
    {
        CancelAndDisposeSession(releaseInput: true);
        lock (_sessionLock)
        {
            _connectedInstanceId = null;
        }

        _store.PostToUi(() =>
        {
            ConnState.Value = DesktopConnState.Disconnected;
            ConnError.Value = null;
            DesktopName.Value = string.Empty;
        });
        ScheduleFrameUpdated();
    }

    public void SetViewOnly(bool viewOnly)
    {
        var changedToViewOnly = !_viewOnly && viewOnly;
        _viewOnly = viewOnly;
        if (changedToViewOnly)
        {
            ReleaseAllInput();
        }
    }

    public void SendCtrlAltDel()
    {
        if (_disposed || _viewOnly) return;
        Client?.SendCtrlAltDel();
    }

    public void FocusDesktop() => FocusRequested?.Invoke();

    public void ReleaseAllInput() => Client?.ReleaseAllInput();

    public void SendPointerEvent(int x, int y, byte buttonMask)
    {
        if (_disposed || _viewOnly) return;
        Client?.SendPointerEvent(x, y, buttonMask);
    }

    public void SendWheelEvent(int x, int y, byte wheelMask)
    {
        if (_disposed || _viewOnly) return;
        Client?.SendWheelEvent(x, y, wheelMask);
    }

    public void SendKeyEvent(PhysicalKey physicalKey, string key, KeyModifiers modifiers, bool isDown)
    {
        if (_disposed || _viewOnly) return;
        Client?.SendKeyEvent(physicalKey, key, modifiers, isDown);
    }

    private async Task RunSessionLoopAsync(string instanceId, RfbClient client, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var attempt = 0;

        while (!ct.IsCancellationRequested && IsCurrentClient(client))
        {
            try
            {
                var wsUri = _store.Api.BuildVncWsUri(instanceId);
                await client.RunAsync(wsUri, ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested || !IsCurrentClient(client))
                {
                    return;
                }

                // 服务端正常关闭流
                if (_viewOnly && attempt < MaxStartingRetries)
                {
                    attempt++;
                    var delay = ComputeRetryDelay(attempt);
                    _store.PostToUi(() =>
                    {
                        if (!IsCurrentClient(client)) return;
                        ConnState.Value = DesktopConnState.Connecting;
                        ConnError.Value = $"等待桌面就绪，正在自动重试（{attempt}/{MaxStartingRetries}）...";
                    });
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    continue;
                }

                _store.PostToUi(() =>
                {
                    if (!IsCurrentClient(client)) return;
                    ConnState.Value = DesktopConnState.Error;
                    ConnError.Value = "桌面连接已断开，请点击「重连桌面」重新连接。";
                });
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (RfbProtocolException ex) when (ex.IsFatal)
            {
                _store.PostToUi(() =>
                {
                    if (!IsCurrentClient(client)) return;
                    ConnState.Value = DesktopConnState.Error;
                    ConnError.Value = ex.Message;
                });
                return;
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or RfbProtocolException or TimeoutException)
            {
                if (ct.IsCancellationRequested || !IsCurrentClient(client))
                {
                    return;
                }

                // 仅在 Starting（viewOnly）引导阶段对瞬时端口未就绪做有限次自动重试
                if (_viewOnly && attempt < MaxStartingRetries)
                {
                    attempt++;
                    var delay = ComputeRetryDelay(attempt);
                    var msg = FormatErrorMessage(ex);
                    _store.PostToUi(() =>
                    {
                        if (!IsCurrentClient(client)) return;
                        ConnState.Value = DesktopConnState.Connecting;
                        ConnError.Value = $"正在等待 VNC 端口就绪（重试 {attempt}/{MaxStartingRetries}）：{msg}";
                    });
                    try
                    {
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    continue;
                }

                var errorMsg = FormatErrorMessage(ex);
                _store.PostToUi(() =>
                {
                    if (!IsCurrentClient(client)) return;
                    ConnState.Value = DesktopConnState.Error;
                    ConnError.Value = errorMsg;
                });
                return;
            }
            catch (Exception ex)
            {
                if (!IsCurrentClient(client)) return;
                var errorMsg = FormatErrorMessage(ex);
                _store.PostToUi(() =>
                {
                    if (!IsCurrentClient(client)) return;
                    ConnState.Value = DesktopConnState.Error;
                    ConnError.Value = errorMsg;
                });
                return;
            }
        }
    }

    private void ScheduleFrameUpdated()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _paintScheduled, 1) != 0) return;

        _store.PostToUi(() =>
        {
            Interlocked.Exchange(ref _paintScheduled, 0);
            if (!_disposed)
            {
                FrameUpdated?.Invoke();
            }
        });
    }

    private void CancelAndDisposeSession(bool releaseInput)
    {
        RfbClient? oldClient;
        CancellationTokenSource? oldCts;
        Task? oldTask;
        lock (_sessionLock)
        {
            oldClient = _client;
            oldCts = _sessionCts;
            oldTask = _runTask;
            _client = null;
            _sessionCts = null;
            _runTask = null;
        }

        if (releaseInput && oldClient is not null)
        {
            oldClient.ReleaseAllInput();
        }
        if (oldCts is not null)
        {
            oldCts.Cancel();
            oldCts.Dispose();
        }
        if (oldClient is not null)
        {
            oldClient.FrameUpdated -= ScheduleFrameUpdated;
            if (oldTask is { IsCompleted: false })
            {
                _ = oldTask.ContinueWith(
                    _ => oldClient.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                oldClient.Dispose();
            }
        }
    }

    private bool IsCurrentClient(RfbClient client)
    {
        lock (_sessionLock)
        {
            return ReferenceEquals(_client, client);
        }
    }

    private static TimeSpan ComputeRetryDelay(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(3000, 1000 + attempt * 500));

    private static string FormatErrorMessage(Exception ex) => ex switch
    {
        EndOfStreamException => "桌面连接已断开，请点击「重连桌面」重新连接。",
        RfbProtocolException => ex.Message,
        WebSocketException wsEx => $"VNC WebSocket 连接失败：{wsEx.Message}",
        _ => $"VNC 连接异常：{ex.Message}"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAndDisposeSession(releaseInput: true);
        lock (_sessionLock)
        {
            _connectedInstanceId = null;
        }
    }
}
