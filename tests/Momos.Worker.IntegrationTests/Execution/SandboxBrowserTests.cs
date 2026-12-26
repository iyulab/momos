using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;

namespace Momos.Worker.IntegrationTests.Execution;

/// <summary>Starts an application in a container that stands for the sandbox and uses it in the real browser.</summary>
[Collection(BrowserContainers.Name)]
public sealed class SandboxBrowserTests : IAsyncLifetime
{
    private readonly IContainer _sandbox = new ContainerBuilder("nginx:1.29-alpine").WithEntrypoint("sleep", "3600").Build();

    public async ValueTask InitializeAsync() => await _sandbox.StartAsync();

    public ValueTask DisposeAsync() => _sandbox.DisposeAsync();

    /// <summary>Runs a session's commands in the container.</summary>
    private sealed class InContainer(IContainer container) : IExecutionRuntimeProvider
    {
        public Task<ExecutionSessionHandle> CreateSessionAsync(ExecutionSessionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task CloseSessionAsync(ExecutionSessionHandle session, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task<ExecutionCommandResult> ExecuteAsync(ExecutionSessionHandle session, ExecutionCommand command, CancellationToken cancellationToken = default)
        {
            var result = await container.ExecAsync([command.Name, .. command.Args], cancellationToken);
            return new ExecutionCommandResult(result.ExitCode == 0, result.Stdout, result.Stderr, 1);
        }
    }

    [Fact]
    public async Task AnApplicationInTheSandbox_IsOpened_Ended_AndStartedAgain()
    {
        var token = TestContext.Current.CancellationToken;
        var runtime = new InContainer(_sandbox);
        var session = new ExecutionSessionHandle("s");
        var outputs = new RunOutputLedger(runtime, session);
        var provider = new PlaywrightWebRuntimeProvider(Options.Create(new WebRuntimeOptions()), NullLoggerFactory.Instance);
        await using var browser = await provider.OpenBesideAsync(_sandbox.Id, token);
        var app = new AppTools(runtime, session, browser, outputs, new ToolCallTraceSink(), TimeProvider.System);
        const string address = "http://localhost:80/";

        Assert.Contains("The command ended", await app.StartApp("echo no such thing; exit 3", address, token));
        Assert.Contains("no such thing", app.Owed());

        // One that a tester started by hand and forgot holds the port.
        await _sandbox.ExecAsync(["sh", "-c", "setsid nginx"], token);

        // Two processes, one behind the other: ending the application has to end both.
        var page = await app.StartApp("sleep 600 & nginx -g 'daemon off;'", address, token);
        Assert.Contains("Welcome to nginx!", page);
        outputs.AddBrowserCall("browser_snapshot", "", page);
        await _sandbox.ExecAsync(["sh", "-c", "setsid nc -lk -p 5232 > /dev/null 2>&1 < /dev/null &"], token);
        Assert.Contains("nc -lk -p 5232", await app.RecordApp("Nobody signs in.", "Welcome to nginx!", token));

        page = await app.StartApp("sleep 600 & nginx -g 'daemon off;'", address, token);
        outputs.AddBrowserCall("browser_snapshot", "", page);
        await app.RecordApp("Nobody signs in.", "Welcome to nginx!", token);
        Assert.NotNull(app.App);

        await app.EndAsync(token);
        var left = await _sandbox.ExecAsync(["ps", "-o", "args"], token);
        Assert.DoesNotContain("daemon off", left.Stdout);
        Assert.DoesNotContain("sleep 600", left.Stdout);
        Assert.True(await app.RestartAsync(token));
    }
}
