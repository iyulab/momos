using Microsoft.Extensions.Logging;

namespace Momos.Worker.Execution;

/// <summary>
/// Clones inside the sandbox, for a sandbox that reaches the repository's host. The sandbox holds no
/// credentials of its own; a private repository is read with the Worker machine's credential for its
/// host, handed to this one command (see <see cref="GitCloneCommand"/>).
/// </summary>
public sealed class SandboxCloneCheckout(
    IExecutionRuntimeProvider runtime,
    IGitCredentialSource gitCredentials,
    ILogger<SandboxCloneCheckout> logger) : IRepositoryCheckout
{
    public async Task CheckOutAsync(
        ExecutionSessionHandle session,
        string repositoryUrl,
        string? commitRef,
        CancellationToken cancellationToken = default)
    {
        var credential = await gitCredentials.GetAsync(repositoryUrl, cancellationToken);
        logger.LogInformation(
            "Cloning {RepositoryUrl} in session {SessionId} {CredentialUse}",
            repositoryUrl, session.SessionId, GitCloneCommand.DescribeUse(credential));
        var clone = await runtime.ExecuteAsync(session, GitCloneCommand.Create(repositoryUrl, credential), cancellationToken);
        if (!clone.Success)
        {
            throw GitCloneCommand.Failure(repositoryUrl, clone.Error, credential);
        }

        await CommitCheckout.SwitchToAsync(runtime, session, commitRef, cancellationToken);
    }
}

/// <summary>Moves a checked-out repository to the commit a request names.</summary>
internal static class CommitCheckout
{
    public static async Task<string> HeadAsync(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session, CancellationToken cancellationToken)
    {
        var head = await runtime.ExecuteAsync(session, new ExecutionCommand("git", ["rev-parse", "HEAD"]), cancellationToken);
        return head.Success && !string.IsNullOrWhiteSpace(head.Output)
            ? head.Output.Trim()
            : throw new InvalidOperationException($"The checked-out commit could not be read: {head.Error}");
    }

    public static async Task SwitchToAsync(
        IExecutionRuntimeProvider runtime, ExecutionSessionHandle session, string? commitRef, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(commitRef))
        {
            return;
        }

        // "--detach" (not "--") pins the following token as the ref to switch HEAD
        // to — checkout's own "--" instead means "the rest are pathspecs", which
        // would restore a path named after the ref rather than move HEAD.
        // Reject a leading "-" up front so a CommitRef value cannot be smuggled in
        // as a git flag (same defensive posture as the clone command).
        if (commitRef.StartsWith('-'))
        {
            throw new RunFailedException($"Invalid commit ref: {commitRef}", FailureCause.TargetRepository);
        }

        var checkout = await runtime.ExecuteAsync(
            session, new ExecutionCommand("git", ["checkout", "--detach", commitRef]), cancellationToken);
        if (!checkout.Success)
        {
            throw new RunFailedException($"Failed to check out commit {commitRef}: {checkout.Error}", FailureCause.TargetRepository);
        }
    }
}
