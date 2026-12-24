using System.Security.Claims;
using Momos.Host.Contracts;
using Momos.Host.Data;
using Momos.Host.Domain;
using Momos.Host.Security;

namespace Momos.Host.Endpoints;

public static class ExamRequestEndpoints
{
    private const long MaxBodyBytes = 1024 * 1024;

    public static IEndpointRouteBuilder MapExamRequestEndpoints(this IEndpointRouteBuilder app)
    {
        // Two programs of one checkup are run at different times, perhaps by different Workers, while the
        // branch they check out moves on. The first to check out settles the commit for the others.
        app.MapPost("/inspection-requests/{id:guid}/commit", async (
            Guid id, int claim, ClaimsPrincipal caller, RequestCommit checkedOut, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            if (!SubmitExamResultsRequest.CommitId().IsMatch(checkedOut.Commit))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["commit"] = ["commit must be a full commit id."] });
            }

            var request = await db.InspectionRequests.FindAsync([id], cancellationToken);
            return request is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Inspection request not found.")
                : RefuseUnlessRunning(request, caller, claim)
                    ?? Results.Ok(new RequestCommit(await CheckupProgress.SettleCommitAsync(db, id, checkedOut.Commit, cancellationToken)));
        })
            .WithName("SettleRequestCommit")
            .RequireWorker()
            .Produces<RequestCommit>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized);

        app.MapPost("/exam-requests/{id:guid}/results", async (
            Guid id, int claim, ClaimsPrincipal caller, SubmitExamResultsRequest submitted, MomosDbContext db,
            TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            // Locked before its status is read, like every completion: only the first may end it.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var request = await db.LockInspectionRequestAsync(id, cancellationToken);
            if (request is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Exam request not found.");
            }

            if (await CheckupProgress.ExamOfAsync(db, id, cancellationToken) is not { } exam || request.Kind != InspectionRequestKind.StaticQuality)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Wrong completion contract.",
                    detail: $"A request of kind {request.Kind} does not complete with exam results.");
            }

            if (RefuseUnlessRunning(request, caller, claim) is { } refused)
            {
                return refused;
            }

            var errors = submitted.Errors(exam.Program).ToList();
            if (errors.Count == 0 && await CheckupProgress.SettleCommitAsync(db, id, submitted.BaseCommit, cancellationToken) is var settled && settled != submitted.BaseCommit)
            {
                errors.Add($"The checkup reads commit {settled}, not {submitted.BaseCommit}.");
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["results"] = [.. errors] });
            }

            request.Status = InspectionRequestStatus.Completed;
            await CheckupProgress.OnExamSubmittedAsync(db, exam, submitted.WithEveryAxis(exam.Program), timeProvider, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Results.Created($"/checkups/{exam.CheckupId}", null);
        })
            .WithName("SubmitExamResults")
            .RequireWorker()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxBodyBytes))
            .Produces(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized);

        return app;
    }

    private static IResult? RefuseUnlessRunning(InspectionRequest request, ClaimsPrincipal caller, int claim) =>
        request.Status == InspectionRequestStatus.Running
            ? request.RefuseUnlessHeldBy(caller, claim)
            : Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Invalid status transition.",
                detail: $"The request is in status '{request.Status}'.");
}
