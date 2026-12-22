using CodeBeaker.Commands.Models;
using CodeBeaker.Core.Interfaces;
using CodeBeaker.Runtimes.Docker;
using Microsoft.Extensions.Options;

namespace Momos.Worker.Execution;

/// <summary>Adapts the services code-beaker's Docker runtime is configured with to <see cref="ISessionServices"/>.</summary>
public sealed class CodeBeakerSessionServices(ISessionManager sessions, IOptions<DockerRuntimeOptions> options) : ISessionServices
{
    public IReadOnlyList<string> Offered { get; } = [.. options.Value.Services.Keys.Order(StringComparer.Ordinal)];

    public async Task<StartedSessionService> StartAsync(ExecutionSessionHandle session, string service, CancellationToken cancellationToken = default)
    {
        var result = await sessions.ExecuteInSessionAsync(session.SessionId, new StartServiceCommand { Service = service }, cancellationToken);
        return result is { Success: true, Result: StartedService started }
            ? new StartedSessionService(started.Host, started.Connection, null)
            : new StartedSessionService(null, null, result.Error ?? "It did not start.");
    }
}
