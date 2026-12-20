using System.Text;
using Microsoft.EntityFrameworkCore;
using QDock.Api.Services;
using QDock.Core.Domain;
using QDock.Core.Orchestration;
using QDock.Core.Persistence;

namespace QDock.Api.Endpoints;

public sealed record CreateBuildJobRequest(
    string TemplateId,
    string Command,
    string? SourcePath = null,
    int? CpuCores = null,
    long? MemoryMb = null
);

public static class BuildEndpoints
{
    private const int DefaultLogTailLines = 2000;
    private const int MaxLogTailLines = 10000;

    public static RouteGroupBuilder MapBuildEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/builds");

        group.MapPost("/", async (
            CreateBuildJobRequest req,
            BuildJobService buildJobService,
            CancellationToken ct) =>
        {
            var result = await buildJobService.SubmitAsync(
                new SubmitBuildJobCommand(
                    req.TemplateId,
                    req.Command,
                    req.SourcePath,
                    req.CpuCores,
                    req.MemoryMb),
                ct);

            if (!result.Succeeded)
            {
                return result.ErrorKind == BuildSubmissionErrorKind.NotFound
                    ? Results.NotFound(new { error = result.Error })
                    : Results.BadRequest(new { error = result.Error });
            }

            var job = result.Job!;
            return Results.Accepted(
                $"/api/builds/{job.Id}",
                BuildJobResponse.From(job, artifactCount: 0, template: result.Template));
        });

        group.MapGet("/", async (BuildJobStatus? status, QDockDbContext db, CancellationToken ct) =>
        {
            var query = db.BuildJobs
                .AsNoTracking()
                .Include(j => j.Template)
                .AsQueryable();

            if (status.HasValue)
            {
                query = query.Where(j => j.Status == status.Value);
            }

            var jobs = await query
                .OrderByDescending(j => j.StartedAt)
                .Select(j => new
                {
                    Job = j,
                    ArtifactCount = j.Artifacts.Count
                })
                .ToListAsync(ct);

            return Results.Ok(jobs.Select(x => BuildJobResponse.From(x.Job, x.ArtifactCount)).ToList());
        });

        group.MapGet("/{id}", async (string id, QDockDbContext db, CancellationToken ct) =>
        {
            var job = await db.BuildJobs
                .AsNoTracking()
                .Include(j => j.Template)
                .Include(j => j.Artifacts)
                .FirstOrDefaultAsync(j => j.Id == id, ct);

            if (job is null)
            {
                return Results.NotFound(new { error = $"Build job '{id}' not found." });
            }

            var artifacts = job.Artifacts
                .OrderBy(a => a.RelativePath, StringComparer.Ordinal)
                .Select(ArtifactResponse.From)
                .ToList();

            return Results.Ok(BuildJobResponse.From(job, artifacts.Count, artifacts: artifacts));
        });

        group.MapGet("/{id}/logs", async (
            string id,
            int? tail,
            QDockDbContext db,
            WorkspaceArtifactService artifactService,
            CancellationToken ct) =>
        {
            var job = await db.BuildJobs
                .AsNoTracking()
                .Where(j => j.Id == id)
                .Select(j => new { j.Id, j.Status, j.LogFilePath })
                .FirstOrDefaultAsync(ct);

            if (job is null)
            {
                return Results.NotFound(new { error = $"Build job '{id}' not found." });
            }

            if (!artifactService.TryResolveLogFilePath(job.LogFilePath, job.Id, out var logPath))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!File.Exists(logPath))
            {
                return Results.Ok(new BuildLogsResponse(job.Id, job.Status, [], Truncated: false));
            }

            var maxLines = Math.Clamp(tail ?? DefaultLogTailLines, 1, MaxLogTailLines);
            var (lines, truncated) = await ReadTailLinesAsync(logPath, maxLines, ct);

            return Results.Ok(new BuildLogsResponse(job.Id, job.Status, lines, truncated));
        });

        group.MapPost("/{id}/cancel", async (
            string id,
            BuildJobService buildJobService,
            CancellationToken ct) =>
        {
            var outcome = await buildJobService.CancelAsync(id, ct);
            return outcome switch
            {
                BuildCancelResult.NotFound => Results.NotFound(new { error = $"Build job '{id}' not found." }),
                BuildCancelResult.AlreadyFinished => Results.Conflict(new { error = $"Build job '{id}' has already finished." }),
                _ => Results.Accepted($"/api/builds/{id}", new { id, message = "Cancellation requested." })
            };
        });

        return group;
    }

    private static async Task<(IReadOnlyList<string> Lines, bool Truncated)> ReadTailLinesAsync(
        string logPath,
        int maxLines,
        CancellationToken ct)
    {
        var window = new Queue<string>(Math.Min(maxLines, 256));
        var truncated = false;

        await using var stream = new FileStream(
            logPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 16 * 1024,
            useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (window.Count == maxLines)
            {
                window.Dequeue();
                truncated = true;
            }

            window.Enqueue(line);
        }

        return (window.ToArray(), truncated);
    }
}
