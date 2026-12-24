using Momos.Host.Contracts;
using Momos.Host.Data;
using Momos.Host.Knowledge;
using Momos.Host.Security;

namespace Momos.Host.Endpoints;

public static class KnowledgeEndpoints
{
    public static IEndpointRouteBuilder MapKnowledgeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/projects/{projectId:guid}/knowledge/documents", async (
            Guid projectId, RegisterKnowledgeDocumentRequest request,
            MomosDbContext db, IKnowledgeIndex knowledgeIndex, CancellationToken cancellationToken) =>
        {
            var project = await db.Projects.FindAsync([projectId], cancellationToken);
            if (project is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Project not found.");
            }

            if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Content))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["request"] = ["Title and Content must hold text."],
                });
            }

            var documentId = $"doc:{Guid.NewGuid()}";
            await knowledgeIndex.IndexAsync(
                request.Content,
                documentId,
                new Dictionary<string, object>
                {
                    ["ProjectId"] = projectId.ToString(),
                    ["SourceType"] = "document",
                    ["Title"] = request.Title,
                },
                cancellationToken);

            // No Location: there is no route that reads a single document back, and pointing a
            // client at one would only produce a 404.
            return Results.Created((string?)null, new RegisterKnowledgeDocumentResponse(documentId));
        })
            .WithName("RegisterKnowledgeDocument")
            .RequireProjectAccess()
            .Produces<RegisterKnowledgeDocumentResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/projects/{projectId:guid}/knowledge/query", async (
            Guid projectId, QueryKnowledgeRequest request,
            MomosDbContext db, IKnowledgeIndex knowledgeIndex, CancellationToken cancellationToken) =>
        {
            var project = await db.Projects.FindAsync([projectId], cancellationToken);
            if (project is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Project not found.");
            }

            var hits = await knowledgeIndex.SearchAsync(
                request.Query,
                new Dictionary<string, object> { ["ProjectId"] = projectId.ToString() },
                request.MaxResults,
                cancellationToken);

            return Results.Ok(new QueryKnowledgeResponse(
                hits.Select(h => new KnowledgeSnippet(h.Content, h.Score)).ToList()));
        })
            .WithName("QueryProjectKnowledge")
            .RequireProjectAccess(allowWorker: true)
            .Produces<QueryKnowledgeResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return app;
    }
}
