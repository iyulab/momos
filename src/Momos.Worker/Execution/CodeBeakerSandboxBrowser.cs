using CodeBeaker.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Momos.Worker.Execution;

/// <summary>Starts the browser container in the network of the session's own container.</summary>
public sealed class CodeBeakerSandboxBrowser(
    ISessionManager sessions, PlaywrightWebRuntimeProvider browsers, ILogger<CodeBeakerSandboxBrowser> logger) : ISandboxBrowser
{
    public async Task<IWebRuntimeSession?> OpenAsync(ExecutionSessionHandle session, CancellationToken cancellationToken)
    {
        if (await sessions.GetSessionAsync(session.SessionId, cancellationToken) is not { EnvironmentId: { Length: > 0 } container })
        {
            return null;
        }

        try
        {
            return await browsers.OpenBesideAsync(container, cancellationToken);
        }
        catch (RunFailedException ex)
        {
            logger.LogWarning(ex, "No browser for the sandbox; the inspection goes on without one");
            return null;
        }
    }
}
