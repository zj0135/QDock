using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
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
            IOptions<QDockOptions> options,
            CancellationToken ct) =>
        {
            var template = await db.ImageTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
            if (template is null)
            {
                return Results.NotFound(new { error = $"Template '{id}' not found." });
            }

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
                        error = ex.Message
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
                detail
            });
        });

        group.MapPost("/{id}/pull", async (
            string id,
            QDockDbContext db,
            DockerUserModeProvider userModeProvider,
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

            await userModeProvider.PullImageAsync(template.ImageRef, template.Arch, null, ct);
            return Results.Ok(new { templateId = template.Id, imageRef = template.ImageRef, status = "pulled" });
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
