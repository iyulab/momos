using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Momos.Host.Contracts;
using Momos.Host.Data;
using Momos.Host.Domain;
using Momos.Host.Security;

namespace Momos.Host.Endpoints;

public static class ProjectEndpoints
{
    public static IEndpointRouteBuilder MapProjectEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/projects", async (CreateProjectRequest request, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name)
                || string.IsNullOrWhiteSpace(request.Purpose)
                || string.IsNullOrWhiteSpace(request.Vision)
                || string.IsNullOrWhiteSpace(request.Scope))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["request"] = ["Name, Purpose, Vision, and Scope are required."],
                });
            }

            var hasInstallerUri = !string.IsNullOrWhiteSpace(request.AppInstallerUri);
            var hasPlatform = !string.IsNullOrWhiteSpace(request.AppInstallPlatform);
            var hasLaunchCommand = !string.IsNullOrWhiteSpace(request.AppInstallLaunchCommand);
            if ((hasInstallerUri || hasPlatform || hasLaunchCommand)
                && !(hasInstallerUri && hasPlatform && hasLaunchCommand))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["request"] = ["AppInstallerUri, AppInstallPlatform, and AppInstallLaunchCommand must all be provided together, or all omitted."],
                });
            }

            if (!ReportLanguage.TryNormalize(request.ReportLanguage, out var language))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["reportLanguage"] = [$"Supported languages: {string.Join(", ", ReportLanguage.Supported.Order())}."],
                });
            }

            var project = new Project
            {
                Name = request.Name,
                RepositoryUrl = request.RepositoryUrl.TrimmedOrNull(),
                DeploymentUrl = request.DeploymentUrl.TrimmedOrNull(),
                AppInstallerUri = hasInstallerUri ? request.AppInstallerUri : null,
                AppInstallPlatform = hasPlatform ? request.AppInstallPlatform : null,
                AppInstallArgs = request.AppInstallArgs,
                AppInstallLaunchCommand = hasLaunchCommand ? request.AppInstallLaunchCommand : null,
                Purpose = request.Purpose,
                Vision = request.Vision,
                Scope = request.Scope,
                ReportLanguage = language,
            };

            db.Projects.Add(project);
            await db.SaveChangesAsync(cancellationToken);

            var response = ProjectResponse.FromEntity(project);
            return Results.Created($"/projects/{project.Id}", response);
        })
            .WithName("CreateProject")
            .RequireOperator()
            .Produces<ProjectResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem();

        app.MapGet("/projects", async (ClaimsPrincipal caller, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            var projects = db.Projects.AsNoTracking();
            if (caller.IsInRole(CallerRoles.IntegrationClient))
            {
                var clientId = Guid.Parse(caller.FindFirstValue(ClaimTypes.NameIdentifier)!);
                projects = projects.Where(p => db.IntegrationClientProjects.Any(g => g.IntegrationClientId == clientId && g.ProjectId == p.Id));
            }

            return Results.Ok((await projects.OrderBy(p => p.CreatedAt).ToListAsync(cancellationToken)).Select(ProjectResponse.FromEntity));
        })
            .WithName("ListProjects")
            .RequireIntegrationCaller()
            .Produces<IReadOnlyList<ProjectResponse>>();

        app.MapGet("/projects/{id:guid}", async (Guid id, MomosDbContext db, CancellationToken cancellationToken) =>
        {
            var project = await db.Projects.FindAsync([id], cancellationToken);
            return project is null
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Project not found.")
                : Results.Ok(ProjectResponse.FromEntity(project));
        })
            .WithName("GetProject")
            .RequireProjectAccess(allowWorker: true)
            .Produces<ProjectResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }
}
