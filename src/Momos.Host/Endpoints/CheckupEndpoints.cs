using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Momos.Host.Contracts;
using Momos.Host.Data;
using Momos.Host.Domain;
using Momos.Host.Reporting;
using Momos.Host.Security;

namespace Momos.Host.Endpoints;

public static class CheckupEndpoints
{
    public static IEndpointRouteBuilder MapCheckupEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/projects/{projectId:guid}/checkups", async (
            Guid projectId, CreateCheckupRequest? request, MomosDbContext db, IOptions<ReportingOptions> reporting,
            CancellationToken cancellationToken) =>
        {
            var project = await db.Projects.FindAsync([projectId], cancellationToken);
            if (project is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Project not found.");
            }

            if (string.IsNullOrEmpty(project.RepositoryUrl))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A checkup requires the project to have a RepositoryUrl.");
            }

            if (!ReportLanguage.TryNormalize(request?.Language, out var requested))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["language"] = [$"Supported languages: {string.Join(", ", ReportLanguage.Supported.Order())}."],
                });
            }

            // The request names it, else the project, else this Host's default (validated at startup).
            var language = requested ?? project.ReportLanguage ?? reporting.Value.DefaultLanguage.Trim().ToLowerInvariant();
            var analysis = new InspectionRequest
            {
                ProjectId = projectId,
                Kind = InspectionRequestKind.Analysis,
                CommitRef = (request?.CommitRef).TrimmedOrNull(),
                Language = language,
            };
            var checkup = new Checkup { ProjectId = projectId, Language = language, CommitRef = (request?.CommitRef).TrimmedOrNull() };
            checkup.Exams.Add(new ExamRun { Program = ExamProgram.DesignAnalysis, RequestId = analysis.Id });
            var quality = new InspectionRequest
            {
                ProjectId = projectId,
                Kind = InspectionRequestKind.StaticQuality,
                CommitRef = analysis.CommitRef,
            };
            checkup.Exams.Add(new ExamRun { Program = ExamProgram.StaticQuality, RequestId = quality.Id });
            db.InspectionRequests.AddRange(analysis, quality);
            db.Checkups.Add(checkup);
            await db.SaveChangesAsync(cancellationToken);

            return Results.Created($"/checkups/{checkup.Id}", CheckupResponse.FromEntity(checkup, new Dictionary<Guid, int>(), new HashSet<Guid>()));
        })
            .WithName("CreateCheckup")
            .RequireProjectAccess()
            .Produces<CheckupResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapGet("/checkups/{id:guid}", async (Guid id, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            var checkup = await db.Checkups.Include(c => c.Exams).SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
            return checkup is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Checkup not found.")
                : Results.Ok((await ToResponsesAsync(db, [checkup], cancellationToken)).Single());
        })
            .WithName("GetCheckup")
            .RequireProjectAccess(ProjectResource.Checkup)
            .Produces<CheckupResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapGet("/projects/{projectId:guid}/checkups", async (Guid projectId, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            if (!await db.Projects.AnyAsync(p => p.Id == projectId, cancellationToken))
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Project not found.");
            }

            var checkups = await db.Checkups.Include(c => c.Exams)
                .Where(c => c.ProjectId == projectId)
                .OrderByDescending(c => c.CreatedAt)
                .ToListAsync(cancellationToken);
            return Results.Ok(await ToResponsesAsync(db, checkups, cancellationToken));
        })
            .WithName("ListCheckups")
            .RequireProjectAccess()
            .Produces<List<CheckupResponse>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapGet("/checkups/{id:guid}/report", async (Guid id, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            var checkup = await db.Checkups.AsNoTracking().AsSplitQuery()
                .Include(c => c.Exams).ThenInclude(e => e.Results)
                .Include(c => c.Exams).ThenInclude(e => e.FollowUps)
                .SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
            if (checkup is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Checkup not found.");
            }

            // The report is assembled from what every program produced; until the last one ends it
            // would describe a checkup that is not over.
            if (checkup.Status == CheckupStatus.Running)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The checkup is still running.");
            }

            var projectName = await db.Projects.Where(p => p.Id == checkup.ProjectId).Select(p => p.Name).SingleAsync(cancellationToken);

            // The model this checkup's design analysis produced — not the project's latest, which a
            // later analysis may have replaced.
            var modelId = checkup.Exams.FirstOrDefault(e => e.Program == ExamProgram.DesignAnalysis)?.ProjectModelId;
            var model = modelId is { } mid ? await ProjectModelQueries.ByIdAsync(db, mid, cancellationToken) : null;

            return Results.Ok(new CheckupReportResponse(
                checkup.Id,
                checkup.Language,
                CheckupReportRenderer.Render(projectName, checkup, model).Select(d => new ReportDocumentDto(d.Path, d.Content)).ToList()));
        })
            .WithName("GetCheckupReport")
            .RequireProjectAccess(ProjectResource.Checkup)
            .Produces<CheckupReportResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    private static async Task<List<CheckupResponse>> ToResponsesAsync(
        MomosDbContext db, IReadOnlyList<Checkup> checkups, CancellationToken cancellationToken)
    {
        var exams = checkups.SelectMany(c => c.Exams).ToList();
        var modelIds = exams.Select(e => e.ProjectModelId).OfType<Guid>().Distinct().ToList();
        var versions = await db.ProjectModels.Where(m => modelIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.ModelVersion, cancellationToken);

        // Any request past Pending counts as started: one that ended after the checkup was read is
        // shown as running, not as waiting again.
        var openRequests = exams.Where(e => e.Status == ExamRunStatus.Pending).Select(e => e.RequestId).ToList();
        var started = await db.InspectionRequests
            .Where(r => openRequests.Contains(r.Id) && r.Status != InspectionRequestStatus.Pending)
            .Select(r => r.Id)
            .ToHashSetAsync(cancellationToken);
        return checkups.Select(c => CheckupResponse.FromEntity(c, versions, started)).ToList();
    }
}
