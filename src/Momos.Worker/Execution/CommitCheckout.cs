namespace Momos.Worker.Execution;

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
