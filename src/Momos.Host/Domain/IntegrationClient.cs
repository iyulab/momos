namespace Momos.Host.Domain;

/// <summary>
/// An external system — a CI pipeline, a dashboard, an agent — that calls the integration API with
/// its own token. It reaches only the projects it was granted, so a leaked token exposes those and
/// nothing else. A client that serves one repository simply has one grant.
/// </summary>
public sealed class IntegrationClient
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; set; }

    /// <summary>SHA-256 of the token. The token itself is returned once, when issued, and never stored.</summary>
    public required string TokenHash { get; set; }

    public DateTimeOffset TokenIssuedAt { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public List<IntegrationClientProject> Projects { get; init; } = [];
}

/// <summary>Grants one client access to one project.</summary>
public sealed class IntegrationClientProject
{
    public Guid IntegrationClientId { get; init; }
    public Guid ProjectId { get; init; }
}
