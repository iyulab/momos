using Microsoft.Extensions.AI;

namespace Momos.Worker.Execution;

/// <summary>A browser for one inspection. Disposing it ends the browser and everything it kept.</summary>
public interface IWebRuntimeSession : IAsyncDisposable
{
    IReadOnlyList<AIFunction> Tools { get; }

    /// <summary>The names of the values the agent may type without seeing them.</summary>
    IReadOnlyList<string> SecretNames { get; }
}

public interface IWebRuntimeProvider
{
    /// <summary>
    /// Opens a browser for <paramref name="deploymentUrl"/>, or returns null when the Worker's operator
    /// has not listed its origin. Throws when the browser was allowed but could not be started: an
    /// inspection must not report on an application it never saw.
    /// </summary>
    Task<IWebRuntimeSession?> OpenAsync(string deploymentUrl, CancellationToken cancellationToken);
}
