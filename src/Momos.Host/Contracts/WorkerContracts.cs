using Momos.Host.Domain;

namespace Momos.Host.Contracts;

/// <summary>A Worker this Host has a key for. Everything but the name is null or empty until it has called in once.</summary>
public sealed record WorkerResponse(
    string Name,
    DateTimeOffset? LastSeenAt,
    string? Version,
    IReadOnlyList<string> Repositories,
    IReadOnlyList<string> Origins,
    IReadOnlyList<Guid> RunningRequestIds)
{
    public static WorkerResponse From(string name, WorkerNode? worker, IReadOnlyList<Guid> running) => new(
        name, worker?.LastSeenAt, worker?.Version, worker?.Repositories ?? [], worker?.Origins ?? [], running);
}
