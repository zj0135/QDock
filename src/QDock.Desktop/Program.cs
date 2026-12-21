using System;
using System.IO;
using AwA.Arc;
using AwA.Arc.Terminal;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using AwAUI.WebView.Desktop;
using QDock.Desktop.Services;

namespace QDock.Desktop;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var apiUrl = ReadOption(args, "--api-url");
        var token = ReadOption(args, "--token");
        var host = new BackendHostService();
        var store = new WorkspaceStore(host)
        {
            ExternalApiUrl = apiUrl,
            ExplicitToken = token
        };

        var builder = AwAppBuilder.Create()
            .UseWebView(wv => wv.RegisterCustomScheme("app", new NoVncResourceHandler()))
#if DEBUG
            .UseDevToolsPanel()
#endif
            ;

        try
        {
            return builder.RunApplication(new QDockDesktopApplication(store), args);
        }
        finally
        {
            // 桌面端退出时确保自动拉起的 QDock.Api 子进程一并终止
            store.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static string? ReadOption(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }
}

public sealed class QDockDesktopApplication(WorkspaceStore store) : Application
{
    public override void Initialize()
    {
        ArcControls.Register();
        ArcChartsControls.Register();
        ArcTablesControls.Register();
        ArcTerminalControls.Register();
        ArcTheme.Register();
        AppTailwind.Register();
    }

    protected override Node CreateMainView() => new App { Store = store };

    public static Bitmap? LoadAppIcon()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "log.png");
        if (!File.Exists(path)) return null;
        try
        {
            return PngCodec.Load(path);
        }
        catch
        {
            return null;
        }
    }

    protected override void ConfigureMainWindow(WindowOptions options)
    {
        options.Title = "QDock";
        options.Size = new Size(1440, 900);
        options.MinWidth = 1040;
        options.MinHeight = 640;
        options.Decorations = WindowDecorations.ExtendClientArea;
        options.CornerPreference = WindowCornerPreference.Round;
        options.Theme = WindowTheme.Dark;
        options.Icon = LoadAppIcon();
    }
}
