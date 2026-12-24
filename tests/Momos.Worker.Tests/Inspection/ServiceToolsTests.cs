using CodeBeaker.Commands.Models;
using CodeBeaker.Runtimes.Docker;
using Microsoft.Extensions.Options;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Inspection;

/// <summary>Through the adapter onto a fake session manager, so what code-beaker answers is what the tester reads.</summary>
public sealed class ServiceToolsTests
{
    private readonly FakeSessionManager _sessions = new()
    {
        NextResult = CommandResult.Ok(new StartedService("sqlserver", "Server=sqlserver;Password=throwaway")),
    };

    private readonly ToolCallTraceSink _trace = new();

    private ServiceTools Tools() => new(
        new CodeBeakerSessionServices(_sessions, Options.Create(new DockerRuntimeOptions
        {
            Services = { ["sqlserver"] = new() { Image = "db:1" }, ["cache"] = new() { Image = "cache:1" } },
        })),
        new ExecutionSessionHandle("s"),
        _trace);

    [Fact]
    public async Task AStartedService_IsDescribedToThePassesAfter_AndItsConnectionIsNotInTheTrace()
    {
        var tools = Tools();
        Assert.Null(tools.Describe(null));

        var answer = await tools.StartService(" SqlServer ", TestContext.Current.CancellationToken);

        Assert.Contains("Server=sqlserver;Password=throwaway", answer);
        Assert.Equal("sqlserver", Assert.IsType<StartServiceCommand>(_sessions.LastExecuted!.Value.Command).Service);
        Assert.Contains("Server=sqlserver;Password=throwaway", tools.Describe(null)!.Notes);
        var described = tools.Describe(new SandboxSetup("dotnet test", "Example.cs"))!;
        Assert.StartsWith("dotnet test\n", described.Notes, StringComparison.Ordinal);
        Assert.Equal("Example.cs", described.Example);
        var entry = Assert.Single(_trace.Calls);
        Assert.Equal(("StartService", "sqlserver", true), (entry.Tool, entry.Summary, entry.Success));
    }

    [Fact]
    public async Task AServiceThatDidNotStart_IsInTheTraceAndNotDescribed()
    {
        _sessions.NextResult = CommandResult.Fail("The service 'cache' could not be started: no memory");
        var tools = Tools();

        Assert.Contains("no memory", await tools.StartService("cache", TestContext.Current.CancellationToken));

        Assert.Null(tools.Describe(null));
        Assert.False(Assert.Single(_trace.Calls).Success);
    }

    [Fact]
    public async Task ANameThatIsNotOffered_IsRejectedWithTheOnesThatAre()
    {
        Assert.Contains("cache, sqlserver", await Tools().StartService("redis:7", TestContext.Current.CancellationToken));

        Assert.Null(_sessions.LastExecuted);
        Assert.Empty(_trace.Calls);
    }
}
