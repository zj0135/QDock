using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QDock.Api.Services;
using QDock.Core.Configuration;
using QDock.Core.Domain;
using QDock.Core.Persistence;
using QDock.Core.Runtime;
using QDock.Runtime.Docker;

namespace QDock.Api.Endpoints;

public static class TemplateEndpoints
{
    public static RouteGroupBuilder MapTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/templates");

        group.MapGet("/", async (string? arch, RuntimeMode? mode, QDockDbContext db, CancellationToken ct) =>
        {
            var query = db.ImageTemplates.AsNoTracking().Where(t => t.IsEnabled);

            if (!string.IsNullOrWhiteSpace(arch))
            {
                var normalizedArch = ArchitectureNormalizer.Normalize(arch);
                query = query.Where(t => t.Arch == normalizedArch);
            }

            if (mode.HasValue)
            {
                query = query.Where(t => t.Mode == mode.Value);
            }

            var templates = await query
                .OrderBy(t => t.Arch)
                .ThenBy(t => t.Mode)
                .ThenBy(t => t.OsName)
                .ThenBy(t => t.OsVersion)
                .ToListAsync(ct);

            return Results.Ok(templates.Select(TemplateResponse.From).ToList());
        });

        group.MapGet("/{id}/status", async (
            string id,
            QDockDbContext db,
            DockerUserModeProvider userModeProvider,
            TemplatePullService pullService,
            IOptions<QDockOptions> options,
            CancellationToken ct) =>
        {
            var template = await db.ImageTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
            if (template is null)
            {
                return Results.NotFound(new { error = $"Template '{id}' not found." });
            }

            var pull = pullService.GetSnapshot(template.Id);
            var pullStatus = pull?.Status ?? "idle";
            var pullProgress = pull?.Progress ?? 0d;
            var pullMessage = pull?.Message;
            var pullError = pull?.Error;

            bool ready;
            string? detail = null;

            if (template.Mode == RuntimeMode.UserModeBuild)
            {
                try
                {
                    ready = await userModeProvider.IsImageReadyAsync(template.ImageRef, template.Arch, ct);
                }
                catch (Exception ex)
                {
                    return Results.Ok(new
                    {
                        templateId = template.Id,
                        mode = template.Mode,
                        imageRef = template.ImageRef,
                        ready = false,
                        error = ex.Message,
                        pullStatus,
                        pullProgress,
                        pullMessage,
                        pullError
                    });
                }
            }
            else
            {
                var baseImagePath = ResolveDataRelativePath(options.Value.BaseImagesDir, template.ImageRef);
                ready = File.Exists(baseImagePath);
                detail = baseImagePath;
            }

            return Results.Ok(new
            {
                templateId = template.Id,
                mode = template.Mode,
                imageRef = template.ImageRef,
                ready,
                detail,
                pullStatus,
                pullProgress,
                pullMessage,
                pullError
            });
        });

        group.MapPost("/{id}/pull", async (
            string id,
            QDockDbContext db,
            TemplatePullService pullService,
            CancellationToken ct) =>
        {
            var template = await db.ImageTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
            if (template is null)
            {
                return Results.NotFound(new { error = $"Template '{id}' not found." });
            }

            if (template.Mode != RuntimeMode.UserModeBuild)
            {
                return Results.BadRequest(new { error = "Only user-mode Docker templates support image pull." });
            }

            var snapshot = await pullService.StartPullAsync(template.Id, template.ImageRef, template.Arch, ct);
            return Results.Accepted(
                $"/api/templates/{template.Id}/status",
                new TemplatePullAcceptedResponse(
                    template.Id,
                    template.ImageRef,
                    snapshot.Status,
                    snapshot.Progress,
                    snapshot.Message,
                    snapshot.Error));
        });

        return group;
    }

    /// <summary>
    /// Resolves a data-relative logical path (stored with POSIX separators in the database)
    /// against a host root directory, tolerating legacy backslash-separated values.
    /// </summary>
    private static string ResolveDataRelativePath(string root, string relativePath)
    {
        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var path = root;
        foreach (var segment in segments)
        {
            path = Path.Combine(path, segment);
        }

        return path;
    }
}
