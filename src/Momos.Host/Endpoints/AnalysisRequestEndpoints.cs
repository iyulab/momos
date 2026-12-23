using System.Security.Claims;
using Momos.Host.Contracts;
using Momos.Host.Data;
using Momos.Host.Domain;
using Momos.Host.Knowledge;
using Momos.Host.Security;

namespace Momos.Host.Endpoints;

public static class AnalysisRequestEndpoints
{
    public static IEndpointRouteBuilder MapAnalysisRequestEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/projects/{projectId:guid}/analysis-requests", async (
            Guid projectId, CreateAnalysisRequestRequest? request, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            var project = await db.Projects.FindAsync([projectId], cancellationToken);
            if (project is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Project not found.");
            }

            // A project model is extracted from the repository, so there is nothing to analyze
            // without one — reject now rather than claim work that can only fail.
            if (string.IsNullOrEmpty(project.RepositoryUrl))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Analysis requires the project to have a RepositoryUrl.");
            }

            var analysisRequest = new InspectionRequest
            {
                ProjectId = projectId,
                Kind = InspectionRequestKind.Analysis,
                CommitRef = (request?.CommitRef).TrimmedOrNull(),
            };
            db.InspectionRequests.Add(analysisRequest);
            await db.SaveChangesAsync(cancellationToken);

            return Results.Created($"/analysis-requests/{analysisRequest.Id}", InspectionRequestResponse.FromEntity(analysisRequest));
        })
            .WithName("CreateAnalysisRequest")
            .RequireProjectAccess()
            .Produces<InspectionRequestResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapGet("/analysis-requests/{id:guid}", async (Guid id, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            var analysisRequest = await db.InspectionRequests.FindAsync([id], cancellationToken);
            return analysisRequest is null || analysisRequest.Kind != InspectionRequestKind.Analysis
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Analysis request not found.")
                : Results.Ok(InspectionRequestResponse.FromEntity(analysisRequest));
        })
            .WithName("GetAnalysisRequest")
            .RequireProjectAccess(ProjectResource.Request)
            .Produces<InspectionRequestResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapPost("/analysis-requests/{id:guid}/model", async (
            Guid id, int claim, ClaimsPrincipal caller, SubmitProjectModelRequest request, MomosDbContext db, ModelProjectionSignal projection,
            TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            // Locked before its status is read: a request whose lease ran out can be finished by two
            // Workers at the same moment, and only the first may end it.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var analysisRequest = await db.LockInspectionRequestAsync(id, cancellationToken);
            if (analysisRequest is null || analysisRequest.Kind != InspectionRequestKind.Analysis)
            {
                return analysisRequest is null
                    ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Analysis request not found.")
                    : Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Wrong completion contract.",
                        detail: $"A request of kind {analysisRequest.Kind} does not complete with a project model.");
            }

            if (analysisRequest.Status != InspectionRequestStatus.Running)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Invalid status transition.",
                    detail: $"Cannot submit a model for an analysis request in status '{analysisRequest.Status}'.");
            }

            if (analysisRequest.RefuseUnlessHeldBy(caller, claim) is { } lost)
            {
                return lost;
            }

            var missing = request.MissingFields();
            if (missing.Count > 0)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["model"] = [.. missing] });
            }

            // The new version number and the verdicts it carries over both come from the latest
            // model, so two analyses of one project are recorded one after the other.
            await db.LockProjectAsync(analysisRequest.ProjectId, cancellationToken);
            var previous = await ProjectModelQueries.LatestAsync(db, analysisRequest.ProjectId, cancellationToken);
            var elements = request.ToElements();
            var model = new ProjectModel
            {
                ProjectId = analysisRequest.ProjectId,
                ModelVersion = (previous?.ModelVersion ?? 0) + 1,
                BaseCommit = request.BaseCommit,
                AnalysisRequestId = id,
                Coverage = elements.Coverage,
            };
            model.Components.AddRange(elements.Components);
            model.Relations.AddRange(elements.Relations);
            model.Patterns.AddRange(elements.Patterns);
            model.Decisions.AddRange(elements.Decisions);
            model.Intents.AddRange(elements.Intents);
            model.Flows.AddRange(elements.Flows);
            model.Invariants.AddRange(elements.Invariants);
            model.Outline.AddRange(elements.Outline);

            var priorByKey = previous?.Claims.ToDictionary(c => c.Key, StringComparer.Ordinal)
                ?? new Dictionary<string, ModelClaim>(StringComparer.Ordinal);
            foreach (var submitted in request.Claims)
            {
                var modelClaim = new ModelClaim
                {
                    ProjectModelId = model.Id,
                    Key = submitted.Key,
                    // MissingFields() has already rejected a claim without a tier, confidence or origin.
                    Tier = submitted.Tier!.Value,
                    Statement = submitted.Statement,
                    Evidence = submitted.Evidence.Select(e => e.ToDomain()).ToList(),
                    Confidence = submitted.Confidence!.Value,
                    Origin = submitted.Origin!.Value,
                };

                // A developer's verdict describes a statement, so it carries over only while the
                // re-analysis still says the same thing; a changed statement starts over as Proposed.
                if (priorByKey.TryGetValue(modelClaim.Key, out var prior) && prior.Statement == modelClaim.Statement)
                {
                    modelClaim.Status = prior.Status;
                    modelClaim.Correction = prior.Correction;
                    modelClaim.CorrectedAt = prior.CorrectedAt;
                }

                model.Claims.Add(modelClaim);
            }

            var errors = ClaimValidator.Validate(model.Claims.ToList(), elements);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["claims"] = [.. errors] });
            }

            db.ProjectModels.Add(model);
            analysisRequest.Status = InspectionRequestStatus.Completed;
            await CheckupProgress.OnModelSubmittedAsync(db, analysisRequest, model, timeProvider, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            // The knowledge index is derived from the stored model and filled in the background
            // (ModelProjectionService): answering only after it would tie the submit to the
            // index's speed, and a caller giving up would cut the projection short.
            projection.Notify();

            return Results.Created($"/projects/{model.ProjectId}/model", ProjectModelResponse.FromEntity(model));
        })
            .WithName("SubmitProjectModel")
            .RequireWorker()
            .Produces<ProjectModelResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized);

        return app;
    }
}
