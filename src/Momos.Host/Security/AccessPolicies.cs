using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Momos.Host.Data;

namespace Momos.Host.Security;

public static class CallerRoles
{
    public const string Operator = "operator";
    public const string Worker = "worker";
    public const string IntegrationClient = "integration-client";
}

/// <summary>What a route's id names, so the project behind it can be found.</summary>
public enum ProjectResource
{
    Project,
    Request,
    Checkup,
}

/// <summary>
/// Who may call which route. Every route states its access; one that states none is refused, so a new
/// endpoint cannot open the Host by omission.
/// </summary>
public static class AccessPolicies
{
    public static IServiceCollection AddHostAccess(this IServiceCollection services)
    {
        services
            .AddAuthentication(BearerKeyAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, BearerKeyAuthenticationHandler>(BearerKeyAuthenticationHandler.SchemeName, null);
        services.AddScoped<IAuthorizationHandler, ProjectAccessHandler>();
        // A path that matches no route still falls through to 404.
        services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder()
            .RequireAssertion(context => context.Resource is HttpContext http && http.GetEndpoint() is null)
            .Build());
        return services;
    }

    public static RouteHandlerBuilder RequireOperator(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(policy => policy.RequireRole(CallerRoles.Operator)).Refusals();

    public static RouteHandlerBuilder RequireWorker(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(policy => policy.RequireRole(CallerRoles.Worker)).Refusals();

    public static RouteHandlerBuilder RequireIntegrationCaller(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(policy => policy.RequireRole(CallerRoles.Operator, CallerRoles.IntegrationClient)).Refusals();

    /// <summary>Open to the operator and to integration clients granted the project the route's id belongs to.</summary>
    /// <param name="route">The route to guard.</param>
    /// <param name="resource">What the route's id names.</param>
    /// <param name="allowWorker">Set on the reads a Worker needs to carry out a claimed request.</param>
    public static RouteHandlerBuilder RequireProjectAccess(
        this RouteHandlerBuilder route, ProjectResource resource = ProjectResource.Project, bool allowWorker = false) =>
        route.RequireAuthorization(policy => policy
            .RequireAuthenticatedUser()
            .AddRequirements(new ProjectAccessRequirement(resource, allowWorker))).Refusals();

    private static RouteHandlerBuilder Refusals(this RouteHandlerBuilder route) => route
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden);
}

public sealed record ProjectAccessRequirement(ProjectResource Resource, bool AllowWorker) : IAuthorizationRequirement;

/// <summary>
/// Refuses a client the same way whether the resource belongs to another project or does not exist,
/// so a refusal never reveals which ids are real.
/// </summary>
public sealed class ProjectAccessHandler(MomosDbContext db) : AuthorizationHandler<ProjectAccessRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ProjectAccessRequirement requirement)
    {
        if (context.User.IsInRole(CallerRoles.Operator)
            || (requirement.AllowWorker && context.User.IsInRole(CallerRoles.Worker)))
        {
            context.Succeed(requirement);
            return;
        }

        if (!context.User.IsInRole(CallerRoles.IntegrationClient) || context.Resource is not HttpContext http)
        {
            return;
        }

        var clientId = Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        if (!Guid.TryParse((http.GetRouteValue("projectId") ?? http.GetRouteValue("id"))?.ToString(), out var id))
        {
            return;
        }

        var grants = db.IntegrationClientProjects.Where(g => g.IntegrationClientId == clientId);
        var granted = requirement.Resource switch
        {
            ProjectResource.Project => grants.Where(g => g.ProjectId == id),
            ProjectResource.Request => grants.Where(g => db.InspectionRequests.Any(r => r.Id == id && r.ProjectId == g.ProjectId)),
            ProjectResource.Checkup => grants.Where(g => db.Checkups.Any(c => c.Id == id && c.ProjectId == g.ProjectId)),
            _ => throw new InvalidOperationException($"Unknown project resource {requirement.Resource}."),
        };
        if (await granted.AnyAsync(http.RequestAborted))
        {
            context.Succeed(requirement);
        }
    }
}
