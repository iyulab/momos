using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Momos.Worker.Execution;

namespace Momos.Worker.Tests.Execution;

public class CodeExecutionToolsTests
{
    /// <summary>Captures each formatted log message so a test can assert on what did (or did not) reach the log.</summary>
    private sealed class RecordingLogger : ILogger<CodeExecutionTools>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task RunCommand_Success_DoesNotLogCommandOutput()
    {
        // The inspected target is untrusted and its output can carry secrets (.env
        // contents, credentials) — the Worker's own log must never carry a preview of it.
        // "What ran" stays auditable; "what it showed" is the agent's call via
        // ReportFinding's Evidence field, not something every RunCommand call broadcasts.
        var provider = new FakeExecutionRuntimeProvider
        {
            NextResult = new ExecutionCommandResult(true, "SECRET_API_KEY=sk-abcdef123456", null, 42), // gitleaks:allow
        };
        var logger = new RecordingLogger();
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, logger);

        await tools.RunCommand("cat", [".env"], cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(logger.Messages, message => Assert.DoesNotContain("SECRET_API_KEY", message));
        Assert.Contains(logger.Messages, message => message.Contains("cat") && message.Contains("success=True"));
    }

    [Fact]
    public async Task RunCommand_Failure_DoesNotLogCommandError()
    {
        var provider = new FakeExecutionRuntimeProvider
        {
            NextResult = new ExecutionCommandResult(false, null, "printenv: SECRET_TOKEN=xyz", 5),
        };
        var logger = new RecordingLogger();
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, logger);

        await tools.RunCommand("printenv", cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(logger.Messages, message => Assert.DoesNotContain("SECRET_TOKEN", message));
    }

    [Fact]
    public async Task RunCommand_Success_ReturnsOutput()
    {
        var provider = new FakeExecutionRuntimeProvider { NextResult = new ExecutionCommandResult(true, "build succeeded", null, 123) };
        var session = new ExecutionSessionHandle("session-1");
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, session, trace, NullLogger<CodeExecutionTools>.Instance);

        var output = await tools.RunCommand("dotnet", ["build"], "/workspace/repo", TestContext.Current.CancellationToken);

        Assert.Equal("build succeeded", output);
        var (executedSession, command) = provider.LastExecuted!.Value;
        Assert.Equal(session, executedSession);
        Assert.Equal("dotnet", command.Name);
        Assert.Equal(["build"], command.Args);
        Assert.Equal("/workspace/repo", command.WorkingDirectory);
    }

    [Fact]
    public async Task RunCommand_Success_RecordsAToolCallEntry()
    {
        var provider = new FakeExecutionRuntimeProvider { NextResult = new ExecutionCommandResult(true, "build succeeded", null, 123) };
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, NullLogger<CodeExecutionTools>.Instance);

        await tools.RunCommand("dotnet", ["build"], cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(trace.Calls);
        Assert.Equal(nameof(CodeExecutionTools.RunCommand), entry.Tool);
        Assert.Contains("dotnet", entry.Summary);
        Assert.Contains("build", entry.Summary);
        Assert.True(entry.Success);
        Assert.Equal(123, entry.DurationMs);
    }

    [Fact]
    public async Task RunCommand_Failure_StillRecordsAToolCallEntryWithSuccessFalse()
    {
        var provider = new FakeExecutionRuntimeProvider { NextResult = new ExecutionCommandResult(false, null, "no such file", 5) };
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, NullLogger<CodeExecutionTools>.Instance);

        await tools.RunCommand("dotnet", ["build"], cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(trace.Calls);
        Assert.False(entry.Success);
        Assert.Equal(5, entry.DurationMs);
    }

    [Fact]
    public async Task RunCommand_Success_DoesNotPutCommandOutputInTheTraceEntry()
    {
        // Same secret-leak concern as RunCommand_Success_DoesNotLogCommandOutput above --
        // the trace is persisted on Host and returned by a public GET endpoint, so it must
        // hold the same class of information (what ran) as the existing log line, never the
        // command's output.
        var provider = new FakeExecutionRuntimeProvider
        {
            NextResult = new ExecutionCommandResult(true, "SECRET_API_KEY=sk-abcdef123456", null, 42), // gitleaks:allow
        };
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, NullLogger<CodeExecutionTools>.Instance);

        await tools.RunCommand("cat", [".env"], cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain("SECRET_API_KEY", Assert.Single(trace.Calls).Summary);
    }

    [Fact]
    public async Task RunCommand_Failure_ReturnsFailureMessageWithError()
    {
        var provider = new FakeExecutionRuntimeProvider { NextResult = new ExecutionCommandResult(false, null, "no such file", 5) };
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, NullLogger<CodeExecutionTools>.Instance);

        var output = await tools.RunCommand("dotnet", ["build"], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("no such file", output);
        Assert.Contains("5ms", output);
    }

    [Fact]
    public async Task RunCommand_FailureWithEmptyStderr_ReturnsTheCapturedStdout()
    {
        // A test runner reports its failures on stdout and leaves stderr empty, so the only
        // error the runtime can report is the exit code. The agent must still see the output
        // it has to cite as evidence.
        var provider = new FakeExecutionRuntimeProvider
        {
            NextResult = new ExecutionCommandResult(false, "Failed LoginTests.RejectsBadPassword\nTotal tests: 12, Failed: 1", "exit code 1", 900),
        };
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, NullLogger<CodeExecutionTools>.Instance);

        var output = await tools.RunCommand("dotnet", ["test"], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("exit code 1", output);
        Assert.Contains("900ms", output);
        Assert.Contains("Failed LoginTests.RejectsBadPassword", output);
        Assert.Contains("Total tests: 12, Failed: 1", output);
    }

    [Fact]
    public async Task RunCommand_FailureWithStderrAndStdout_ReturnsBoth()
    {
        var provider = new FakeExecutionRuntimeProvider
        {
            NextResult = new ExecutionCommandResult(false, "Restored 3 projects", "error CS1002: ; expected", 40),
        };
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, NullLogger<CodeExecutionTools>.Instance);

        var output = await tools.RunCommand("dotnet", ["build"], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("error CS1002: ; expected", output);
        Assert.Contains("Restored 3 projects", output);
    }

    [Fact]
    public async Task RunCommand_FailureWithStdout_KeepsTheStdoutOutOfTheLogAndTheTraceEntry()
    {
        // Returning a failed command's stdout to the agent must not widen what the Worker log
        // and the persisted trace carry: both still record only what ran and whether it succeeded.
        var provider = new FakeExecutionRuntimeProvider
        {
            NextResult = new ExecutionCommandResult(false, "SECRET_TOKEN=xyz", "exit code 1", 5),
        };
        var logger = new RecordingLogger();
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, logger);

        await tools.RunCommand("printenv", cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(logger.Messages, message => Assert.DoesNotContain("SECRET_TOKEN", message));
        Assert.DoesNotContain("SECRET_TOKEN", Assert.Single(trace.Calls).Summary);
    }

    [Fact]
    public async Task RunCommand_ProviderThrows_StillRecordsAToolCallEntryAndRethrows()
    {
        var provider = new FakeExecutionRuntimeProvider { ExceptionToThrow = new InvalidOperationException("session died") };
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, NullLogger<CodeExecutionTools>.Instance);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => tools.RunCommand("dotnet", ["build"], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("session died", thrown.Message);
        var entry = Assert.Single(trace.Calls);
        Assert.Equal(nameof(CodeExecutionTools.RunCommand), entry.Tool);
        Assert.False(entry.Success);
    }

    [Fact]
    public async Task RunCommand_ProviderTimesOutWithoutCancellation_StillRecordsAFailedToolCallEntry()
    {
        // A timeout inside the provider surfaces as a TaskCanceledException although nobody
        // canceled the run — it is a failed attempt, and the trace must show it.
        var provider = new FakeExecutionRuntimeProvider { ExceptionToThrow = new TaskCanceledException("timed out") };
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, NullLogger<CodeExecutionTools>.Instance);

        await Assert.ThrowsAsync<TaskCanceledException>(() => tools.RunCommand("dotnet", ["build"], cancellationToken: TestContext.Current.CancellationToken));

        var entry = Assert.Single(trace.Calls);
        Assert.False(entry.Success);
    }

    [Fact]
    public async Task RunCommand_NoArgs_PassesEmptyArgsList()
    {
        var provider = new FakeExecutionRuntimeProvider();
        var trace = new ToolCallTraceSink();
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("session-1"), trace, NullLogger<CodeExecutionTools>.Instance);

        await tools.RunCommand("ls", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(provider.LastExecuted!.Value.Command.Args);
    }

    [Fact]
    public async Task AsAIFunctionTool_InvokesThroughToTheExecutionProvider()
    {
        var provider = new FakeExecutionRuntimeProvider { NextResult = new ExecutionCommandResult(true, "42 tests passed", null, 10) };
        var session = new ExecutionSessionHandle("session-1");
        var trace = new ToolCallTraceSink();
        var tool = AIFunctionFactory.Create(new CodeExecutionTools(provider, session, trace, NullLogger<CodeExecutionTools>.Instance).RunCommand);

        var result = await tool.InvokeAsync(new AIFunctionArguments
        {
            ["command"] = "dotnet",
            ["args"] = new[] { "test" },
        }, TestContext.Current.CancellationToken);

        Assert.Equal("42 tests passed", result?.ToString());
        Assert.Equal("dotnet", provider.LastExecuted!.Value.Command.Name);
    }

    [Fact]
    public async Task RunCommand_WithAnOutputCap_KeepsBothEndsAndSaysHowToReadTheRest()
    {
        var provider = new FakeExecutionRuntimeProvider { NextResult = new ExecutionCommandResult(true, "start" + new string('x', 40) + "total", null, 1) };
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("s"), new ToolCallTraceSink(), NullLogger<CodeExecutionTools>.Instance, maxOutputChars: 10);

        var output = await tools.RunCommand("cat", ["big.txt"], cancellationToken: TestContext.Current.CancellationToken);

        Assert.StartsWith("start\n[Output truncated: 50 characters in all", output);
        Assert.EndsWith("]\ntotal", output);
    }

    [Fact]
    public async Task RunCommand_WithoutACap_ReturnsTheWholeOutput()
    {
        var provider = new FakeExecutionRuntimeProvider { NextResult = new ExecutionCommandResult(true, new string('x', 50_000), null, 1) };
        var tools = new CodeExecutionTools(provider, new ExecutionSessionHandle("s"), new ToolCallTraceSink(), NullLogger<CodeExecutionTools>.Instance);

        Assert.Equal(50_000, (await tools.RunCommand("cat", ["big.txt"], cancellationToken: TestContext.Current.CancellationToken)).Length);
    }

    /// <summary>The call runs a program with an argument list; told "shell command", an agent put
    /// whole lines with pipes into <c>command</c> and most of them failed.</summary>
    [Fact]
    public void TheToolDescription_SaysTheProgramAndItsArgumentsGoSeparately_AndHowToGetAShell()
    {
        var tools = new CodeExecutionTools(new FakeExecutionRuntimeProvider(), new ExecutionSessionHandle("s"), new ToolCallTraceSink(), NullLogger<CodeExecutionTools>.Instance);

        var description = AIFunctionFactory.Create(tools.RunCommand).Description;

        Assert.Contains("No shell reads the call", description, StringComparison.Ordinal);
        Assert.Contains("command \"sh\", args [\"-c\"", description, StringComparison.Ordinal);
    }
}
