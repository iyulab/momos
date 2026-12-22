using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Momos.Host.Contracts;
using Momos.Host.Data;
using Momos.Host.Domain;
using Momos.Host.Security;

namespace Momos.Host.Endpoints;

public static class WorkerEndpoints
{
    public static IEndpointRouteBuilder MapWorkerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/workers", async (MomosDbContext db, IOptions<WorkerAuthOptions> auth, CancellationToken cancellationToken) =>
        {
            var seen = await db.Workers.ToDictionaryAsync(w => w.Name, StringComparer.Ordinal, cancellationToken);
            var running = (await db.InspectionRequests
                    .Where(r => r.Status == InspectionRequestStatus.Running && r.ClaimedBy != null)
                    .Select(r => new { r.Id, r.ClaimedBy })
                    .ToListAsync(cancellationToken))
                .ToLookup(r => r.ClaimedBy!, r => r.Id, StringComparer.Ordinal);

            // From the configuration, not the table: a Worker that never called in is what an operator looks
            // for here, and one whose key was taken away is no longer a Worker of this Host.
            return Results.Ok(auth.Value.Keys.Keys.Order(StringComparer.Ordinal)
                .Select(name => WorkerResponse.From(name, seen.GetValueOrDefault(name), [.. running[name]]))
                .ToList());
        })
            .WithName("ListWorkers")
            .RequireOperator()
            .Produces<List<WorkerResponse>>();

        return app;
    }
}
