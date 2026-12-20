using System.Security.Cryptography;
using System.Text.Json;
using Docker.DotNet;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using QDock.Api.Endpoints;
using QDock.Api.Hubs;
using QDock.Api.Middleware;
using QDock.Api.Services;
using QDock.Core.Configuration;
using QDock.Core.Orchestration;
using QDock.Core.Persistence;
using QDock.Runtime.Docker;
using QDock.Worker;
using Serilog;
using Serilog.Events;

var builder = WebApplication.CreateBuilder(args);

// Bind to loopback only unless explicit URLs are configured (--urls / ASPNETCORE_URLS / launchSettings).
var hasExplicitUrls =
    !string.IsNullOrWhiteSpace(builder.Configuration["urls"]) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_URLS"));
if (!hasExplicitUrls)
{
    builder.WebHost.UseUrls("http://127.0.0.1:5000");
}

builder.Host.UseSerilog((context, services, configuration) =>
{
    var qdock = context.Configuration.GetSection(QDockOptions.SectionName).Get<QDockOptions>() ?? new QDockOptions();
    Directory.CreateDirectory(qdock.LogsDir);

    configuration
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        // Hosting.Diagnostics 会以原始 URL（含 ?access_token= / ?token=）输出请求日志，强制保持 Warning，
        // 统一由下方 UseSerilogRequestLogging 记录不含 QueryString 的请求路径。
        .MinimumLevel.Override("Microsoft.AspNetCore.Hosting.Diagnostics", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            Path.Combine(qdock.LogsDir, "qdock-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 14,
            outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}");
});

builder.Services
    .AddOptions<QDockOptions>()
    .Bind(builder.Configuration.GetSection(QDockOptions.SectionName))
    .PostConfigure(options =>
    {
        // Never run without a session token: generate an ephemeral one when not explicitly configured.
        if (string.IsNullOrWhiteSpace(options.SessionToken))
        {
            options.SessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        }
    });

builder.Services.AddDbContext<QDockDbContext>((sp, dbOptions) =>
{
    var qdock = sp.GetRequiredService<IOptions<QDockOptions>>().Value;
    dbOptions.UseSqlite($"Data Source={qdock.DatabasePath}");
    dbOptions.AddInterceptors(new SqliteConnectionPragmaInterceptor());
});

builder.Services.AddQDockDockerRuntime();

builder.Services.AddSignalR().AddJsonProtocol(options =>
{
    options.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});

builder.Services.AddSingleton<InstanceStateMachine>();
builder.Services.AddSingleton<HostQuotaGuard>();
builder.Services.AddSingleton<WorkspaceArtifactService>();
builder.Services.AddSingleton<WorkspaceEventPublisher>();
builder.Services.AddSingleton<IInstanceStateNotifier>(sp => sp.GetRequiredService<WorkspaceEventPublisher>());
builder.Services.AddSingleton<ISerialLogNotifier>(sp => sp.GetRequiredService<WorkspaceEventPublisher>());
builder.Services.AddSingleton<IHostMetricsNotifier>(sp => sp.GetRequiredService<WorkspaceEventPublisher>());
builder.Services.AddSingleton<TemplatePullService>();
builder.Services.AddSingleton<BuildJobService>();
builder.Services.AddQDockWorkers();

var app = builder.Build();

var qdockOptions = app.Services.GetRequiredService<IOptions<QDockOptions>>().Value;
qdockOptions.EnsureDirectoriesCreated();

var sessionTokenPath = Path.Combine(qdockOptions.RuntimeDir, "session-token");
await File.WriteAllTextAsync(sessionTokenPath, qdockOptions.SessionToken ?? string.Empty);
if (!OperatingSystem.IsWindows())
{
    File.SetUnixFileMode(sessionTokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
}

var sessionTokenConfigured = !string.IsNullOrWhiteSpace(app.Configuration["QDock:SessionToken"]);
app.Logger.LogInformation(
    sessionTokenConfigured
        ? "QDock session token loaded from configuration (also written to {SessionTokenPath})."
        : "QDock:SessionToken is not configured; generated an ephemeral session token for this run (written to {SessionTokenPath}).",
    sessionTokenPath);

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<QDockDbContext>();
    await QDockDbSeeder.InitializeAsync(db);
}

app.Logger.LogInformation("QDock initialized with DataRoot: {DataRoot}, Database: {DatabasePath}, Logs: {LogsDir}",
    qdockOptions.DataRoot, qdockOptions.DatabasePath, qdockOptions.LogsDir);

var webRootPath = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");
var indexHtmlPath = Path.Combine(webRootPath, "index.html");
var hasFrontendBundle = File.Exists(indexHtmlPath);

app.UseSerilogRequestLogging();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});
app.UseMiddleware<LocalSecurityMiddleware>();

if (hasFrontendBundle)
{
    var staticFileProvider = new PhysicalFileProvider(webRootPath);
    app.Lifetime.ApplicationStopped.Register(staticFileProvider.Dispose);
    app.UseDefaultFiles(new DefaultFilesOptions
    {
        FileProvider = staticFileProvider
    });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = staticFileProvider,
        OnPrepareResponse = ctx =>
        {
            if (ctx.File.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Context.Response.Headers.CacheControl = "no-cache";
            }
            else if (ctx.Context.Request.Path.StartsWithSegments("/assets"))
            {
                ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }
        }
    });
    app.Logger.LogInformation("Serving frontend bundle from {WebRootPath} (single-service mode).", webRootPath);
}
else
{
    app.Logger.LogInformation(
        "No frontend bundle found at {IndexHtmlPath}; running in API-only mode.",
        indexHtmlPath);
}

app.MapGet("/api/health", async (IDockerClient dockerClient, IOptions<QDockOptions> options, CancellationToken ct) =>
{
    var qdock = options.Value;
    var endpoint = DockerServiceCollectionExtensions.ResolveEndpoint(qdock.DockerEndpoint);

    try
    {
        var version = await dockerClient.System.GetVersionAsync(ct);
        return Results.Ok(new
        {
            status = "healthy",
            dataRoot = qdock.DataRoot,
            logsDir = qdock.LogsDir,
            docker = new
            {
                connected = true,
                endpoint,
                version = version.Version,
                apiVersion = version.APIVersion,
                os = version.Os,
                arch = version.Arch
            }
        });
    }
    catch (Exception ex)
    {
        return Results.Ok(new
        {
            status = "degraded",
            dataRoot = qdock.DataRoot,
            logsDir = qdock.LogsDir,
            docker = new
            {
                connected = false,
                endpoint,
                error = ex.Message
            }
        });
    }
});

app.MapTemplateEndpoints();
app.MapInstanceEndpoints();
app.MapBuildEndpoints();
app.MapArtifactEndpoints();
app.MapTtyWebSocket();
app.MapVncWebSocket();
app.MapHub<WorkspaceHub>("/hubs/workspace");

if (hasFrontendBundle)
{
    app.MapFallback(async context =>
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api") ||
            path.StartsWithSegments("/ws") ||
            path.StartsWithSegments("/hubs"))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = "Not found." });
            return;
        }

        if (!HttpMethods.IsGet(context.Request.Method) &&
            !HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // 缺失的带扩展名静态资源（如 /assets/missing.js）返回 404，避免误回退为 index.html 导致 MIME 错误。
        if (Path.HasExtension(path.Value))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.SendFileAsync(indexHtmlPath, context.RequestAborted);
    });
}

app.Run();
