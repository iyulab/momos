namespace Momos.Host.Domain;

/// <summary>
/// What a Worker last said about itself, by the name its key is configured under. Current state, not
/// history: which Worker ran a request is on the request (<see cref="InspectionRequest.ClaimedBy"/>).
/// </summary>
public sealed class WorkerNode
{
    public required string Name { get; init; }
    public required string Version { get; set; }
    public required int ProtocolVersion { get; set; }

    /// <summary>Repositories it has a credential for: a URL, or everything under one that ends with a slash.</summary>
    public List<string> Repositories { get; set; } = [];

    /// <summary>Origins of deployed applications it may open in a browser.</summary>
    public List<string> Origins { get; set; } = [];

    /// <summary>Its last claim-next or heartbeat.</summary>
    public required DateTimeOffset LastSeenAt { get; set; }

    /// <summary>
    /// How much of what a request may need this Worker brings. What a repository really needs is not known
    /// here — a public one needs no credential — so this only ranks Workers against each other. Reaching the
    /// repository outweighs the browser: without the one a run fails, without the other it sees less.
    /// </summary>
    public int Fitness(InspectionRequestKind kind, string? repositoryUrl, string? deploymentUrl) =>
        (repositoryUrl is not null && Repositories.Exists(entry => Covers(entry, repositoryUrl)) ? 2 : 0)
        + (kind == InspectionRequestKind.Inspection && OriginOf(deploymentUrl) is { } origin
            && Origins.Exists(o => OriginOf(o) == origin) ? 1 : 0);

    private static bool Covers(string entry, string repositoryUrl) =>
        entry.EndsWith('/')
            ? repositoryUrl.StartsWith(entry, StringComparison.OrdinalIgnoreCase)
            : string.Equals(WithoutGitSuffix(entry), WithoutGitSuffix(repositoryUrl), StringComparison.OrdinalIgnoreCase);

    private static string WithoutGitSuffix(string url) =>
        url.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? url[..^4] : url;

    private static string? OriginOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.GetLeftPart(UriPartial.Authority).ToLowerInvariant() : null;
}
