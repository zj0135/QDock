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
    public static RouteGroupBuilder MapInstanceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/instances");

        group.MapGet("/", async (QDockDbContext db, CancellationToken ct) =>
        {
            var instances = await db.Instances
                .AsNoTracking()
                .Include(i => i.Template)
                .Where(i => i.Status != InstanceStatus.Destroyed)
                .OrderByDescending(i => i.CreatedAt)
                .ToListAsync(ct);

            return Results.Ok(instances);
        });

        group.MapPost("/", async (
            CreateInstanceRequest req,
            QDockDbContext db,
            IEnumerable<IRuntimeProvider> providers,
            IOptions<QDockOptions> options,
            CancellationToken ct) =>
        {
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

            var instanceId = $"inst_{Guid.NewGuid():N}"[..13];
            var cpu = Math.Max(1, req.CpuCores ?? template.DefaultCpu);
            var memoryMb = Math.Max(256, req.MemoryMb ?? template.DefaultMemoryMb);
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
                    SourceHostPath: req.SourceHostPath,
                    ArtifactHostPath: artifactPath,
                    OverlayHostPath: null,
                    EntryCommand: req.EntryCommand ?? template.DefaultEntryCmd
                );

                var endpoint = await provider.StartAsync(spec, ct);

                instance.ContainerId = endpoint.ContainerId;
                instance.SshHostPort = endpoint.SshHostPort;
                instance.VncHostPort = endpoint.VncHostPort;
                instance.QmpHostPort = endpoint.QmpHostPort;
                instance.Status = InstanceStatus.Running;
                instance.LastActiveAt = DateTimeOffset.UtcNow;
                instance.RowVersion++;
                await db.SaveChangesAsync(ct);

                return Results.Created($"/api/instances/{instance.Id}", instance);
            }
            catch (Exception ex)
            {
                instance.Status = InstanceStatus.Error;
                instance.LastError = ex.Message;
                instance.RowVersion++;
                await db.SaveChangesAsync(ct);

                return Results.Problem(
                    title: "Failed to start instance",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        group.MapPost("/{id}/stop", async (
            string id,
            bool? force,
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

                    await provider.StopAsync(endpoint, graceful: force != true, ct);
                }
            }

            instance.Status = InstanceStatus.Stopped;
            instance.LastActiveAt = DateTimeOffset.UtcNow;
            instance.RowVersion++;
            await db.SaveChangesAsync(ct);

            return Results.Ok(instance);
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
}
