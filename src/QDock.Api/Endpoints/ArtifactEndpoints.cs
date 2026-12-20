using Microsoft.EntityFrameworkCore;
using QDock.Core.Orchestration;
using QDock.Core.Persistence;
using QDock.Core.Runtime;

namespace QDock.Api.Endpoints;

public static class ArtifactEndpoints
{
    public static RouteGroupBuilder MapArtifactEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/artifacts");

        group.MapGet("/", async (
            string? arch,
            string? buildJobId,
            QDockDbContext db,
            CancellationToken ct) =>
        {
            var query = db.Artifacts.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(arch))
            {
                var normalizedArch = ArchitectureNormalizer.Normalize(arch);
                query = query.Where(a => a.Arch == normalizedArch);
            }

            if (!string.IsNullOrWhiteSpace(buildJobId))
            {
                var trimmedJobId = buildJobId.Trim();
                query = query.Where(a => a.BuildJobId == trimmedJobId);
            }

            var artifacts = await query
                .OrderByDescending(a => a.CreatedAt)
                .ThenBy(a => a.RelativePath)
                .ToListAsync(ct);

            return Results.Ok(artifacts.Select(ArtifactResponse.From).ToList());
        });

        group.MapGet("/{id}/download", async (
            string id,
            QDockDbContext db,
            WorkspaceArtifactService artifactService,
            CancellationToken ct) =>
        {
            var artifact = await db.Artifacts
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == id, ct);

            if (artifact is null)
            {
                return Results.NotFound(new { error = $"Artifact '{id}' not found." });
            }

            if (!artifactService.TryResolveArtifactPhysicalPath(artifact, out var physicalPath))
            {
                return Results.BadRequest(new { error = $"Artifact '{id}' has an invalid or unsafe storage path." });
            }

            if (!File.Exists(physicalPath))
            {
                return Results.NotFound(new { error = $"Artifact file for '{id}' no longer exists on disk." });
            }

            // 仅取纯文件名部分并过滤控制字符，防止 Content-Disposition 头注入。
            var safeDownloadName = SanitizeDownloadFileName(artifact.FileName);

            // Results.File(path, ...) 直接流式输出磁盘文件并支持 Range 请求，不把整文件读入内存。
            return Results.File(
                physicalPath,
                contentType: "application/octet-stream",
                fileDownloadName: safeDownloadName,
                enableRangeProcessing: true);
        });

        return group;
    }

    private static string SanitizeDownloadFileName(string? rawName)
    {
        var fileName = Path.GetFileName(rawName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(fileName))
        {
            return "artifact.bin";
        }

        var cleaned = new string(fileName.Where(c => !char.IsControl(c) && c is not '/' and not '\\').ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "artifact.bin" : cleaned;
    }
}
