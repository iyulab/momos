using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Momos.Host.Contracts;
using Momos.Host.Data;
using Momos.Host.Domain;
using Momos.Host.Security;

namespace Momos.Host.Endpoints;

public static class InspectionRequestEndpoints
{
    public static IEndpointRouteBuilder MapInspectionRequestEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/projects/{projectId:guid}/inspection-requests", async (Guid projectId, CreateInspectionRequestRequest? request, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            var project = await db.Projects.FindAsync([projectId], cancellationToken);
            if (project is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Project not found.");
            }

            var commitRef = (request?.CommitRef).TrimmedOrNull();
            if (commitRef is not null && string.IsNullOrEmpty(project.RepositoryUrl))
            {
                // A CommitRef only means something once the Worker clones RepositoryUrl and
                // checks it out (PullExecutionBackgroundService) — without a RepositoryUrl
                // there's nothing to check the ref out of, so this is a caller mistake to
                // reject now rather than a value to silently ignore at run time.
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "CommitRef requires the project to have a RepositoryUrl.");
            }

            var inspectionRequest = new InspectionRequest
            {
                ProjectId = projectId,
                Focus = (request?.Focus).TrimmedOrNull(),
                CommitRef = commitRef,
            };

            db.InspectionRequests.Add(inspectionRequest);
            await db.SaveChangesAsync(cancellationToken);

            var response = InspectionRequestResponse.FromEntity(inspectionRequest);
            return Results.Created($"/inspection-requests/{inspectionRequest.Id}", response);
        })
            .WithName("CreateInspectionRequest")
            .RequireProjectAccess()
            .Produces<InspectionRequestResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapGet("/inspection-requests/{id:guid}", async (Guid id, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            var inspectionRequest = await db.InspectionRequests.FindAsync([id], cancellationToken);
            return inspectionRequest is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Inspection request not found.")
                : Results.Ok(InspectionRequestResponse.FromEntity(inspectionRequest));
        })
            .WithName("GetInspectionRequest")
            .RequireProjectAccess(ProjectResource.Request)
            .Produces<InspectionRequestResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapPost("/inspection-requests/claim-next", async (
            ClaimNextRequest claimRequest, ClaimsPrincipal caller, MomosDbContext db, IOptions<InspectionClaimOptions> claimOptions,
            IOptions<WorkerCompatibilityOptions> compatOptions, IOptions<WorkerAuthOptions> workerAuth, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var compat = compatOptions.Value;
            var name = caller.WorkerName();
            await db.RecordWorkerAsync(name, claimRequest, timeProvider.GetUtcNow(), cancellationToken);
            if (claimRequest.ProtocolVersion < compat.MinSupportedProtocolVersion)
            {
                // A version-mismatched Worker can't safely interpret what claim-next would hand
                // it, so it gets no work — only the update signal that tells it to stop asking
                // until it's upgraded.
                return Results.Ok(new ClaimNextResponse(Request: null, UpdateRequired: true, compat.RecommendedWorkerVersion));
            }

            var recommendedHint = claimRequest.WorkerVersion == compat.RecommendedWorkerVersion ? null : compat.RecommendedWorkerVersion;

            // A request is eligible when it's Pending, or when it's Running but was claimed
            // or last renewed by a heartbeat before the reclaim cutoff — its worker is presumed gone.
            // A request reclaimed too early can end up running twice, but only the Worker that
            // holds the latest claim can end it.
            var reclaimCutoff = timeProvider.GetUtcNow() - claimOptions.Value.ReclaimTimeout;
            var maxClaims = claimOptions.Value.MaxClaims;

            // A request that has used up its claims and whose last claim has also gone stale will
            // not be handed out again; it ends here, so whatever waits on it (a checkup) can end.
            var exhausted = await db.InspectionRequests
                .Where(r => r.Status == InspectionRequestStatus.Running && r.ClaimedAt < reclaimCutoff && r.ClaimCount >= maxClaims)
                .Select(r => new { r.Id, r.ClaimedAt })
                .ToListAsync(cancellationToken);
            foreach (var abandoned in exhausted)
            {
                var reason = $"Abandoned after {maxClaims} attempts: the Worker running it stopped reporting each time.";
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var failed = await db.InspectionRequests
                    .Where(r => r.Id == abandoned.Id && r.Status == InspectionRequestStatus.Running && r.ClaimedAt == abandoned.ClaimedAt)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(r => r.Status, InspectionRequestStatus.Failed)
                        .SetProperty(r => r.FailureReason, reason)
                        .SetProperty(r => r.FailureCause, FailureCause.Environment), cancellationToken);
                if (failed == 1)
                {
                    var request = await db.InspectionRequests.FindAsync([abandoned.Id], cancellationToken);
                    await db.Entry(request!).ReloadAsync(cancellationToken);
                    await CheckupProgress.OnRequestFailedAsync(db, request!, reason, timeProvider, cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
            }

            // Another Worker may reach what this one cannot. It gets those requests as long as it lives;
            // a request nobody is better placed for goes to whoever asks first.
            var workers = await db.Workers.AsNoTracking()
                .Where(w => w.Name == name || (w.LastSeenAt >= reclaimCutoff && w.ProtocolVersion >= compat.MinSupportedProtocolVersion))
                .ToListAsync(cancellationToken);
            var self = workers.Single(w => w.Name == name);
            var others = workers.FindAll(w => w != self && workerAuth.Value.Keys.ContainsKey(w.Name));

            // Conditional ExecuteUpdate (not a read-then-write) so the eligibility recheck and
            // the transition to Running happen as one statement — under PostgreSQL's default
            // READ COMMITTED isolation, ExecuteUpdate re-evaluates the WHERE predicate against
            // the current row before applying, so a second concurrent claim against the same row
            // affects zero rows instead of double-claiming it. If that happens, retry against
            // whatever is left.
            while (true)
            {
                // Which are eligible and in what order the database decides; who is best placed is
                // decided here, from the oldest on, so the queue is read only as far as it has to be.
                var waiting = db.InspectionRequests
                    .Where(r => r.Status == InspectionRequestStatus.Pending
                        || (r.Status == InspectionRequestStatus.Running && r.ClaimedAt < reclaimCutoff && r.ClaimCount < maxClaims))
                    .Join(db.Projects, r => r.ProjectId, p => p.Id,
                        (r, p) => new { r.Id, r.SubmittedAt, r.Status, r.ClaimedAt, r.Kind, p.RepositoryUrl, p.DeploymentUrl })
                    .OrderBy(r => r.SubmittedAt)
                    .AsAsyncEnumerable();
                var candidate = await waiting.FirstOrDefaultAsync(
                    r => others.TrueForAll(o =>
                        o.Fitness(r.Kind, r.RepositoryUrl, r.DeploymentUrl) <= self.Fitness(r.Kind, r.RepositoryUrl, r.DeploymentUrl)),
                    cancellationToken);

                if (candidate is null)
                {
                    return Results.Ok(new ClaimNextResponse(Request: null, UpdateRequired: false, recommendedHint));
                }

                var claimedAt = timeProvider.GetUtcNow();

                // Guards on the exact (Status, ClaimedAt) observed above — a reclaim leaves
                // Status at Running (unlike the one-way Pending→Running transition), so Status
                // alone isn't a strong enough guard here; this is a compare-and-swap on both so
                // a second concurrent claim of the same reclaim-eligible row affects zero rows.
                var claimed = await db.InspectionRequests
                    .Where(r => r.Id == candidate.Id && r.Status == candidate.Status && r.ClaimedAt == candidate.ClaimedAt)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(r => r.Status, InspectionRequestStatus.Running)
                            .SetProperty(r => r.ClaimedAt, claimedAt)
                            .SetProperty(r => r.ClaimedBy, name)
                            .SetProperty(r => r.ClaimCount, r => r.ClaimCount + 1),
                        cancellationToken);

                if (claimed == 0)
                {
                    continue;
                }

                var inspectionRequest = await db.InspectionRequests.FindAsync([candidate.Id], cancellationToken);
                return Results.Ok(new ClaimNextResponse(InspectionRequestResponse.FromEntity(inspectionRequest!), UpdateRequired: false, recommendedHint));
            }
        })
            .WithName("ClaimNextInspectionRequest")
            .RequireWorker()
            .Produces<ClaimNextResponse>()
            .Produces(StatusCodes.Status401Unauthorized);

        // The lease renewal: a Worker still working on a request says so, which moves ClaimedAt
        // forward, so a slow but live run is not reclaimed after ReclaimTimeout. A 409 tells the Worker
        // to stop: the request ended elsewhere, or was handed out again.
        app.MapPost("/inspection-requests/{id:guid}/heartbeat", async (
            Guid id, int claim, ClaimsPrincipal caller, MomosDbContext db, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var name = caller.WorkerName();
            var now = timeProvider.GetUtcNow();
            await db.Workers.Where(w => w.Name == name).ExecuteUpdateAsync(setters => setters.SetProperty(w => w.LastSeenAt, now), cancellationToken);
            var renewed = await db.InspectionRequests
                .Where(r => r.Id == id && r.Status == InspectionRequestStatus.Running && r.ClaimedBy == name && r.ClaimCount == claim)
                .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.ClaimedAt, now), cancellationToken);
            if (renewed == 1)
            {
                return Results.NoContent();
            }

            return await db.InspectionRequests.Where(r => r.Id == id).Select(r => (InspectionRequestStatus?)r.Status).SingleOrDefaultAsync(cancellationToken) switch
            {
                null => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Inspection request not found."),
                InspectionRequestStatus.Running => WorkerClaims.Lost(),
                _ => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Invalid status transition.", detail: "Only a Running inspection request can be renewed."),
            };
        })
            .WithName("HeartbeatInspectionRequest")
            .RequireWorker()
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized);

        app.MapPost("/inspection-requests/{id:guid}/fail", async (Guid id, int claim, ClaimsPrincipal caller, FailInspectionRequestRequest request, MomosDbContext db, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            // Locked before its status is read: a request whose lease ran out can be finished by two
            // Workers at the same moment, and only the first may end it.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var inspectionRequest = await db.LockInspectionRequestAsync(id, cancellationToken);
            if (inspectionRequest is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Inspection request not found.");
            }

            if (inspectionRequest.Status != InspectionRequestStatus.Running)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Invalid status transition.",
                    detail: $"Cannot fail an inspection request in status '{inspectionRequest.Status}'.");
            }

            if (inspectionRequest.RefuseUnlessHeldBy(caller, claim) is { } lost)
            {
                return lost;
            }

            // Added to the DbSet directly — see InspectionReportEndpoints' matching
            // comment for why inspectionRequest.ToolCalls.Add(...) alone would UPDATE
            // instead of INSERT here.
            for (var order = 0; order < request.ToolCalls.Count; order++)
            {
                var call = request.ToolCalls[order];
                db.ToolCalls.Add(new ToolCall
                {
                    InspectionRequestId = id,
                    Tool = call.Tool,
                    Summary = call.Summary,
                    Success = call.Success,
                    DurationMs = call.DurationMs,
                    Order = order,
                });
            }

            inspectionRequest.Status = InspectionRequestStatus.Failed;
            inspectionRequest.FailureReason = request.Reason;
            inspectionRequest.FailureCause = request.Cause;
            await CheckupProgress.OnRequestFailedAsync(db, inspectionRequest, request.Reason, timeProvider, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return Results.Ok(InspectionRequestResponse.FromEntity(inspectionRequest));
        })
            .WithName("FailInspectionRequest")
            .RequireWorker()
            .Produces<InspectionRequestResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized);

        return app;
    }

    // One statement, so that two calls under one name at the same moment cannot both insert it.
    private static Task RecordWorkerAsync(
        this MomosDbContext db, string name, ClaimNextRequest request, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Workers" ("Name", "Version", "ProtocolVersion", "Repositories", "Origins", "LastSeenAt")
            VALUES ({name}, {request.WorkerVersion}, {request.ProtocolVersion}, {request.Repositories?.ToArray() ?? []}, {request.Origins?.ToArray() ?? []}, {now})
            ON CONFLICT ("Name") DO UPDATE SET "Version" = EXCLUDED."Version", "ProtocolVersion" = EXCLUDED."ProtocolVersion",
                "Repositories" = EXCLUDED."Repositories", "Origins" = EXCLUDED."Origins", "LastSeenAt" = EXCLUDED."LastSeenAt"
            """, cancellationToken);
}
