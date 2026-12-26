namespace Momos.Worker.Execution;

/// <summary>
/// A browser for the application a tester started in a sandbox. It sees the sandbox's own localhost, so nothing of the
/// application is reachable from anywhere else.
/// </summary>
public interface ISandboxBrowser
{
    /// <summary>Opens one for <paramref name="session"/>, or returns null when that is not possible here: an inspection
    /// does without, and tries what it can by running the code.</summary>
    Task<IWebRuntimeSession?> OpenAsync(ExecutionSessionHandle session, CancellationToken cancellationToken);
}
