namespace Momos.Worker.Execution;

/// <summary>
/// Services that can be started next to a sandbox, such as a database the inspected project stores its data
/// in. Which there are is the operator's choice; a sandbox that has none has no implementation of this.
/// </summary>
public interface ISessionServices
{
    /// <summary>The names they are started by. Never empty.</summary>
    IReadOnlyList<string> Offered { get; }

    /// <summary>Starts one and waits until it is ready; returns it again when it already runs. It goes away with the session.</summary>
    Task<StartedSessionService> StartAsync(ExecutionSessionHandle session, string service, CancellationToken cancellationToken = default);
}

/// <param name="Host">The host name it answers to inside the sandbox; null when it did not start.</param>
/// <param name="Connection">How to connect, as the operator describes it.</param>
/// <param name="Error">Why it did not start; null when it did.</param>
public sealed record StartedSessionService(string? Host, string? Connection, string? Error);
