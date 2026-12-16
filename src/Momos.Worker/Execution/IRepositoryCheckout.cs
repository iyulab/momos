namespace Momos.Worker.Execution;

/// <summary>
/// Puts a repository into a session's workspace, at its workspace root, before the agent's first
/// turn. How it gets there depends on what the sandbox can reach; what is there afterwards does not.
/// </summary>
public interface IRepositoryCheckout
{
    /// <summary>
    /// Checks <paramref name="repositoryUrl"/> out, at <paramref name="commitRef"/> when one is given
    /// and at the default branch otherwise.
    /// </summary>
    /// <exception cref="RunFailedException">The repository or the ref could not be checked out.</exception>
    Task CheckOutAsync(
        ExecutionSessionHandle session,
        string repositoryUrl,
        string? commitRef,
        CancellationToken cancellationToken = default);
}
