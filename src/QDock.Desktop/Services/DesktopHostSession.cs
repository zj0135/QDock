using System;
using System.Text.Json;
using AwAUI.UI;
using AwAUI.WebView;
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
/// 长生命周期 VNC WebView 宿主控制器（仅承载极简离线 noVNC 页面）。
/// 使用 window.awaui 双向消息桥接连接、viewOnly 切换、Ctrl+Alt+Del 与状态回传。
/// </summary>
public sealed class DesktopHostSession : IDisposable
{
    private readonly WorkspaceStore _store;
    private bool _pageReady;
    private string? _pendingConnectInstanceId;
    private bool _pendingViewOnly = true;
    private string? _connectedInstanceId;
    private bool _disposed;

    public DesktopHostSession(WorkspaceStore store)
    {
        _store = store;

        var opts = new WebViewCreationOptions
        {
#if DEBUG
            EnableDevTools = true,
#endif
            AutoplayPolicy = WebViewAutoplayPolicy.AllowAll,
            // DockLayout 切换标签页会卸载/重建面板视图，KeepAlive 保留 WebView2 实例避免反复销毁并断开 VNC。
            DetachPolicy = WebViewDetachPolicy.KeepAlive
        };
        opts.CustomSchemes.Add(new CustomSchemeRegistration("app"));
        foreach (var origin in store.Host.AllowedWebViewOrigins)
        {
            opts.AllowedMessageOrigins.Add(origin);
        }

        Controller = new WebViewController(opts);
        Controller.WebMessageReceived += OnWebMessageReceived;
        Controller.StateChanged += e =>
        {
            if (e.CurrentState is WebViewState.Unattached or WebViewState.Failed or WebViewState.Disposed)
            {
                _pageReady = false;
            }
        };
        Controller.NavigationCompleted += e =>
        {
            if (!e.IsSuccess)
            {
                _store.PostToUi(() =>
                {
                    ConnState.Value = DesktopConnState.Error;
                    ConnError.Value = $"noVNC 页面加载失败：{e.ErrorMessage}";
                });
            }
        };
        // 由长生命周期宿主统一导航一次，避免面板重挂载时 <WebView Source=...> 重复刷新页面断开 VNC。
        Controller.Navigate(NoVncResourceHandler.IndexUri);
    }

    public WebViewController Controller { get; }
    public State<DesktopConnState> ConnState { get; } = new(DesktopConnState.Idle);
    public State<string?> ConnError { get; } = new((string?)null);
    public State<string> DesktopName { get; } = new(string.Empty);
    public State<string> DetectedOrigin { get; } = new(string.Empty);

    public void EnsureConnected(InstanceDto instance)
    {
        var canConnect = instance.Status is InstanceStatus.Starting or InstanceStatus.Running;
        if (!canConnect)
        {
            if (_connectedInstanceId is not null)
            {
                Disconnect();
            }
            return;
        }

        var viewOnly = instance.Status != InstanceStatus.Running;
        if (_connectedInstanceId == instance.Id && ConnState.Peek() is DesktopConnState.Connected or DesktopConnState.Connecting)
        {
            SetViewOnly(viewOnly);
            return;
        }

        Connect(instance.Id, viewOnly);
    }

    public void Connect(string instanceId, bool viewOnly)
    {
        _connectedInstanceId = instanceId;
        _pendingConnectInstanceId = instanceId;
        _pendingViewOnly = viewOnly;

        if (!_pageReady)
        {
            _store.PostToUi(() =>
            {
                ConnState.Value = DesktopConnState.Connecting;
                ConnError.Value = null;
            });
            return;
        }

        var wsUrl = _store.Api.BuildVncWsUri(instanceId).ToString();
        PostCommand(new { type = "connect", url = wsUrl, viewOnly });
    }

    public void Disconnect()
    {
        _connectedInstanceId = null;
        _pendingConnectInstanceId = null;
        if (_pageReady)
        {
            PostCommand(new { type = "disconnect" });
        }
        _store.PostToUi(() =>
        {
            ConnState.Value = DesktopConnState.Disconnected;
            DesktopName.Value = string.Empty;
        });
    }

    public void SetViewOnly(bool viewOnly)
    {
        _pendingViewOnly = viewOnly;
        if (_pageReady)
        {
            PostCommand(new { type = "setViewOnly", viewOnly });
        }
    }

    public void SendCtrlAltDel() => PostCommand(new { type = "ctrlAltDel" });
    public void FocusDesktop() => PostCommand(new { type = "focus" });
    public void Rescale() => PostCommand(new { type = "rescale" });

    private void PostCommand(object payload)
    {
        if (_disposed) return;
        var json = JsonSerializer.Serialize(payload);
        _store.PostToUi(() => Controller.PostWebMessage(json));
    }

    private void OnWebMessageReceived(WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.Message);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();

            switch (type)
            {
                case "ready":
                    _pageReady = true;
                    _store.PostToUi(() => DetectedOrigin.Value = e.SourceOrigin);
                    if (_pendingConnectInstanceId is { } instId)
                    {
                        Connect(instId, _pendingViewOnly);
                    }
                    break;

                case "state":
                    var stateStr = root.TryGetProperty("state", out var s) ? s.GetString() : null;
                    var errStr = root.TryGetProperty("error", out var er) ? er.GetString() : null;
                    _store.PostToUi(() =>
                    {
                        ConnState.Value = stateStr switch
                        {
                            "connecting" => DesktopConnState.Connecting,
                            "connected" => DesktopConnState.Connected,
                            "error" => DesktopConnState.Error,
                            "disconnected" => DesktopConnState.Disconnected,
                            _ => DesktopConnState.Idle
                        };
                        ConnError.Value = string.IsNullOrEmpty(errStr) ? null : errStr;
                    });
                    break;

                case "desktopName":
                    var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    _store.PostToUi(() => DesktopName.Value = name);
                    break;
            }
        }
        catch (JsonException)
        {
            // 忽略非 JSON 消息
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Controller.WebMessageReceived -= OnWebMessageReceived;
        Controller.Dispose();
    }
}
