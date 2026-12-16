using Microsoft.EntityFrameworkCore;
using Momos.Host.Contracts;
using Momos.Host.Data;
using Momos.Host.Domain;
using Momos.Host.Security;

namespace Momos.Host.Endpoints;

public static class IntegrationClientEndpoints
{
    public static IEndpointRouteBuilder MapIntegrationClientEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/integration-clients", async (
            CreateIntegrationClientRequest request, MomosDbContext db, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return Invalid("name", "Name is required.");
            }

            var projectIds = (request.ProjectIds ?? []).Distinct().ToList();
            if (await UnknownProjectsAsync(db, projectIds, cancellationToken) is { } unknown)
            {
                return unknown;
            }

            var token = IntegrationTokens.Generate();
            var now = timeProvider.GetUtcNow();
            var client = new IntegrationClient
            {
                Name = request.Name,
                TokenHash = IntegrationTokens.Hash(token),
                TokenIssuedAt = now,
                CreatedAt = now,
            };
            client.Projects.AddRange(projectIds.Select(id => new IntegrationClientProject { IntegrationClientId = client.Id, ProjectId = id }));
            db.IntegrationClients.Add(client);
            await db.SaveChangesAsync(cancellationToken);

            return Results.Created(
                $"/integration-clients/{client.Id}",
                new IssuedIntegrationClientResponse(IntegrationClientResponse.FromEntity(client), token));
        })
            .WithName("CreateIntegrationClient")
            .RequireOperator()
            .Produces<IssuedIntegrationClientResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem();

        app.MapGet("/integration-clients", async (MomosDbContext db, CancellationToken cancellationToken) =>
        {
            var clients = await db.IntegrationClients.AsNoTracking()
                .Include(c => c.Projects)
                .OrderBy(c => c.CreatedAt)
                .ToListAsync(cancellationToken);
            return Results.Ok(clients.Select(IntegrationClientResponse.FromEntity));
        })
            .WithName("ListIntegrationClients")
            .RequireOperator()
            .Produces<IReadOnlyList<IntegrationClientResponse>>();

        app.MapPut("/integration-clients/{id:guid}/projects", async (
            Guid id, SetIntegrationClientProjectsRequest request, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            if (request.ProjectIds is null)
            {
                return Invalid("projectIds", "ProjectIds is required. Send an empty list to withdraw every project.");
            }

            var client = await db.IntegrationClients.Include(c => c.Projects).SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
            if (client is null)
            {
                return NotFound();
            }

            var projectIds = request.ProjectIds.Distinct().ToList();
            if (await UnknownProjectsAsync(db, projectIds, cancellationToken) is { } unknown)
            {
                return unknown;
            }

            client.Projects.RemoveAll(p => !projectIds.Contains(p.ProjectId));
            client.Projects.AddRange(projectIds
                .Except(client.Projects.Select(p => p.ProjectId).ToList())
                .Select(projectId => new IntegrationClientProject { IntegrationClientId = id, ProjectId = projectId }));
            await db.SaveChangesAsync(cancellationToken);

            return Results.Ok(IntegrationClientResponse.FromEntity(client));
        })
            .WithName("SetIntegrationClientProjects")
            .RequireOperator()
            .Produces<IntegrationClientResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesValidationProblem();

        app.MapPost("/integration-clients/{id:guid}/token", async (
            Guid id, MomosDbContext db, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var client = await db.IntegrationClients.Include(c => c.Projects).SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
            if (client is null)
            {
                return NotFound();
            }

            var token = IntegrationTokens.Generate();
            client.TokenHash = IntegrationTokens.Hash(token);
            client.TokenIssuedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);

            return Results.Ok(new IssuedIntegrationClientResponse(IntegrationClientResponse.FromEntity(client), token));
        })
            .WithName("ReissueIntegrationClientToken")
            .RequireOperator()
            .Produces<IssuedIntegrationClientResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapDelete("/integration-clients/{id:guid}", async (Guid id, MomosDbContext db, CancellationToken cancellationToken) =>
            await db.IntegrationClients.Where(c => c.Id == id).ExecuteDeleteAsync(cancellationToken) == 0
                ? NotFound()
                : Results.NoContent())
            .WithName("DeleteIntegrationClient")
            .RequireOperator()
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult?> UnknownProjectsAsync(MomosDbContext db, List<Guid> projectIds, CancellationToken cancellationToken)
    {
        var known = await db.Projects.Where(p => projectIds.Contains(p.Id)).Select(p => p.Id).ToListAsync(cancellationToken);
        var unknown = projectIds.Except(known).ToList();
        return unknown.Count == 0 ? null : Invalid("projectIds", $"No such project: {string.Join(", ", unknown)}.");
    }

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    private static IResult NotFound() =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Integration client not found.");
}
