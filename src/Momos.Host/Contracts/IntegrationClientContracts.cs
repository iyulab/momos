using Momos.Host.Domain;

namespace Momos.Host.Contracts;

public sealed record CreateIntegrationClientRequest(string Name, IReadOnlyList<Guid>? ProjectIds = null);

public sealed record SetIntegrationClientProjectsRequest(IReadOnlyList<Guid> ProjectIds);

public sealed record IntegrationClientResponse(
    Guid Id, string Name, IReadOnlyList<Guid> ProjectIds, DateTimeOffset CreatedAt, DateTimeOffset TokenIssuedAt)
{
    public static IntegrationClientResponse FromEntity(IntegrationClient client) => new(
        client.Id, client.Name, [.. client.Projects.Select(p => p.ProjectId).Order()], client.CreatedAt, client.TokenIssuedAt);
}

/// <summary>The only response that carries a token. It cannot be read again — only replaced.</summary>
public sealed record IssuedIntegrationClientResponse(IntegrationClientResponse Client, string Token);
