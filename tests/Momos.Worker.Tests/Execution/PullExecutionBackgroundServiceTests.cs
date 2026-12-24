using IronHive.Agent.Extensions;
using IronHive.Agent.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Momos.Worker.Agent;
using Momos.Worker.Analysis;
using Momos.Worker.Analysis.Synthesis;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.Tests.Agent;

namespace Momos.Worker.Tests.Execution;

public sealed class PullExecutionBackgroundServiceTests
{
    /// <summary>Captures each formatted log message so a test can assert on what did (or did not) reach the log.</summary>
    private sealed class RecordingLogger : ILogger<PullExecutionBackgroundService>, ILogger<SandboxCloneCheckout>
    {
        public List<(LogLevel Level, string Message)> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception)));
    }

    private static SandboxCloneCheckout CloneWith(
        IExecutionRuntimeProvider runtime, IGitCredentialSource credentials, ILogger<SandboxCloneCheckout>? logger = null) =>
        new(runtime, credentials, logger ?? NullLogger<SandboxCloneCheckout>.Instance);

    private static (IInspector Inspector, FakeExecutionRuntimeProvider ExecutionProvider) BuildInspector(string reply) =>
        BuildInspector(new FakeChatClientProvider(reply));

    private static (IInspector Inspector, FakeExecutionRuntimeProvider ExecutionProvider) BuildInspector(
        IChatClientProvider chatClientProvider, IHostApiClient? hostApiClient = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(chatClientProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        var executionProvider = new FakeExecutionRuntimeProvider();
        services.AddSingleton<IExecutionRuntimeProvider>(executionProvider);
        // MomosAgentLoopFactory (registered by AddIronHiveAgentEngine as
        // IInspectionAgentLoopFactory) needs an IHostApiClient to build the
        // knowledge-query tool -- none of this file's tests exercise that tool, so an
        // empty fake is enough to satisfy the DI graph.
        services.AddSingleton(hostApiClient ?? new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine();
        var provider = services.BuildServiceProvider();
        return (
            new Inspector(provider.GetRequiredService<IInspectionAgentLoopFactory>(), executionProvider, Options.Create(new InspectionOptions()), TimeProvider.System, NullLogger<Inspector>.Instance),
            executionProvider);
    }

    private static async Task<(FakeHostApiClient Host, FakeExecutionRuntimeProvider Sandbox)> RunSlowRequestAsync(TimeSpan heartbeatInterval, bool claimLost = false)
    {
        var requestId = Guid.NewGuid();
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(requestId, Guid.NewGuid(), "focus", null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)])
        {
            HeartbeatAnswer = !claimLost,
        };
        var slow = new FakeChatClient([], new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))) { Delay = TimeSpan.FromMilliseconds(600) };
        var (inspector, executionProvider) = BuildInspector(new FakeChatClientProvider([slow]));
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20), HeartbeatInterval = heartbeatInterval }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        if (claimLost)
        {
            for (var i = 0; i < 100 && hostClient.ClaimCallCount < 2; i++)
            {
                await Task.Delay(50);
            }
        }
        else
        {
            await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(10));
        }

        await service.StopAsync(CancellationToken.None);
        return (hostClient, executionProvider);
    }

    [Fact]
    public async Task ASlowRequest_IsRenewedWhileItRuns_AndTheRenewalsStopWhenItEnds()
    {
        var (hostClient, _) = await RunSlowRequestAsync(TimeSpan.FromMilliseconds(50));

        int atEnd;
        lock (hostClient.Heartbeats)
        {
            atEnd = hostClient.Heartbeats.Count;
        }

        Assert.True(atEnd >= 2, $"expected renewals during a 600 ms run, saw {atEnd}");
        await Task.Delay(200, TestContext.Current.CancellationToken);
        lock (hostClient.Heartbeats)
        {
            Assert.Equal(atEnd, hostClient.Heartbeats.Count);
        }
    }

    [Fact]
    public async Task WhenTheClaimIsLost_TheRunStopsAndNothingIsSubmitted()
    {
        var (hostClient, sandbox) = await RunSlowRequestAsync(TimeSpan.FromMilliseconds(50), claimLost: true);

        lock (hostClient.Heartbeats)
        {
            Assert.Single(hostClient.Heartbeats);
        }

        Assert.Empty(hostClient.SubmittedReports);
        Assert.Empty(hostClient.SubmittedFailures);
        Assert.Single(sandbox.ClosedSessions);
        // It went on to ask for the next one.
        Assert.True(hostClient.ClaimCallCount > 1);
    }

    [Fact]
    public async Task AZeroHeartbeatInterval_TurnsRenewalsOff()
    {
        var (hostClient, _) = await RunSlowRequestAsync(TimeSpan.Zero);

        Assert.Empty(hostClient.Heartbeats);
    }

    [Fact]
    public async Task ExecuteAsync_ClaimedRequest_RunsAgentLoopAndSubmitsEmptyFindingsReport()
    {
        var hostClient = new FakeHostApiClient(
        [
            new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), "focus", null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null),
        ]);
        var (inspector, executionProvider) = BuildInspector("looked around, nothing conclusive");
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        var report = Assert.Single(hostClient.SubmittedReports);
        Assert.Empty(report.Findings);
        Assert.Empty(hostClient.SubmittedFailures);
        // The session opened for this request must close once the run is done,
        // success or not.
        Assert.Single(executionProvider.ClosedSessions);
    }

    [Fact]
    public async Task ExecuteAsync_WhenGetProjectThrows_SubmitsFailureWithTheExceptionMessage()
    {
        var requestId = Guid.NewGuid();
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(requestId, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)],
            getProjectThrows: true);
        var (inspector, executionProvider) = BuildInspector("unused");
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Empty(hostClient.SubmittedReports);
        var failure = Assert.Single(hostClient.SubmittedFailures);
        Assert.Equal(requestId, failure.Id);
        Assert.Equal("boom", failure.Reason);
        // GetProjectAsync threw before a session was ever opened, and
        // RunInspectionAsync's finally block must not choke on that.
        Assert.Empty(executionProvider.ClosedSessions);
    }

    [Fact]
    public async Task ExecuteAsync_WhenClaimNextThrows_SurvivesAndClaimsOnTheNextPoll()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)],
            claimNextThrowsForFirstNCalls: 2);
        var (inspector, executionProvider) = BuildInspector("looked around, nothing conclusive");
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        // Proves the transient failures didn't take the whole loop down: it keeps
        // polling and eventually claims and completes the queued request.
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Single(hostClient.SubmittedReports);
    }

    [Fact]
    public async Task ExecuteAsync_WhenClaimNextThrowsOperationCanceledButStoppingTokenIsNotCancelled_SurvivesAndClaimsOnTheNextPoll()
    {
        // Reproduces an HttpClient.Timeout expiring mid-request (e.g. Host briefly
        // unreachable during a redeploy): that surfaces as an OperationCanceledException
        // even though nobody asked this service to stop. A discriminating regression: with
        // the old `when (ex is not OperationCanceledException)` filter this test fails —
        // the exception escapes ExecuteAsync instead of being retried.
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)],
            claimNextThrowsCanceledForFirstNCalls: 2);
        var (inspector, executionProvider) = BuildInspector("looked around, nothing conclusive");
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Single(hostClient.SubmittedReports);
    }

    [Fact]
    public async Task ExecuteAsync_WithRepositoryUrl_ClonesItBeforeRunningTheAgentLoop()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)],
            repositoryUrl: "https://example.invalid/acme/repo.git");
        var (inspector, executionProvider) = BuildInspector("looked around, nothing conclusive");
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        var (_, command) = executionProvider.LastExecuted!.Value;
        Assert.Equal("git", command.Name);
        Assert.Equal(["clone", "--", "https://example.invalid/acme/repo.git", "."], command.Args);
        Assert.Single(hostClient.SubmittedReports);
    }

    [Fact]
    public async Task ExecuteAsync_WithAHostCredentialForTheRepository_ClonesWithItWithoutLoggingIt()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)],
            repositoryUrl: "https://github.com/acme/private.git");
        var (inspector, executionProvider) = BuildInspector("looked around, nothing conclusive");
        var credentials = new FakeGitCredentialSource(new GitCredential("github.com", "worker", "s3cret-token"));
        var logger = new RecordingLogger();
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, credentials, logger),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            logger);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(["https://github.com/acme/private.git"], credentials.RequestedUrls);
        var clone = executionProvider.ExecutedCommands[0].Command;
        Assert.Equal(GitCloneCommand.Create("https://github.com/acme/private.git", credentials.Credential).Args, clone.Args);
        Assert.Equal("s3cret-token", clone.Environment![GitCloneCommand.PasswordVariable]);

        // The credential rides on the clone alone — nothing the agent or the extractor runs
        // afterwards in the same session sees it.
        Assert.All(executionProvider.ExecutedCommands.Skip(1), executed => Assert.Null(executed.Command.Environment));
        Assert.Contains(logger.Messages, m => m.Message.Contains("with the Worker's credential for github.com"));
        Assert.DoesNotContain(logger.Messages, m => m.Message.Contains("s3cret-token"));
        Assert.Single(hostClient.SubmittedReports);
    }

    [Fact]
    public async Task ExecuteAsync_WithRepositoryUrlAndCommitRef_ChecksOutTheCommitAfterCloning()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, "abc123def^", DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)],
            repositoryUrl: "https://example.invalid/acme/repo.git");
        var (inspector, executionProvider) = BuildInspector("looked around, nothing conclusive");
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(2, executionProvider.ExecutedCommands.Count);
        var clone = executionProvider.ExecutedCommands[0].Command;
        Assert.Equal(["clone", "--", "https://example.invalid/acme/repo.git", "."], clone.Args);
        var checkout = executionProvider.ExecutedCommands[1].Command;
        Assert.Equal("git", checkout.Name);
        Assert.Equal(["checkout", "--detach", "abc123def^"], checkout.Args);
        Assert.Single(hostClient.SubmittedReports);
    }

    [Fact]
    public async Task ExecuteAsync_WithCommitRefStartingWithDash_SubmitsFailureWithoutExecutingCheckout()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, "--upload-pack=evil", DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)],
            repositoryUrl: "https://example.invalid/acme/repo.git");
        var (inspector, executionProvider) = BuildInspector("unused");
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        // Only the clone ran — the malformed ref was rejected before git ever saw it.
        Assert.Single(executionProvider.ExecutedCommands);
        Assert.Empty(hostClient.SubmittedReports);
        var failure = Assert.Single(hostClient.SubmittedFailures);
        Assert.Contains("Invalid commit ref", failure.Reason);
        Assert.Equal(FailureCause.TargetRepository, failure.Cause);
    }

    [Fact]
    public async Task ExecuteAsync_WithNoRepositoryUrl_SkipsCloneAndStillRuns()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)]);
        var (inspector, executionProvider) = BuildInspector("looked around, nothing conclusive");
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Null(executionProvider.LastExecuted);
        Assert.Single(hostClient.SubmittedReports);
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheSandboxCannotStart_SubmitsAnEnvironmentFailure()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)]);
        var (inspector, executionProvider) = BuildInspector("unused");
        executionProvider.SessionExceptionToThrow = new InvalidOperationException("no such image");
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        var failure = Assert.Single(hostClient.SubmittedFailures);
        Assert.Equal(FailureCause.Environment, failure.Cause);
        Assert.Contains("no such image", failure.Reason);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCloneFails_SubmitsFailureAndNeverRunsTheAgentLoop()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)],
            repositoryUrl: "https://example.invalid/acme/private-repo.git");
        var (inspector, executionProvider) = BuildInspector("unused");
        executionProvider.NextResult = new ExecutionCommandResult(false, null, "Authentication failed", 50);
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Empty(hostClient.SubmittedReports);
        var failure = Assert.Single(hostClient.SubmittedFailures);
        Assert.Contains("Authentication failed", failure.Reason);
        Assert.Equal(FailureCause.SandboxPolicy, failure.Cause);
        // An access failure on an anonymous clone points the operator at the setting that fixes it.
        Assert.Contains(GitCredentialOptions.SectionName + ":CredentialedRepositories", failure.Reason);
        // The session opened for the clone attempt still closes even though the
        // agent loop itself never ran.
        Assert.Single(executionProvider.ClosedSessions);
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheAgentReportsAFinding_SubmitsItInTheReport()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)]);
        var toolCall = new FunctionCallContent(
            "call-1",
            nameof(FindingReportingTools.ReportFinding),
            new Dictionary<string, object?>
            {
                ["category"] = FindingCategory.FunctionalDefect,
                ["description"] = "App crashes on startup",
                ["steps"] = "Start the app",
                ["output"] = "Unhandled exception: NullReferenceException",
            });
        var run = new FunctionCallContent("call-0", nameof(CodeExecutionTools.RunCommand), new Dictionary<string, object?> { ["command"] = "dotnet", ["args"] = new[] { "run" } });
        var suspect = new FunctionCallContent("call-s", nameof(SuspicionTools.ProposeSuspicion), new Dictionary<string, object?>
        {
            ["title"] = "Startup crash",
            ["file"] = "Program.cs",
            ["lines"] = "1",
            ["trigger"] = "start it",
            ["expected"] = "it starts",
        });
        var chatClientProvider = new FakeChatClientProvider(
        [
            new FakeChatClient("surveyed"),
            new FakeChatClient([new ChatResponse(new ChatMessage(ChatRole.Assistant, [suspect]))], new ChatResponse(new ChatMessage(ChatRole.Assistant, "read it"))),
            new FakeChatClient(
                [new ChatResponse(new ChatMessage(ChatRole.Assistant, [run])), new ChatResponse(new ChatMessage(ChatRole.Assistant, [toolCall]))],
                new ChatResponse(new ChatMessage(ChatRole.Assistant, "reported the crash"))),
        ]);
        var (inspector, executionProvider) = BuildInspector(chatClientProvider);
        executionProvider.Respond = c => c.Name == "dotnet"
            ? new ExecutionCommandResult(false, "Unhandled exception: NullReferenceException", "exit code 134", 1)
            : new ExecutionCommandResult(false, null, "exit code 1", 1);
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        var report = Assert.Single(hostClient.SubmittedReports);
        var finding = Assert.Single(report.Findings);
        Assert.Equal(FindingCategory.FunctionalDefect, finding.Category);
        Assert.Equal("App crashes on startup", finding.Description);
        Assert.Equal("Start the app\n\n$ dotnet run\nUnhandled exception: NullReferenceException", finding.Evidence);
    }

    [Fact]
    public async Task ExecuteAsync_SubmitsTheToolCallTraceAlongsideFindings()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)]);
        var runCommandCall = new FunctionCallContent(
            "call-1",
            nameof(CodeExecutionTools.RunCommand),
            new Dictionary<string, object?> { ["command"] = "dotnet", ["args"] = new[] { "build" } });
        var queryKnowledgeCall = new FunctionCallContent(
            "call-2",
            nameof(KnowledgeQueryTools.QueryProjectKnowledge),
            new Dictionary<string, object?> { ["query"] = "known issues" });
        var chatClientProvider = new FakeChatClientProvider(
        [
            new FakeChatClient(
                [new ChatResponse(new ChatMessage(ChatRole.Assistant, [runCommandCall, queryKnowledgeCall]))],
                new ChatResponse(new ChatMessage(ChatRole.Assistant, "surveyed"))),
            new FakeChatClient("no issues found"),
        ]);
        var (inspector, executionProvider) = BuildInspector(chatClientProvider);
        executionProvider.NextResult = new ExecutionCommandResult(true, "build succeeded", null, 100);
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        // Both tool calls landing in the same report is only possible if
        // CodeExecutionTools and KnowledgeQueryTools shared one ToolCallTraceSink --
        // two separate sinks would each capture only its own tool's entry.
        var report = Assert.Single(hostClient.SubmittedReports);
        Assert.Equal(2, report.ToolCalls.Count);
        Assert.Contains(report.ToolCalls, c => c.Tool == nameof(CodeExecutionTools.RunCommand) && c.Success);
        Assert.Contains(report.ToolCalls, c => c.Tool == nameof(KnowledgeQueryTools.QueryProjectKnowledge));
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheAgentLoopFailsAfterAToolCall_SubmitsTheTraceAlongsideTheFailure()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)]);
        var runCommandCall = new FunctionCallContent(
            "call-1",
            nameof(CodeExecutionTools.RunCommand),
            new Dictionary<string, object?> { ["command"] = "dotnet", ["args"] = new[] { "build" } });
        var chatClientProvider = new FakeChatClientProvider(
            responsesBeforeFinal: [new ChatResponse(new ChatMessage(ChatRole.Assistant, [runCommandCall]))],
            finalException: new InvalidOperationException("simulated LLM-provider failure"));
        var (inspector, executionProvider) = BuildInspector(chatClientProvider);
        executionProvider.NextResult = new ExecutionCommandResult(true, "build succeeded", null, 100);
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        // The tool call made before the failure used to be discarded entirely; it must
        // travel alongside the failure report.
        Assert.Empty(hostClient.SubmittedReports);
        var failure = Assert.Single(hostClient.SubmittedFailures);
        Assert.Contains("simulated LLM-provider failure", failure.Reason);
        Assert.Equal(
            [(nameof(CodeExecutionTools.RunCommand), true), ("PassEndedEarly", false)],
            failure.ToolCalls.Select(c => (c.Tool, c.Success)));
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheRunIsCanceledWithoutAShutdown_SubmitsAFailureInsteadOfLeavingTheRequestRunning()
    {
        // HttpClient.Timeout surfaces as a TaskCanceledException even though nobody asked
        // the Worker to stop. Treated as a shutdown, the request would stay Running, be
        // reclaimed after the lease, and time out again — forever, with no failure reason.
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)]);
        var chatClientProvider = new FakeChatClientProvider(
            responsesBeforeFinal: [],
            finalException: new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));
        var (inspector, executionProvider) = BuildInspector(chatClientProvider);
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        var failure = Assert.Single(hostClient.SubmittedFailures);
        Assert.Contains("HttpClient.Timeout", failure.Reason);
    }

    [Fact]
    public async Task ExecuteAsync_WhenClaimNextFailsRepeatedly_DowngradesToACriticalLogAtTheThresholdAndThenSuppresses()
    {
        var hostClient = new FakeHostApiClient([], claimNextThrowsForFirstNCalls: 5);
        var (inspector, executionProvider) = BuildInspector("unused");
        var logger = new RecordingLogger();
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(5), ConsecutiveFailureLogThreshold = 3 }),
            logger);

        await service.StartAsync(CancellationToken.None);
        // Condition-based wait (not a fixed sleep): the 6th call is the first one past
        // the 5 configured failures, so by the time it lands the loop has already run
        // its course through 3 failures (crossing the threshold) and recovered.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (hostClient.ClaimCallCount < 6 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        await service.StopAsync(CancellationToken.None);

        Assert.True(hostClient.ClaimCallCount >= 6, "pull loop never reached a 6th claim-next call");
        var errors = logger.Messages.Where(m => m.Level == LogLevel.Error).ToList();
        var criticals = logger.Messages.Where(m => m.Level == LogLevel.Critical).ToList();
        // Threshold is 3: the 1st and 2nd failures log at Error, the 3rd crosses the
        // threshold and logs at Critical instead — and nothing past that, even though
        // 2 more failures (4th, 5th) still happened before the 6th call recovered.
        Assert.Equal(2, errors.Count);
        var critical = Assert.Single(criticals);
        Assert.Contains("3", critical.Message);
        Assert.Contains("suppressing", critical.Message);
    }

    [Fact]
    public async Task ExecuteAsync_WithNothingPending_NeverSubmitsAnOutcome()
    {
        var hostClient = new FakeHostApiClient([]);
        var (inspector, executionProvider) = BuildInspector("unused");
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
        await service.StopAsync(CancellationToken.None);

        Assert.Empty(hostClient.SubmittedReports);
        Assert.Empty(hostClient.SubmittedFailures);
    }

    [Fact]
    public async Task ExecuteAsync_WhenClaimNextSignalsUpdateRequired_SkipsWorkAndTriggersSelfUpdateImmediately()
    {
        var hostClient = new FakeHostApiClient([], updateRequiredForFirstNCalls: 1, recommendedWorkerVersion: "0.2.0");
        var (inspector, executionProvider) = BuildInspector("unused");
        var selfUpdater = new FakeWorkerSelfUpdater();
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            selfUpdater,
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (selfUpdater.RequestedVersions.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        await service.StopAsync(CancellationToken.None);

        var requested = Assert.Single(selfUpdater.RequestedVersions);
        Assert.Equal("0.2.0", requested);
        Assert.Empty(hostClient.SubmittedReports);
    }

    [Fact]
    public async Task ExecuteAsync_WhenClaimNextReturnsOptionalUpdateHint_FinishesWorkThenSelfUpdates()
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)],
            recommendedWorkerVersion: "0.2.0");
        var (inspector, executionProvider) = BuildInspector("looked around, nothing conclusive");
        var selfUpdater = new FakeWorkerSelfUpdater();
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            selfUpdater,
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (selfUpdater.RequestedVersions.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        await service.StopAsync(CancellationToken.None);

        // 일감을 먼저 끝낸 뒤(SubmittedReports에 1건) self-update가 걸려야 한다.
        Assert.Single(hostClient.SubmittedReports);
        var requested = Assert.Single(selfUpdater.RequestedVersions);
        Assert.Equal("0.2.0", requested);
    }

    [Fact]
    public async Task ExecuteAsync_WhenSelfUpdateFailsRepeatedly_DowngradesToACriticalLogAtTheThresholdAndThenSuppresses()
    {
        // Host is refusing this Worker work until it updates, so a failing update is all the loop
        // does — every poll interval, against the same release API, for as long as it runs.
        var hostClient = new FakeHostApiClient([], updateRequiredForFirstNCalls: 5, recommendedWorkerVersion: "0.2.0");
        var (inspector, executionProvider) = BuildInspector("unused");
        var logger = new RecordingLogger();
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(throwsForFirstNCalls: 5),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(5), ConsecutiveFailureLogThreshold = 3 }),
            logger);

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (hostClient.ClaimCallCount < 6 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        await service.StopAsync(CancellationToken.None);

        Assert.True(hostClient.ClaimCallCount >= 6, "pull loop never reached a 6th claim-next call");
        // The claim itself succeeded every time and only the update failed, so this also pins down
        // when the counter resets: were it cleared on a successful claim, each iteration would
        // start over at one, the threshold would never be reached, and all 5 failures would log at
        // Error with nothing ever suppressed.
        Assert.Equal(2, logger.Messages.Count(m => m.Level == LogLevel.Error));
        var critical = Assert.Single(logger.Messages, m => m.Level == LogLevel.Critical);
        Assert.Contains("suppressing", critical.Message);
    }

    [Fact]
    public async Task ExecuteAsync_AnAnalysisRequest_ExtractsAndSubmitsAModelWithoutRunningTheAgent()
    {
        var requestId = Guid.NewGuid();
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(requestId, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null, InspectionRequestKind.Analysis)],
            repositoryUrl: "https://example.invalid/acme.git");
        var chat = new FakeChatClientProvider("should never be asked");
        var (inspector, executionProvider) = BuildInspector(chat);
        executionProvider.Respond = command => command.Args switch
        {
            ["rev-parse", "HEAD"] => new(true, "abc123\n", null, 1),
            ["ls-files", ..] => new(true, "src/Lib/Lib.csproj\0", null, 1),
            ["show", "HEAD:src/Lib/Lib.csproj"] => new(true, """<Project Sdk="Microsoft.NET.Sdk" />""", null, 1),
            ["clone", ..] => new(true, "", null, 1),
            ["rev-list", "--count", ..] => new(true, "0\n", null, 1),
            ["log", ..] => new(true, "", null, 1),
            _ => new(false, null, $"unexpected command: {string.Join(' ', command.Args)}", 1),
        };
        var service = new PullExecutionBackgroundService(
            hostClient, inspector, executionProvider, DeterministicAnalyzer(executionProvider), new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()), new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        var (id, model) = Assert.Single(hostClient.SubmittedModels);
        Assert.Equal(requestId, id);
        Assert.Equal("abc123", model.BaseCommit);
        Assert.Equal("Lib", Assert.Single(model.Components).Name);
        Assert.Empty(hostClient.SubmittedReports);
        Assert.Empty(hostClient.SubmittedFailures);
        // The agent loop never started: no chat client was ever requested.
        Assert.Null(chat.LastClient);
        Assert.Single(executionProvider.ClosedSessions);
    }

    [Fact]
    public async Task ExecuteAsync_WhenExtractionFails_SubmitsAFailureForTheAnalysisRequest()
    {
        var requestId = Guid.NewGuid();
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(requestId, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null, InspectionRequestKind.Analysis)],
            repositoryUrl: "https://example.invalid/acme.git");
        var (inspector, executionProvider) = BuildInspector("unused");
        executionProvider.Respond = command => command.Args is ["rev-parse", ..]
            ? new(false, null, "not a git repository", 1)
            : new(true, "", null, 1);
        var service = new PullExecutionBackgroundService(
            hostClient, inspector, executionProvider, DeterministicAnalyzer(executionProvider), new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()), new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Empty(hostClient.SubmittedModels);
        var failure = Assert.Single(hostClient.SubmittedFailures);
        Assert.Equal(requestId, failure.Id);
        Assert.Contains("not a git repository", failure.Reason);
        Assert.Single(executionProvider.ClosedSessions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("def456")]
    public async Task ExecuteAsync_AStaticQualityRequest_IsExaminedAtTheCommitTheHostSettled(string? settled)
    {
        var requestId = Guid.NewGuid();
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(requestId, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null, InspectionRequestKind.StaticQuality)],
            repositoryUrl: "https://example.invalid/acme.git")
        {
            SettledCommit = settled,
        };
        var chat = new FakeChatClientProvider("should never be asked");
        var (inspector, executionProvider) = BuildInspector(chat);
        executionProvider.Respond = command => new(true, command.Args is ["rev-parse", ..] ? "abc123\n" : "", null, 1);
        var service = new PullExecutionBackgroundService(
            hostClient, inspector, executionProvider, DeterministicAnalyzer(executionProvider), new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()), new FakeWebRuntimeProvider(),
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(requestId, Assert.Single(hostClient.SubmittedExamResults).Id);
        var checkouts = executionProvider.ExecutedCommands.Where(c => c.Command.Args is ["checkout", ..]).Select(c => c.Command.Args[^1]);
        Assert.Equal(settled is null ? [] : [settled], checkouts);
        Assert.Null(chat.LastClient);
        Assert.Single(executionProvider.ClosedSessions);
    }

    private static async Task<(FakeHostApiClient Host, FakeChatClientProvider Chat)> RunWithBrowserAsync(
        FakeWebRuntimeProvider webRuntime, string? deploymentUrl, FakeChatClientProvider chat)
    {
        var hostClient = new FakeHostApiClient(
            [new ClaimedInspectionRequest(Guid.NewGuid(), Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, InspectionRequestStatus.Running, null)])
        {
            DeploymentUrl = deploymentUrl,
        };
        var (inspector, executionProvider) = BuildInspector(chat);
        var service = new PullExecutionBackgroundService(
            hostClient,
            inspector,
            executionProvider,
            DeterministicAnalyzer(executionProvider),
            new FakeStaticQualityExam(),
            CloneWith(executionProvider, new FakeGitCredentialSource()),
            webRuntime,
            new FakeWorkerSelfUpdater(),
            Options.Create(new PullExecutionOptions { PollInterval = TimeSpan.FromMilliseconds(20) }),
            NullLogger<PullExecutionBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await hostClient.WaitForOutcomeAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);
        return (hostClient, chat);
    }

    private static AIFunction TypeTool() =>
        AIFunctionFactory.Create((string element, string text) => $"typed into {element}", "browser_type");

    [Fact]
    public async Task ExecuteAsync_WithADeploymentTheWorkerMayOpen_GivesTheAgentTheBrowserAndClosesIt()
    {
        var call = new FunctionCallContent("call-1", "browser_type", new Dictionary<string, object?> { ["element"] = "Name field", ["text"] = "Ada Lovelace" });
        var client = new FakeChatClient(
            [new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]))], new ChatResponse(new ChatMessage(ChatRole.Assistant, "nothing found")));
        var webRuntime = new FakeWebRuntimeProvider([TypeTool()]);

        var (host, _) = await RunWithBrowserAsync(webRuntime, "https://dev.example.com/app", new FakeChatClientProvider([client]));

        Assert.Equal(["https://dev.example.com/app"], webRuntime.Opened);
        Assert.Equal(1, webRuntime.Closed);
        var toolCall = Assert.Single(Assert.Single(host.SubmittedReports).ToolCalls);
        Assert.Equal("browser_type", toolCall.Tool);
        Assert.True(toolCall.Success);

        // Where it typed is in the trace; what it typed is not.
        Assert.Equal("Name field", toolCall.Summary);
        var prompt = string.Join('\n', client.LastMessages!.Select(m => m.Text));
        Assert.Contains("https://dev.example.com/app", prompt);
        Assert.Contains("SIGN_IN_PASSWORD", prompt);
    }

    [Fact]
    public async Task ExecuteAsync_WithADeploymentTheWorkerMayNotOpen_InspectsTheRepositoryAndSaysSoInTheTrace()
    {
        var (host, _) = await RunWithBrowserAsync(new FakeWebRuntimeProvider(), "https://dev.example.com", new FakeChatClientProvider("nothing found"));

        var toolCall = Assert.Single(Assert.Single(host.SubmittedReports).ToolCalls);
        Assert.Equal("OpenBrowser", toolCall.Tool);
        Assert.False(toolCall.Success);
    }

    [Fact]
    public async Task ExecuteAsync_WithoutADeployment_DoesNotAskForABrowser()
    {
        var webRuntime = new FakeWebRuntimeProvider([TypeTool()]);

        var (host, _) = await RunWithBrowserAsync(webRuntime, deploymentUrl: null, new FakeChatClientProvider("nothing found"));

        Assert.Empty(webRuntime.Opened);
        Assert.Empty(Assert.Single(host.SubmittedReports).ToolCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAnAllowedBrowserCannotStart_FailsTheRequestAsAnEnvironmentFailure()
    {
        var webRuntime = new FakeWebRuntimeProvider(failure: new RunFailedException("no browser", FailureCause.Environment));

        var (host, _) = await RunWithBrowserAsync(webRuntime, "https://dev.example.com", new FakeChatClientProvider("unused"));

        Assert.Empty(host.SubmittedReports);
        Assert.Equal(FailureCause.Environment, Assert.Single(host.SubmittedFailures).Cause);
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheAgentFails_StillClosesTheBrowser()
    {
        var webRuntime = new FakeWebRuntimeProvider([TypeTool()]);

        var (host, _) = await RunWithBrowserAsync(
            webRuntime, "https://dev.example.com", new FakeChatClientProvider(responsesBeforeFinal: [], finalException: new InvalidOperationException("provider down")));

        Assert.Single(host.SubmittedFailures);
        Assert.Equal(1, webRuntime.Closed);
    }

    /// <summary>The analysis path with the language-model passes switched off — these tests cover the pull loop, not the passes.</summary>
    private static IProjectAnalyzer DeterministicAnalyzer(IExecutionRuntimeProvider runtime) =>
        new ProjectAnalyzer(new ProjectModelExtractor(runtime), new UnusedSynthesizer(), Options.Create(new AnalysisOptions { Synthesis = false }), NullLogger<ProjectAnalyzer>.Instance);

    private sealed class UnusedSynthesizer : IManualSynthesizer
    {
        public Task<ProjectModelPayload> SynthesizeAsync(ProjectModelPayload skeleton, ExecutionSessionHandle session, ProjectInfo project, string? language, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("synthesis is switched off in these tests");
    }
}
