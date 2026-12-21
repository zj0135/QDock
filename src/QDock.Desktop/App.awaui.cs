using System;
using System.Threading.Tasks;
using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using QDock.Desktop.Models;
using QDock.Desktop.Services;

namespace QDock.Desktop;

public sealed partial class App : Component
{
    private const double MinSidebarWidth = 360;
    private const double MaxSidebarWidth = 560;

    private TerminalSession _terminalSession = null!;
    private DesktopHostSession _desktopSession = null!;
    private TrayIcon? _trayIcon;
    private bool _notificationPermissionRequested;
    private bool _resizingSidebar;
    private double _dragStartX;
    private double _dragStartWidth;

    private readonly State<bool> _isDark = new(true);
    private readonly State<string> _tokenInput = new(string.Empty);
    private readonly State<double> _sidebarWidth = new(380);
    private readonly State<bool> _isMaximized = new(false);
    private readonly State<Thickness> _titleBarInsets = new(Thickness.Zero);

    public required WorkspaceStore Store { get; set; }

    private double SidebarWidth
    {
        get => _sidebarWidth.Value;
        set => _sidebarWidth.Value = Math.Clamp(value, MinSidebarWidth, MaxSidebarWidth);
    }

    protected override void OnMount()
    {
        if (Root is { } root)
        {
            ArcTheme.Attach(root);
            ArcTheme.Apply(t => t.Dark(true).Accent(ArcAccentPreset.Blue).Compact());

            Store.AttachUiDispatcher(action =>
            {
                var dispatcher = root.Host?.Dispatcher;
                if (dispatcher is null || dispatcher.CheckAccess()) action();
                else dispatcher.Post(action);
            });
        }

        if (HostWindow is { } win)
        {
            win.Theme = _isDark.Value ? WindowTheme.Dark : WindowTheme.Light;
            _isMaximized.Value = win.IsMaximized;
            _titleBarInsets.Value = win.TitleBarInsets;
            win.StateChanged += OnWindowStateChanged;
            win.TitleBarInsetsChanged += OnTitleBarInsetsChanged;
        }

        _terminalSession = new TerminalSession(Store);
        _desktopSession = new DesktopHostSession(Store);
        Store.OsNotificationHandler = ShowOsNotification;
        SetupTrayIcon();
        Store.EnsureStarted();
    }

    protected override void OnUnmount()
    {
        if (HostWindow is { } win)
        {
            win.StateChanged -= OnWindowStateChanged;
            win.TitleBarInsetsChanged -= OnTitleBarInsetsChanged;
        }
        Store.OsNotificationHandler = null;
        _trayIcon?.Dispose();
        _trayIcon = null;
        _terminalSession?.Dispose();
        _terminalSession = null!;
        _desktopSession?.Dispose();
        _desktopSession = null!;
    }

    private void OnWindowStateChanged(Window window) =>
        Store.PostToUi(() => _isMaximized.Value = window.IsMaximized);

    private void OnTitleBarInsetsChanged(Window window) =>
        Store.PostToUi(() => _titleBarInsets.Value = window.TitleBarInsets);

    private string TitleBarPaddingStyle => _titleBarInsets.Value.Left > 0
        ? $"padding-left: {_titleBarInsets.Value.Left + 12:0}px;"
        : string.Empty;

    private SvgDocument MaximizeGlyph => _isMaximized.Value ? ArcIcons.Copy : ArcIcons.Square;
    private SvgDocument ThemeGlyph => _isDark.Value ? ArcIcons.Sun : ArcIcons.Moon;

    private string RefreshButtonClass =>
        Store.BackendState.Value != BackendHostState.Ready || Store.IsRefreshing.Value
            ? "flex h-7 w-7 cursor-default items-center justify-center rounded-control text-muted opacity-50"
            : "flex h-7 w-7 cursor-pointer items-center justify-center rounded-control text-secondary hover:bg-surface-muted hover:text-foreground";

    private void OnMinimizeWindow(PointerEvent e) => HostWindow?.Minimize();
    private void OnToggleMaximizeWindow(PointerEvent e) => HostWindow?.ToggleMaximize();
    private void OnCloseWindow(PointerEvent e) => HostWindow?.Close();

    private void OnSplitterDown(PointerEvent e)
    {
        _resizingSidebar = true;
        _dragStartX = e.Position.X;
        _dragStartWidth = _sidebarWidth.Peek();
    }

    private void OnSplitterMove(PointerEvent e)
    {
        if (!_resizingSidebar) return;
        if ((e.Buttons & PointerButtons.Left) == 0)
        {
            _resizingSidebar = false;
            return;
        }
        SidebarWidth = _dragStartWidth + (e.Position.X - _dragStartX);
    }

    private void OnSplitterUp(PointerEvent e)
    {
        _resizingSidebar = false;
    }

    private static string GetTabClass(bool active) => active
        ? "flex shrink-0 cursor-pointer items-center border-b-2 border-accent px-3 text-foreground"
        : "flex shrink-0 cursor-pointer items-center border-b-2 border-transparent px-3 text-muted hover:text-foreground";

    private void SetupTrayIcon()
    {
        if (!Platform.Tray.IsSupported) return;
        try
        {
            var menu = new NativeMenu();
            menu.Items.Add(new NativeMenuItem("显示主窗口", ShowMainWindow));
            menu.Items.Add(new NativeMenuItem("刷新工作区", () => _ = Store.RefreshAllAsync()));
            menu.Items.Add(new NativeMenuItem { IsSeparator = true });
            menu.Items.Add(new NativeMenuItem("退出 QDock", ExitApplication));

            var icon = Platform.Tray.Create();
            if (QDockDesktopApplication.LoadAppIcon() is { } bmp)
            {
                icon.Icon = bmp;
            }
            icon.ToolTip = "QDock";
            icon.Menu = menu;
            icon.Clicked += ShowMainWindow;
            icon.IsVisible = true;
            _trayIcon = icon;
        }
        catch
        {
            // 部分精简桌面环境缺少托盘宿主，静默降级
        }
    }

    private void ShowMainWindow()
    {
        Store.PostToUi(() =>
        {
            if (Root?.Host?.Window is { } window)
            {
                window.Show();
                window.Activate();
            }
        });
    }

    private void ExitApplication()
    {
        Store.PostToUi(() => Root?.Host?.Window?.Close());
    }

    private void ShowOsNotification(string title, string body, bool isError)
    {
        if (!Platform.Notifications.IsSupported) return;
        _ = ShowOsNotificationAsync(title, body, isError);
    }

    private async Task ShowOsNotificationAsync(string title, string body, bool isError)
    {
        try
        {
            if (!_notificationPermissionRequested)
            {
                _notificationPermissionRequested = true;
                var perm = await Platform.Notifications.GetPermissionAsync().ConfigureAwait(false);
                if (perm != NotificationPermission.Granted)
                {
                    perm = await Platform.Notifications.RequestPermissionAsync().ConfigureAwait(false);
                    if (perm != NotificationPermission.Granted) return;
                }
            }

            await Platform.Notifications.ShowAsync(new NotificationRequest
            {
                Title = title,
                Body = body,
                Urgency = isError ? NotificationUrgency.Critical : NotificationUrgency.Normal
            }, default).ConfigureAwait(false);
        }
        catch
        {
            // 通知服务在无头环境或被系统禁用时忽略异常
        }
    }

    private BadgeVariant ConnectionBadgeVariant
    {
        get
        {
            if (Store.BackendState.Value == BackendHostState.Starting) return BadgeVariant.Warning;
            if (Store.BackendState.Value != BackendHostState.Ready) return BadgeVariant.Danger;
            return Store.SignalRState.Value switch
            {
                RealtimeConnectionState.Connected => BadgeVariant.Success,
                RealtimeConnectionState.Reconnecting => BadgeVariant.Warning,
                _ => BadgeVariant.Danger
            };
        }
    }

    private string ConnectionBadgeLabel
    {
        get
        {
            if (Store.BackendState.Value == BackendHostState.Starting) return "连接中";
            if (Store.BackendState.Value != BackendHostState.Ready) return "未连接";
            return Store.SignalRState.Value switch
            {
                RealtimeConnectionState.Connected => "已连接",
                RealtimeConnectionState.Reconnecting => "重连中",
                _ => "未连接"
            };
        }
    }

    private BadgeVariant DockerBadgeVariant =>
        Store.Health.Value?.Docker.Connected == true ? BadgeVariant.Success : BadgeVariant.Warning;

    private string DockerBadgeLabel
    {
        get
        {
            var docker = Store.Health.Value?.Docker;
            if (docker is null) return "Docker 检测中";
            return docker.Connected ? $"Docker {docker.Version}" : "Docker 未连接";
        }
    }

    private static string FormatMemSummary(HostMetricsUpdatedEvent m)
    {
        if (m.MemTotalMb <= 0) return "内存 —";
        var usedGb = Math.Max(0, m.MemUsedMb) / 1024d;
        var totalGb = m.MemTotalMb / 1024d;
        return $"内存 {usedGb:F1}/{totalGb:F1} GB";
    }

    private void ToggleTheme(PointerEvent _)
    {
        var next = !_isDark.Value;
        _isDark.Value = next;
        ArcTheme.Apply(t => t.Dark(next));
        if (HostWindow is { } win)
        {
            win.Theme = next ? WindowTheme.Dark : WindowTheme.Light;
        }
    }

    private void OnRefreshClicked(PointerEvent e)
    {
        if (Store.BackendState.Peek() != BackendHostState.Ready || Store.IsRefreshing.Peek()) return;
        _ = Store.RefreshAllAsync();
    }
    private void RetryStartBackend(PointerEvent e) => _ = Store.StartBackendAndConnectAsync();
    private void ClearError() => Store.ErrorMessage.Value = null;

    private void OnTokenDialogOpenChange(bool open)
    {
        Store.TokenDialogOpen.Value = open;
    }

    private void OnCloseTokenDialog(PointerEvent e)
    {
        Store.TokenDialogOpen.Value = false;
    }

    private void OnSubmitToken(PointerEvent e) => _ = Store.SubmitTokenAsync(_tokenInput.Value);
}
