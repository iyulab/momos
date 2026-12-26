using Microsoft.Extensions.AI;
using Momos.Worker.Execution;

namespace Momos.Worker.Tests.Execution;

/// <summary>Opens nothing unless given tools — the state of a Worker with no target configured.</summary>
internal sealed class FakeWebRuntimeProvider(IReadOnlyList<AIFunction>? tools = null, Exception? failure = null) : IWebRuntimeProvider, ISandboxBrowser
{
    public List<string> Opened { get; } = [];
    public int Closed { get; private set; }

    public Task<IWebRuntimeSession?> OpenAsync(string deploymentUrl, CancellationToken cancellationToken)
    {
        Opened.Add(deploymentUrl);
        return failure is not null
            ? Task.FromException<IWebRuntimeSession?>(failure)
            : Task.FromResult<IWebRuntimeSession?>(tools is null ? null : new Session(this, tools));
    }

    public Task<IWebRuntimeSession?> OpenAsync(ExecutionSessionHandle session, CancellationToken cancellationToken) =>
        OpenAsync("sandbox", cancellationToken);

    private sealed class Session(FakeWebRuntimeProvider owner, IReadOnlyList<AIFunction> tools) : IWebRuntimeSession
    {
        public IReadOnlyList<AIFunction> Tools => tools;
        public IReadOnlyList<string> SecretNames => ["SIGN_IN_PASSWORD"];

        public ValueTask DisposeAsync()
        {
            owner.Closed++;
            return ValueTask.CompletedTask;
        }
    }
}
