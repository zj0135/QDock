using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QDock.Core.Configuration;
using QDock.Core.Domain;
using QDock.Core.Persistence;
using QDock.Core.Runtime;

namespace QDock.Api.Endpoints;

public sealed record CreateInstanceRequest(
    string TemplateId,
    string? Name = null,
    int? CpuCores = null,
    long? MemoryMb = null,
    string? SourceHostPath = null,
    string? EntryCommand = null
);

public static class InstanceEndpoints
{
    private const int MinCpuCores = 1;
    private const int MaxCpuCores = 64;
    private const long MinMemoryMb = 256;
    private const long MaxMemoryMb = 1024 * 1024;

    public static RouteGroupBuilder MapInstanceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/instances");

        group.MapGet("/", async (QDockDbContext db, IOptions<QDockOptions> options, CancellationToken ct) =>
        {
            var instances = await db.Instances
                .AsNoTracking()
                .Include(i => i.Template)
                .Where(i => i.Status != InstanceStatus.Destroyed)
                .OrderByDescending(i => i.CreatedAt)
                .ToListAsync(ct);

            return Results.Ok(instances.Select(i => InstanceResponse.From(i, options.Value)).ToList());
        });

        group.MapPost("/", async (
            CreateInstanceRequest req,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            IOptions<QDockOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("QDock.Instances");

            var template = await db.ImageTemplates.FirstOrDefaultAsync(t => t.Id == req.TemplateId && t.IsEnabled, ct);
            if (template is null)
            {
                return Results.NotFound(new { error = $"Template '{req.TemplateId}' not found or disabled." });
            }

            var provider = providers.FirstOrDefault(p => p.SupportedMode == template.Mode);
            if (provider is null)
            {
                return Results.BadRequest(new { error = $"Runtime mode '{template.Mode}' is not yet supported." });
            }

            var cpu = req.CpuCores ?? template.DefaultCpu;
            if (cpu is < MinCpuCores or > MaxCpuCores)
            {
                return Results.BadRequest(new { error = $"cpuCores must be between {MinCpuCores} and {MaxCpuCores}." });
            }

            var memoryMb = req.MemoryMb ?? template.DefaultMemoryMb;
            if (memoryMb is < MinMemoryMb or > MaxMemoryMb)
            {
                return Results.BadRequest(new { error = $"memoryMb must be between {MinMemoryMb} and {MaxMemoryMb}." });
            }

            var sourceHostPath = NormalizeSourceHostPath(req.SourceHostPath, out var pathError);
            if (pathError is not null)
            {
                return Results.BadRequest(new { error = pathError });
            }

            var instanceId = $"inst_{Guid.NewGuid():N}"[..13];
            var now = DateTimeOffset.UtcNow;

            var instance = new Instance
            {
                Id = instanceId,
                Name = string.IsNullOrWhiteSpace(req.Name) ? $"{template.Name} ({instanceId[5..]})" : req.Name.Trim(),
                TemplateId = template.Id,
                Mode = template.Mode,
                Arch = template.Arch,
                Status = InstanceStatus.Provisioning,
                CpuCores = cpu,
                MemoryMb = memoryMb,
                LastActiveAt = now,
                CreatedAt = now
            };

            db.Instances.Add(instance);
            await db.SaveChangesAsync(ct);

            RuntimeEndpoint? endpoint = null;
            try
            {
                var artifactPath = Path.Combine(options.Value.ArtifactsDir, instance.Id);
                var spec = new InstanceSpec(
                    InstanceId: instance.Id,
                    Arch: template.Arch,
                    ImageRef: template.ImageRef,
                    Mode: template.Mode,
                    CpuCores: cpu,
                    MemoryMb: memoryMb,
                    SourceHostPath: sourceHostPath,
                    ArtifactHostPath: artifactPath,
                    OverlayHostPath: null,
                    EntryCommand: req.EntryCommand ?? template.DefaultEntryCmd
                );

                endpoint = await provider.StartAsync(spec, ct);

                if (!await provider.ProbeReadyAsync(endpoint, ct))
                {
                    throw new InvalidOperationException("Container started but is not running.");
                }

                instance.ContainerId = endpoint.ContainerId;
                instance.SshHostPort = endpoint.SshHostPort;
                instance.VncHostPort = endpoint.VncHostPort;
                instance.QmpHostPort = endpoint.QmpHostPort;
                instance.Status = InstanceStatus.Running;
                instance.LastError = null;
                instance.LastActiveAt = DateTimeOffset.UtcNow;
                instance.RowVersion++;
                await db.SaveChangesAsync(ct);

                return Results.Created(
                    $"/api/instances/{instance.Id}",
                    InstanceResponse.From(instance, options.Value, template));
            }
            catch (Exception ex)
            {
                // Roll back any container that was started, even if the client has already disconnected.
                if (endpoint is not null)
                {
                    try
                    {
                        await provider.DestroyAsync(endpoint, CancellationToken.None);
                    }
                    catch (Exception cleanupEx)
                    {
                        logger.LogWarning(
                            cleanupEx,
                            "Failed to roll back container {ContainerId} for instance {InstanceId}",
                            endpoint.ContainerId, instance.Id);
                    }
                }

                instance.ContainerId = null;
                instance.Status = InstanceStatus.Error;
                instance.LastError = ex.Message;
                instance.RowVersion++;

                // Do not reuse the request token here: a cancelled client must not leave the row in Provisioning.
                try
                {
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                catch (Exception persistEx)
                {
                    logger.LogError(persistEx, "Failed to persist error state for instance {InstanceId}", instance.Id);
                }

                return Results.Problem(
                    title: "Failed to start instance",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        group.MapPost("/{id}/start", async (
            string id,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            IOptions<QDockOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("QDock.Instances");
            var instance = await db.Instances
                .Include(i => i.Template)
                .FirstOrDefaultAsync(i => i.Id == id, ct);

            if (instance is null)
            {
                return Results.NotFound(new { error = $"Instance '{id}' not found." });
            }

            if (instance.Status == InstanceStatus.Destroyed)
            {
                return Results.Conflict(new { error = $"Instance '{id}' has been destroyed." });
            }

            if (instance.Status is InstanceStatus.Running or InstanceStatus.Starting)
            {
                return Results.Conflict(new { error = $"Instance '{id}' is already {instance.Status}." });
            }

            if (string.IsNullOrWhiteSpace(instance.ContainerId))
            {
                return Results.Conflict(new
                {
                    error = $"Instance '{id}' has no container to start; create a new instance instead."
                });
            }

            var provider = providers.FirstOrDefault(p => p.SupportedMode == instance.Mode);
            if (provider is null)
            {
                return Results.BadRequest(new { error = $"Runtime mode '{instance.Mode}' is not yet supported." });
            }

            var endpoint = new RuntimeEndpoint(
                instance.ContainerId,
                instance.SshHostPort,
                instance.VncHostPort,
                instance.QmpHostPort);

            try
            {
                var started = await provider.StartExistingAsync(endpoint, ct);
                if (!started || !await provider.ProbeReadyAsync(endpoint, ct))
                {
                    const string message = "Container could not be started (it may have been removed outside QDock).";
                    instance.Status = InstanceStatus.Error;
                    instance.LastError = message;
                    instance.RowVersion++;
                    await db.SaveChangesAsync(CancellationToken.None);
                    return Results.Conflict(new { error = message });
                }
            }
            catch (Exception ex)
            {
                instance.Status = InstanceStatus.Error;
                instance.LastError = ex.Message;
                instance.RowVersion++;
                try
                {
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                catch (Exception persistEx)
                {
                    logger.LogError(persistEx, "Failed to persist error state for instance {InstanceId}", instance.Id);
                }

                return Results.Problem(
                    title: "Failed to start instance",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            instance.Status = InstanceStatus.Running;
            instance.LastError = null;
            instance.LastActiveAt = DateTimeOffset.UtcNow;
            instance.RowVersion++;
            await db.SaveChangesAsync(ct);

            return Results.Ok(InstanceResponse.From(instance, options.Value));
        });

        group.MapPost("/{id}/stop", async (
            string id,
            bool? force,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            IOptions<QDockOptions> options,
            CancellationToken ct) =>
        {
            var instance = await db.Instances
                .Include(i => i.Template)
                .FirstOrDefaultAsync(i => i.Id == id, ct);

            if (instance is null)
            {
                return Results.NotFound(new { error = $"Instance '{id}' not found." });
            }

            if (instance.Status is InstanceStatus.Destroyed or InstanceStatus.Stopped)
            {
                return Results.Conflict(new { error = $"Instance '{id}' is {instance.Status} and cannot be stopped." });
            }

            if (!string.IsNullOrWhiteSpace(instance.ContainerId))
            {
                var provider = providers.FirstOrDefault(p => p.SupportedMode == instance.Mode);
                if (provider is not null)
                {
                    var endpoint = new RuntimeEndpoint(
                        instance.ContainerId,
                        instance.SshHostPort,
                        instance.VncHostPort,
                        instance.QmpHostPort);

                    await provider.StopAsync(endpoint, graceful: force != true, ct);
                }
            }

            instance.Status = InstanceStatus.Stopped;
            instance.LastActiveAt = DateTimeOffset.UtcNow;
            instance.RowVersion++;
            await db.SaveChangesAsync(ct);

            return Results.Ok(InstanceResponse.From(instance, options.Value));
        });

        group.MapDelete("/{id}", async (
            string id,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            CancellationToken ct) =>
        {
            var instance = await db.Instances.FirstOrDefaultAsync(i => i.Id == id, ct);
            if (instance is null)
            {
                return Results.NotFound(new { error = $"Instance '{id}' not found." });
            }

            if (!string.IsNullOrWhiteSpace(instance.ContainerId))
            {
                var provider = providers.FirstOrDefault(p => p.SupportedMode == instance.Mode);
                if (provider is not null)
                {
                    var endpoint = new RuntimeEndpoint(
                        instance.ContainerId,
                        instance.SshHostPort,
                        instance.VncHostPort,
                        instance.QmpHostPort);

                    await provider.DestroyAsync(endpoint, ct);
                }
            }

            instance.Status = InstanceStatus.Destroyed;
            instance.RowVersion++;
            await db.SaveChangesAsync(ct);

            return Results.NoContent();
        });

        return group;
    }

    private static string? NormalizeSourceHostPath(string? rawPath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(rawPath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid sourceHostPath: {ex.Message}";
            return null;
        }

        if (!Directory.Exists(fullPath))
        {
            error = $"Source directory does not exist: {fullPath}";
            return null;
        }

        return fullPath;
    }
}
