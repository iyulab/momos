using Momos.Worker.Execution;

namespace Momos.Worker.Tests.Execution;

/// <summary>A checkout that is there at once, or fails as told.</summary>
public sealed class FakeRepositoryCheckout : IRepositoryCheckout
{
    public List<(string RepositoryUrl, string? CommitRef)> Requested { get; } = [];

    public Exception? Failure { get; init; }

    public Task CheckOutAsync(
        ExecutionSessionHandle session, string repositoryUrl, string? commitRef, CancellationToken cancellationToken = default)
    {
        Requested.Add((repositoryUrl, commitRef));
        return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
    }
}
