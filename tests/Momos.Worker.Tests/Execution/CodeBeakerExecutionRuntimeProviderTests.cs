using CodeBeaker.Commands.Models;
using CodeBeaker.Core.Interfaces;
using CodeBeaker.Core.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Momos.Worker.Execution;

namespace Momos.Worker.Tests.Execution;

public class CodeBeakerExecutionRuntimeProviderTests
{
    /// <summary>Captures each formatted log message so a test can assert on what did (or did not) reach the log.</summary>
    private sealed class RecordingLogger : ILogger<CodeBeakerExecutionRuntimeProvider>
    {
        public List<(LogLevel Level, string Message)> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task CreateSessionAsync_AppliesAdr0009DefaultSecurityPosture()
    {
        var sessionManager = new FakeSessionManager();
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, NullLogger<CodeBeakerExecutionRuntimeProvider>.Instance);

        var handle = await provider.CreateSessionAsync(new ExecutionSessionRequest("python"), TestContext.Current.CancellationToken);

        Assert.Equal("fake-session-id", handle.SessionId);
        Assert.Equal("python", sessionManager.LastCreatedConfig!.Language);
        Assert.Equal(CodeBeakerExecutionRuntimeProvider.DefaultMemoryLimitMB, sessionManager.LastCreatedConfig.MemoryLimitMB);
        Assert.False(sessionManager.LastCreatedConfig.Security.SandboxDisableNetwork);
    }

    [Fact]
    public async Task CreateSessionAsync_RequestsTheSecurityRuntimePreference()
    {
        // An unsandboxed native runtime can run agent-directed commands broad enough to
        // affect unrelated processes on a shared host, not just the code under inspection.
        // RuntimePreference.Security picks the most isolated *available* runtime (e.g.
        // Docker) instead of code-beaker's default Balanced preference, which weighs
        // startup/memory so heavily that a near-zero-overhead runtime wins regardless of
        // isolation — and it still falls back to native when nothing more isolated exists,
        // so this never makes a pilot unrunnable on a machine without Docker.
        var sessionManager = new FakeSessionManager();
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, NullLogger<CodeBeakerExecutionRuntimeProvider>.Instance);

        await provider.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), TestContext.Current.CancellationToken);

        Assert.Equal(RuntimePreference.Security, sessionManager.LastCreatedConfig!.RuntimePreference);
    }

    [Fact]
    public async Task ExecuteAsync_ForwardsTheCommandsEnvironment_ToThatShellCommandOnly()
    {
        var sessionManager = new FakeSessionManager();
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, NullLogger<CodeBeakerExecutionRuntimeProvider>.Instance);
        var session = new ExecutionSessionHandle("fake-session-id");

        await provider.ExecuteAsync(session, new ExecutionCommand("git", ["clone"], Environment: new Dictionary<string, string> { ["A"] = "1" }), TestContext.Current.CancellationToken);
        var withEnvironment = Assert.IsType<ExecuteShellCommand>(sessionManager.LastExecuted!.Value.Command);
        await provider.ExecuteAsync(session, new ExecutionCommand("git", ["status"]), TestContext.Current.CancellationToken);
        var without = Assert.IsType<ExecuteShellCommand>(sessionManager.LastExecuted!.Value.Command);

        Assert.Equal("1", withEnvironment.Environment!["A"]);
        Assert.DoesNotContain("A", without.Environment!.Keys);
    }

    [Fact]
    public async Task ExecuteAsync_KeepsPackageRestoresFromAskingEveryCertificateIssuer_UnlessTheCommandSaysOtherwise()
    {
        var sessionManager = new FakeSessionManager();
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, NullLogger<CodeBeakerExecutionRuntimeProvider>.Instance);
        var session = new ExecutionSessionHandle("fake-session-id");

        async Task<string> ModeAsync(Dictionary<string, string>? environment)
        {
            await provider.ExecuteAsync(session, new ExecutionCommand("dotnet", ["restore"], Environment: environment), TestContext.Current.CancellationToken);
            return Assert.IsType<ExecuteShellCommand>(sessionManager.LastExecuted!.Value.Command).Environment!["NUGET_CERT_REVOCATION_MODE"];
        }

        Assert.Equal("offline", await ModeAsync(null));
        Assert.Equal("online", await ModeAsync(new() { ["NUGET_CERT_REVOCATION_MODE"] = "online" }));
    }

    [Fact]
    public async Task CreateSessionAsync_WhenNativeRuntimeIsSelected_ThrowsAndClosesTheSession()
    {
        // An isolated runtime (e.g. Docker) can be unavailable, leaving code-beaker to
        // fall back to the unsandboxed NativeProcessRuntime — silently allowing that
        // fallback risks running agent-directed commands with no sandbox at all, so this
        // refuses it outright instead of only warning.
        var sessionManager = new FakeSessionManager { NextRuntimeType = RuntimeType.NativeProcess };
        var logger = new RecordingLogger();
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, logger);

        await Assert.ThrowsAsync<UnisolatedExecutionRuntimeException>(
            () => provider.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), TestContext.Current.CancellationToken));

        Assert.Equal("fake-session-id", sessionManager.LastClosedSessionId);
        Assert.Contains(logger.Messages, m => m.Level == LogLevel.Warning && m.Message.Contains("Refusing"));
    }

    [Fact]
    public async Task CreateSessionAsync_WhenDockerRuntimeIsSelected_DoesNotWarn()
    {
        var sessionManager = new FakeSessionManager { NextRuntimeType = RuntimeType.Docker };
        var logger = new RecordingLogger();
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, logger);

        await provider.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), TestContext.Current.CancellationToken);

        Assert.DoesNotContain(logger.Messages, m => m.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ExecuteAsync_TranslatesCommandToExecuteShellCommand()
    {
        var sessionManager = new FakeSessionManager();
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, NullLogger<CodeBeakerExecutionRuntimeProvider>.Instance);
        var handle = new ExecutionSessionHandle("session-1");

        await provider.ExecuteAsync(handle, new ExecutionCommand("dotnet", ["build"], "/workspace/repo"), TestContext.Current.CancellationToken);

        var (sessionId, command) = sessionManager.LastExecuted!.Value;
        Assert.Equal("session-1", sessionId);
        var shellCommand = Assert.IsType<ExecuteShellCommand>(command);
        Assert.Equal("dotnet", shellCommand.CommandName);
        Assert.Equal(["build"], shellCommand.Args);
        Assert.Equal("/workspace/repo", shellCommand.WorkingDirectory);
    }

    [Fact]
    public async Task ExecuteAsync_MapsCommandResultFields()
    {
        var sessionManager = new FakeSessionManager
        {
            NextResult = CommandResult.Fail("build failed", durationMs: 42),
        };
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, NullLogger<CodeBeakerExecutionRuntimeProvider>.Instance);

        var result = await provider.ExecuteAsync(new ExecutionSessionHandle("session-1"), new ExecutionCommand("dotnet", ["test"]), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("build failed", result.Error);
        Assert.Equal(42, result.DurationMs);
    }

    [Theory]
    [InlineData(0, "build succeeded", "", true, null)]
    [InlineData(0, "build succeeded", "warning: deprecated", true, "warning: deprecated")]
    [InlineData(1, "1 test failed", "boom", false, "boom")]
    [InlineData(1, "Total tests: 12, Failed: 1", "", false, "Command failed with exit code 1")]
    public async Task ExecuteAsync_FinishedCommand_KeepsBothStreamsWhateverTheExitCode(
        int exitCode, string stdout, string stderr, bool success, string? error)
    {
        var sessionManager = new FakeSessionManager
        {
            NextResult = CommandResult.FromShellOutput(new ShellCommandOutput(exitCode, stdout, stderr)),
        };
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, NullLogger<CodeBeakerExecutionRuntimeProvider>.Instance);

        var result = await provider.ExecuteAsync(new ExecutionSessionHandle("session-1"), new ExecutionCommand("dotnet", ["test"]), TestContext.Current.CancellationToken);

        Assert.Equal(success, result.Success);
        Assert.Equal(stdout, result.Output);
        Assert.Equal(error, result.Error);
    }

    [Fact]
    public async Task UploadAsync_PutsTheFileAtItsPath_AndSaysWhyItCouldNot()
    {
        var sessionManager = new FakeSessionManager();
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, NullLogger<CodeBeakerExecutionRuntimeProvider>.Instance);
        var session = new ExecutionSessionHandle("session-1");

        await provider.UploadAsync(session, "/tmp/a.bundle", new MemoryStream([1, 2, 3]), TestContext.Current.CancellationToken);
        var (destination, files) = sessionManager.LastImported!.Value;
        Assert.Equal("/tmp", destination);
        Assert.Equal([1, 2, 3], Assert.Single(files, f => f.Key == "a.bundle").Value);

        sessionManager.NextResult = CommandResult.Fail("no space left");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.UploadAsync(session, "/tmp/a.bundle", new MemoryStream(), TestContext.Current.CancellationToken));
        Assert.Contains("no space left", failure.Message);
    }

    [Fact]
    public async Task CloseSessionAsync_ClosesTheUnderlyingSession()
    {
        var sessionManager = new FakeSessionManager();
        var provider = new CodeBeakerExecutionRuntimeProvider(sessionManager, NullLogger<CodeBeakerExecutionRuntimeProvider>.Instance);

        await provider.CloseSessionAsync(new ExecutionSessionHandle("session-1"), TestContext.Current.CancellationToken);

        Assert.Equal("session-1", sessionManager.LastClosedSessionId);
    }
}
