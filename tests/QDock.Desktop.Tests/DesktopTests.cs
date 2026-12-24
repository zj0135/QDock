using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AwA.Arc;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text.Testing;
using AwAUI.UI;
using QDock.Desktop;
using QDock.Desktop.Components;
using QDock.Desktop.Models;
using QDock.Desktop.Services;
using Xunit;

namespace QDock.Desktop.Tests;

public sealed class DesktopTests
{
    private static readonly object InitLock = new();
    private static bool _controlsRegistered;

    private static void EnsureControlsRegistered()
    {
        lock (InitLock)
        {
            if (_controlsRegistered) return;
            using var dummyStore = new DummyStoreHolder();
            new QDockDesktopApplication(dummyStore.Store).Initialize();
            _controlsRegistered = true;
        }
    }

    private sealed class DummyStoreHolder : IDisposable
    {
        public WorkspaceStore Store { get; } = new(new BackendHostService());
        public void Dispose() => Store.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static (HeadlessPlatform Platform, UIHost Host, SoftwareRenderBackend Backend) CreateHeadlessHost(int width, int height)
    {
        EnsureControlsRegistered();
        var platform = new HeadlessPlatform();
        var window = platform.CreateWindow(new WindowOptions { Title = "QDock Test", Size = new Size(width, height) });
        var backend = new SoftwareRenderBackend();
        var textEngine = new TestTextEngine();
        var host = new UIHost(window, backend, textEngine);
        ArcTheme.Attach(host.Root);
        return (platform, host, backend);
    }

    [Fact]
    public void FindCompleteUtf8PrefixLength_HandlesSplitChineseAndEmoji()
    {
        var ascii = Encoding.UTF8.GetBytes("hello");
        Assert.Equal(ascii.Length, TerminalSession.FindCompleteUtf8PrefixLength(ascii));

        var chinese = Encoding.UTF8.GetBytes("你好");
        Assert.Equal(chinese.Length, TerminalSession.FindCompleteUtf8PrefixLength(chinese));
        // 截断最后一个中文字符的 1 字节或 2 字节时，应回退到该字符起始位置
        Assert.Equal(3, TerminalSession.FindCompleteUtf8PrefixLength(chinese.AsSpan(0, 4)));
        Assert.Equal(3, TerminalSession.FindCompleteUtf8PrefixLength(chinese.AsSpan(0, 5)));

        var mixed = Encoding.UTF8.GetBytes("ok🚀");
        Assert.Equal(mixed.Length, TerminalSession.FindCompleteUtf8PrefixLength(mixed));
        Assert.Equal(2, TerminalSession.FindCompleteUtf8PrefixLength(mixed.AsSpan(0, 3)));
        Assert.Equal(2, TerminalSession.FindCompleteUtf8PrefixLength(mixed.AsSpan(0, 4)));
        Assert.Equal(2, TerminalSession.FindCompleteUtf8PrefixLength(mixed.AsSpan(0, 5)));

        // 非法连续续字节立即放行，避免流卡死
        ReadOnlySpan<byte> invalid = [0x80, 0x80, 0x80, 0x80];
        Assert.Equal(invalid.Length, TerminalSession.FindCompleteUtf8PrefixLength(invalid));
    }

    [Fact]
    public void MergeLines_DeduplicatesOverlapAndEnforcesMaxLines()
    {
        var (merged, trimmed) = WorkspaceStore.MergeLines(
            ["a", "b", "c"],
            ["b", "c", "d"],
            10);
        Assert.False(trimmed);
        Assert.Equal(["a", "b", "c", "d"], merged);

        var (capped, wasTrimmed) = WorkspaceStore.MergeLines(
            ["1", "2", "3"],
            ["4", "5"],
            4);
        Assert.True(wasTrimmed);
        Assert.Equal(["2", "3", "4", "5"], capped);
    }

    [Fact]
    public void QDockJsonContext_UsesCamelCaseAndCaseInsensitiveMatching()
    {
        var resize = JsonSerializer.SerializeToUtf8Bytes(
            TerminalResizeMessage.Create(80, 24), QDockJsonContext.Default.TerminalResizeMessage);
        Assert.Equal("{\"type\":\"resize\",\"cols\":80,\"rows\":24}", Encoding.UTF8.GetString(resize));

        var health = JsonSerializer.Deserialize(
            "{\"STATUS\":\"ok\",\"dataRoot\":\"/tmp\",\"docker\":{\"CONNECTED\":true,\"endpoint\":\"npipe\"}}",
            QDockJsonContext.Default.HealthResponse);
        Assert.NotNull(health);
        Assert.Equal("ok", health.Status);
        Assert.Equal("/tmp", health.DataRoot);
        Assert.True(health.Docker.Connected);
        Assert.Equal("npipe", health.Docker.Endpoint);
    }

    [Fact]
    public void UpdateExternalToken_UpdatesHostAndClient()
    {
        var host = new BackendHostService();
        using var api = new QDockApiClient(host);

        api.UpdateExternalToken("  abc123token  ");

        Assert.Equal("abc123token", host.SessionToken);
        Assert.Equal("abc123token", api.SessionToken);
    }

    [Fact]
    public async Task ArtifactsPanel_RendersCompactListInHeadlessHost()
    {
        var (platform, host, backend) = CreateHeadlessHost(360, 720);
        await using var store = new WorkspaceStore(new BackendHostService());
        using var _ = backend;

        store.Artifacts.Value =
        [
            new ArtifactDto(
                "art_1", "job_100", "arm64", "app-arm64.tar.gz", "app-arm64.tar.gz",
                2048, "0123456789abcdef0123456789abcdef", DateTimeOffset.UtcNow, "/api/artifacts/art_1/download"),
            new ArtifactDto(
                "art_2", "job_101", "loong64", "app-loong64.deb", "pkg/app-loong64.deb",
                4096, "fedcba9876543210fedcba9876543210", DateTimeOffset.UtcNow.AddMinutes(1), "/api/artifacts/art_2/download")
        ];

        host.Root.Mount(new ArtifactsPanel { Store = store });
        platform.RunFrame();

        var allText = host.Root.RootElement?.TextContent ?? string.Empty;
        Assert.Contains("产物 (2)", allText);
        Assert.Contains("app-arm64.tar.gz", allText);
        Assert.Contains("pkg/app-loong64.deb", allText);

        host.Root.Unmount();
    }

    [Fact]
    public async Task ActivatePane_SwitchesFixedLeftAndRightTabs()
    {
        await using var store = new WorkspaceStore(new BackendHostService());

        Assert.Equal(WorkspaceStore.PaneInstances, store.ActiveLeftPane.Peek());
        Assert.Equal(WorkspaceStore.PaneTerminal, store.ActiveRightPane.Peek());

        store.ActivatePane(WorkspaceStore.PaneArtifacts);
        store.ActivatePane(WorkspaceStore.PaneDesktop);

        Assert.Equal(WorkspaceStore.PaneArtifacts, store.ActiveLeftPane.Peek());
        Assert.Equal(WorkspaceStore.PaneDesktop, store.ActiveRightPane.Peek());
    }

    [Fact]
    public async Task BuildPanel_RendersShellCodeEditorInHeadlessHost()
    {
        var (platform, host, backend) = CreateHeadlessHost(480, 720);
        await using var store = new WorkspaceStore(new BackendHostService());
        using var _ = backend;

        host.Root.Mount(new BuildPanel { Store = store });
        platform.RunFrame();

        var editor = Assert.Single(CollectComponents(host.Root.RootElement).OfType<CodeEditor>());
        Assert.Equal("shell", editor.LanguageId);

        host.Root.Unmount();
    }

    [Fact]
    public async Task HeadlessTray_RegistersAndDisposesWithAppLifecycle()
    {
        var (platform, host, backend) = CreateHeadlessHost(1280, 800);
        await using var store = new WorkspaceStore(new BackendHostService())
        {
            ExternalApiUrl = "http://127.0.0.1:1",
            ExplicitToken = "dummy"
        };
        using var _ = backend;

        host.Root.Mount(new App { Store = store });
        platform.RunFrame();

        var components = CollectComponents(host.Root.RootElement);
        Assert.Contains(components, c => c is App);
        var tray = platform.GetService<TrayIconProvider>();
        Assert.NotNull(tray);
        Assert.True(tray.IsSupported);

        host.Root.Unmount();
    }

    private static List<Component> CollectComponents(Element? root)
    {
        var result = new List<Component>();
        if (root is null) return result;
        var visited = new HashSet<Component>();
        Visit(root, visited, result);
        return result;
    }

    private static void Visit(Element el, HashSet<Component> visited, List<Component> result)
    {
        if (el.Owner is { } owner && visited.Add(owner))
        {
            result.Add(owner);
        }
        foreach (var child in el.Children)
        {
            Visit(child, visited, result);
        }
    }
}
