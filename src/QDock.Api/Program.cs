using System.Security.Cryptography;
using Docker.DotNet;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QDock.Api.Endpoints;
using QDock.Api.Middleware;
using QDock.Core.Configuration;
using QDock.Core.Persistence;
using QDock.Runtime.Docker;
using Serilog;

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
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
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

app.UseSerilogRequestLogging();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});
app.UseMiddleware<LocalSecurityMiddleware>();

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
app.MapTtyWebSocket();

app.Run();
