using IronHive.Agent.Loop;
using IronHive.Agent.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Momos.Worker.Agent;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Agent;

/// <summary>
/// Covers the factory's session wiring: one code-beaker session per
/// <see cref="IAgentLoopFactory.CreateAsync(CancellationToken)"/> call,
/// closed when the returned loop is disposed (<see cref="SessionScopedAgentLoop"/>).
/// </summary>
public class MomosAgentLoopFactoryTests
{
    private static (IAgentLoopFactory Factory, FakeExecutionRuntimeProvider ExecutionProvider) Build(string reply)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(new FakeChatClientProvider(reply));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        var executionProvider = new FakeExecutionRuntimeProvider();
        services.AddSingleton<IExecutionRuntimeProvider>(executionProvider);
        // MomosAgentLoopFactory needs an IHostApiClient to build the knowledge-query tool --
        // this file's tests don't exercise that tool, so an empty fake is enough.
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine();
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IAgentLoopFactory>(), executionProvider);
    }

    [Fact]
    public async Task CreateAsync_OpensExactlyOneExecutionSession()
    {
        var (factory, executionProvider) = Build("hi");

        await factory.CreateAsync(TestContext.Current.CancellationToken);

        var session = Assert.Single(executionProvider.CreatedSessions);
        Assert.Equal("dotnet", session.Language);
    }

    [Fact]
    public async Task CreateAsync_CalledTwice_OpensASeparateSessionEachTime()
    {
        var (factory, executionProvider) = Build("hi");

        await factory.CreateAsync(TestContext.Current.CancellationToken);
        await factory.CreateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, executionProvider.CreatedSessions.Count);
    }

    [Fact]
    public async Task DisposingTheReturnedLoop_ClosesTheSessionItOpened()
    {
        var (factory, executionProvider) = Build("hi");
        var agentLoop = await factory.CreateAsync(TestContext.Current.CancellationToken);

        var disposable = Assert.IsAssignableFrom<IAsyncDisposable>(agentLoop);
        await disposable.DisposeAsync();

        var closed = Assert.Single(executionProvider.ClosedSessions);
        Assert.Equal("fake-session-1", closed.SessionId);
    }

    [Fact]
    public async Task RunAsync_StillReturnsTheFakeProviderReply()
    {
        var (factory, _) = Build("hello from momos");
        var agentLoop = await factory.CreateAsync(TestContext.Current.CancellationToken);

        var response = await agentLoop.RunAsync("hi", TestContext.Current.CancellationToken);

        Assert.Contains("hello from momos", response.Content);
    }

    /// <summary>
    /// The provider sends no thinking controls when <see cref="ChatOptions.Reasoning"/> is unset,
    /// which lets a reasoning model think before every reply. The engine's chat-client pipeline
    /// must therefore ask for no reasoning explicitly on every model call the loop makes.
    /// </summary>
    [Fact]
    public async Task RunAsync_TheChatClientIsAskedForNoReasoning()
    {
        var services = new ServiceCollection();
        var chatClientProvider = new FakeChatClientProvider("hi");
        services.AddSingleton<IChatClientProvider>(chatClientProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IExecutionRuntimeProvider>(new FakeExecutionRuntimeProvider());
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine();
        var factory = services.BuildServiceProvider().GetRequiredService<IAgentLoopFactory>();

        var agentLoop = await factory.CreateAsync(TestContext.Current.CancellationToken);
        await agentLoop.RunAsync("look for problems in this repository", TestContext.Current.CancellationToken);

        var reasoning = chatClientProvider.LastClient?.LastOptions?.Reasoning;
        Assert.NotNull(reasoning);
        Assert.Equal(ReasoningEffort.None, reasoning!.Effort);
    }

    /// <summary>
    /// Proves the tool survives <c>IToolRetriever</c> (registered as
    /// <c>KeywordToolRetriever</c> — see <see cref="ServiceCollectionExtensions.AddIronHiveAgentEngine"/>)
    /// on its way from <c>AgentOptions.Tools</c> to what the chat client actually receives.
    /// Wiring the tool into <c>AgentOptions</c> alone would be dead code if a keyword-based
    /// retriever filtered it back out for a prompt that shares no keywords with its name/description.
    /// </summary>
    /// <summary>
    /// Mirrors <see cref="RunAsync_TheChatClientActuallyReceivesTheCodeExecutionTool"/> for the
    /// knowledge-query tool: proves that an inspection loop actually gets <c>KnowledgeQueryTools</c> onto
    /// the chat client's tool list, not just into <c>AgentOptions.Tools</c> where a keyword-based
    /// retriever could silently drop it (see <c>ToolRetrievalOptions.AlwaysInclude</c> in
    /// <see cref="MomosAgentLoopFactory"/>).
    /// </summary>
    [Fact]
    public async Task AnInspectionLoop_GivesTheChatClientTheKnowledgeQueryTool()
    {
        var services = new ServiceCollection();
        var chatClientProvider = new FakeChatClientProvider("hi");
        services.AddSingleton<IChatClientProvider>(chatClientProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IExecutionRuntimeProvider>(new FakeExecutionRuntimeProvider());
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine();
        var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IInspectionAgentLoopFactory>();
        var session = new ExecutionSessionHandle("test-session");

        var agentLoop = await factory.CreateInspectionLoopAsync(session, Guid.NewGuid(), [], [], "Test it.", new PassToolMonitor(6),
            new InspectionRecord(new FakeExecutionRuntimeProvider(), session), CancellationToken.None);
        await agentLoop.RunAsync("look for problems in this repository", TestContext.Current.CancellationToken);

        var tools = chatClientProvider.LastClient?.LastOptions?.Tools;
        Assert.NotNull(tools);
        Assert.Contains(tools!, t => t.Name == nameof(KnowledgeQueryTools.QueryProjectKnowledge));
    }

    /// <summary>
    /// Same setup, but through the plain <c>CreateAsync(options, cancellationToken)</c> overload
    /// (no session, no <c>projectId</c>) -- proves the tool is genuinely conditional on a
    /// project being known, not always present regardless of what the previous test's
    /// assertion alone could show.
    /// </summary>
    [Fact]
    public async Task CreateAsync_WithoutAProjectId_DoesNotGiveTheChatClientTheKnowledgeQueryTool()
    {
        var services = new ServiceCollection();
        var chatClientProvider = new FakeChatClientProvider("hi");
        services.AddSingleton<IChatClientProvider>(chatClientProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IExecutionRuntimeProvider>(new FakeExecutionRuntimeProvider());
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine();
        var factory = services.BuildServiceProvider().GetRequiredService<IAgentLoopFactory>();

        var agentLoop = await factory.CreateAsync(TestContext.Current.CancellationToken);
        await agentLoop.RunAsync("look for problems in this repository", TestContext.Current.CancellationToken);

        var tools = chatClientProvider.LastClient?.LastOptions?.Tools;
        Assert.NotNull(tools);
        Assert.DoesNotContain(tools!, t => t.Name == nameof(KnowledgeQueryTools.QueryProjectKnowledge));
    }

    [Fact]
    public async Task RunAsync_TheChatClientActuallyReceivesTheCodeExecutionTool()
    {
        var services = new ServiceCollection();
        var chatClientProvider = new FakeChatClientProvider("hi");
        services.AddSingleton<IChatClientProvider>(chatClientProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IExecutionRuntimeProvider>(new FakeExecutionRuntimeProvider());
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine();
        var factory = services.BuildServiceProvider().GetRequiredService<IAgentLoopFactory>();
        var agentLoop = await factory.CreateAsync(TestContext.Current.CancellationToken);

        await agentLoop.RunAsync("look for problems in this repository", TestContext.Current.CancellationToken);

        var tools = chatClientProvider.LastClient?.LastOptions?.Tools;
        Assert.NotNull(tools);
        Assert.Contains(tools!, t => t.Name == nameof(CodeExecutionTools.RunCommand));
    }

    /// <summary>
    /// Receipt on <c>ChatOptions.Tools</c> (the test above) is necessary but not
    /// sufficient — nothing in <c>AgentLoop.RunAsync</c> itself invokes a requested
    /// <see cref="FunctionCallContent"/>; it only extracts it into an (unexecuted)
    /// <c>ToolCallResult</c>. Actual invocation is <c>Microsoft.Extensions.AI</c>'s
    /// <c>FunctionInvokingChatClient</c> middleware's job, which only runs if the chat
    /// client passed to <see cref="IronHive.Agent.Providers.IChatClientFactory"/> is
    /// wrapped with it (<see cref="Momos.Worker.ServiceCollectionExtensions.AddIronHiveAgentEngine"/>).
    /// This drives a real tool call through a real <see cref="AgentLoop"/> end to end and
    /// checks the execution provider actually ran it — the one signal the tool-retrieval
    /// test above cannot give.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenTheChatClientRequestsTheCodeExecutionTool_ActuallyExecutesIt()
    {
        var toolCall = new FunctionCallContent(
            "call-1",
            nameof(CodeExecutionTools.RunCommand),
            new Dictionary<string, object?> { ["command"] = "dotnet", ["args"] = new[] { "build" } });
        var chatClientProvider = new FakeChatClientProvider(
            responsesBeforeFinal: [new ChatResponse(new ChatMessage(ChatRole.Assistant, [toolCall]))],
            finalResponse: new ChatResponse(new ChatMessage(ChatRole.Assistant, "no issues found")));
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(chatClientProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        var executionProvider = new FakeExecutionRuntimeProvider
        {
            NextResult = new ExecutionCommandResult(true, "build succeeded", null, 100),
        };
        services.AddSingleton<IExecutionRuntimeProvider>(executionProvider);
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine();
        var factory = services.BuildServiceProvider().GetRequiredService<IAgentLoopFactory>();
        var agentLoop = await factory.CreateAsync(TestContext.Current.CancellationToken);

        var response = await agentLoop.RunAsync("look for problems in this repository", TestContext.Current.CancellationToken);

        Assert.NotNull(executionProvider.LastExecuted);
        Assert.Equal("dotnet", executionProvider.LastExecuted!.Value.Command.Name);
        Assert.Contains("no issues found", response.Content);
    }

    /// <summary>
    /// <see cref="AgentLoop"/> itself has no field referencing a usage limiter (confirmed by
    /// reflection — <c>AgentServicesOptions.UsageLimits</c> registers a
    /// <c>IronHive.Agent.Tracking.UsageLimiter</c> in DI that the loop never reads), so the
    /// only place a session-token cap can actually stop a runaway tool-call loop is the chat
    /// client itself. This drives a real multi-turn loop past its configured
    /// <see cref="AgentLoopLimitsOptions.MaxSessionTokens"/> and checks the *next* turn is
    /// refused before it ever reaches the fake provider — proving
    /// <see cref="UsageLimitingChatClient"/> is actually wired into the request path
    /// (<see cref="ServiceCollectionExtensions.AddIronHiveAgentEngine"/>), not just present
    /// as an unused class.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenSessionTokenUsageExceedsTheConfiguredLimit_StopsBeforeTheNextModelCall()
    {
        var toolCall = new FunctionCallContent(
            "call-1",
            nameof(CodeExecutionTools.RunCommand),
            new Dictionary<string, object?> { ["command"] = "dotnet", ["args"] = new[] { "build" } });
        var overLimitResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, [toolCall]))
        {
            Usage = new UsageDetails { TotalTokenCount = 1_000 },
        };
        var chatClientProvider = new FakeChatClientProvider(
            responsesBeforeFinal: [overLimitResponse],
            finalResponse: new ChatResponse(new ChatMessage(ChatRole.Assistant, "should never be reached")));
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(chatClientProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IExecutionRuntimeProvider>(new FakeExecutionRuntimeProvider
        {
            NextResult = new ExecutionCommandResult(true, "build succeeded", null, 100),
        });
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine(new AgentLoopLimitsOptions { MaxSessionTokens = 10 });
        var factory = services.BuildServiceProvider().GetRequiredService<IAgentLoopFactory>();
        var agentLoop = await factory.CreateAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<UsageLimitExceededException>(
            () => agentLoop.RunAsync("look for problems in this repository", TestContext.Current.CancellationToken));
    }

    private static readonly AgentContextOptions DefaultContext =
        new(MaxCommandOutputChars: 8_000, MaxContextTokens: 32_000, ProtectedToolTokens: 8_000);

    private static IAnalysisAgentLoopFactory AnalysisFactory(FakeChatClientProvider chatClientProvider)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(chatClientProvider);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IExecutionRuntimeProvider>(new FakeExecutionRuntimeProvider());
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine();
        return services.BuildServiceProvider().GetRequiredService<IAnalysisAgentLoopFactory>();
    }

    [Fact]
    public async Task AnAnalysisLoop_GetsTheProposalToolsButNeverReportFinding()
    {
        var chatClientProvider = new FakeChatClientProvider("hi");
        var proposal = AIFunctionFactory.Create((string topic) => "Recorded.", "ProposeClaim");

        var loop = await AnalysisFactory(chatClientProvider).CreateAnalysisLoopAsync(
            new ExecutionSessionHandle("s"), Guid.NewGuid(), [proposal], model: null, "rules", DefaultContext, new PassToolMonitor(6), CancellationToken.None);
        await loop.RunAsync("zzz unrelated words", TestContext.Current.CancellationToken);

        var names = chatClientProvider.LastClient!.LastOptions!.Tools!.Select(t => t.Name).ToList();
        Assert.Contains("ProposeClaim", names);
        Assert.Contains(nameof(CodeExecutionTools.RunCommand), names);
        Assert.Contains(nameof(KnowledgeQueryTools.QueryProjectKnowledge), names);
        Assert.DoesNotContain(nameof(FindingReportingTools.ReportFinding), names);
    }

    [Fact]
    public async Task AnAnalysisLoop_SendsTheSystemPromptItWasGiven()
    {
        var chatClientProvider = new FakeChatClientProvider("hi");

        var loop = await AnalysisFactory(chatClientProvider).CreateAnalysisLoopAsync(
            new ExecutionSessionHandle("s"), Guid.NewGuid(), [], model: null, "You write a manual.", DefaultContext, new PassToolMonitor(6), CancellationToken.None);
        await loop.RunAsync("go", TestContext.Current.CancellationToken);

        Assert.Contains(chatClientProvider.LastClient!.LastMessages!, m => m.Role == ChatRole.System && m.Text.Contains("You write a manual.", StringComparison.Ordinal));
    }

    /// <summary>
    /// Function invocation answers a call that throws with a generic failure the agent cannot act on;
    /// the monitor answers with what went wrong and counts it, so a pass whose proposals never reached
    /// a rule shows up in its telemetry.
    /// </summary>
    [Fact]
    public async Task AnAnalysisLoop_AnswersACallWithUnusableArguments_AndTheMonitorCountsIt()
    {
        var chat = new FakeChatClient(
            [new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("c1", "ProposeClaim", new Dictionary<string, object?> { ["count"] = "many" })]))],
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        var proposal = AIFunctionFactory.Create((int count) => "Recorded.", "ProposeClaim");
        var monitor = new PassToolMonitor(6);

        var loop = await AnalysisFactory(new FakeChatClientProvider([chat])).CreateAnalysisLoopAsync(
            new ExecutionSessionHandle("s"), Guid.NewGuid(), [proposal], model: null, "system", DefaultContext, monitor, CancellationToken.None);
        await loop.RunAsync("go", TestContext.Current.CancellationToken);

        var answer = Assert.Single(chat.LastMessages!.SelectMany(m => m.Contents.OfType<FunctionResultContent>()));
        Assert.Contains("Rejected: this call could not be carried out", answer.Result?.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, monitor.FailedCallsTo("ProposeClaim"));
    }

    /// <summary>The model reached its output limit inside the call: what is there of the arguments binds, and must not run.</summary>
    [Fact]
    public async Task ACallThatArrivesCutOff_IsAnsweredWithWhy_AndNotRun()
    {
        var chat = new FakeChatClient(
            [new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("c1", "ProposeClaim", new Dictionary<string, object?> { ["count"] = 1 }) { Exception = new InvalidOperationException("the output limit was reached") }]))],
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        var ran = false;
        var proposal = AIFunctionFactory.Create((int count) => { ran = true; return "Recorded."; }, "ProposeClaim");
        var monitor = new PassToolMonitor(6);

        var loop = await AnalysisFactory(new FakeChatClientProvider([chat])).CreateAnalysisLoopAsync(
            new ExecutionSessionHandle("s"), Guid.NewGuid(), [proposal], model: null, "system", DefaultContext, monitor, CancellationToken.None);
        await loop.RunAsync("go", TestContext.Current.CancellationToken);

        Assert.False(ran);
        var answer = Assert.Single(chat.LastMessages!.SelectMany(m => m.Contents.OfType<FunctionResultContent>()));
        Assert.Contains("the output limit was reached", answer.Result?.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, monitor.FailedCallsTo("ProposeClaim"));
    }

    /// <summary>
    /// A pass is one user message followed by many tool rounds, all inside function invocation. Every
    /// round re-sends the whole conversation, so without per-round masking each earlier command output
    /// rides along in full on every later model call.
    /// </summary>
    [Fact]
    public async Task AnAnalysisLoop_MasksOldToolOutputs_BeforeLaterModelCalls()
    {
        var big = new string('x', 5_000);
        var turns = Enumerable.Range(0, 6)
            .Select(i => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"c{i}", "Echo", new Dictionary<string, object?> { ["text"] = i + big[1..] })])))
            .ToList();
        var chat = new FakeChatClient(turns, new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        var echo = AIFunctionFactory.Create((string text) => text, "Echo");

        var loop = await AnalysisFactory(new FakeChatClientProvider([chat])).CreateAnalysisLoopAsync(
            new ExecutionSessionHandle("s"), Guid.NewGuid(), [echo], model: null, "system",
            new AgentContextOptions(MaxCommandOutputChars: 8_000, MaxContextTokens: 32_000, ProtectedToolTokens: 2_000), new PassToolMonitor(100), CancellationToken.None);
        await loop.RunAsync("go", TestContext.Current.CancellationToken);

        var toolTexts = chat.LastMessages!.SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(r => r.Result?.ToString() ?? "").ToList();
        Assert.Equal(6, toolTexts.Count);
        Assert.True(toolTexts.Take(4).All(t => t.Length < big.Length), "tool outputs older than the protected rounds were sent in full");
        Assert.True(toolTexts.Skip(4).All(t => t.Length == big.Length), "the protected recent rounds were masked");
    }

    /// <summary>
    /// An inspection reads an unfamiliar repository, so one listing can be larger than the model's
    /// whole window, and many ordinary outputs add up to it. Neither may reach the model.
    /// </summary>
    [Fact]
    public async Task AnInspectionLoop_KeepsItsConversationInsideTheModelsWindow()
    {
        const int outputs = 12;
        var turns = Enumerable.Range(0, outputs)
            .Select(i => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"c{i}", nameof(CodeExecutionTools.RunCommand), new Dictionary<string, object?> { ["command"] = "find", ["args"] = new[] { $"src{i}" } })])))
            .ToList();
        var chat = new FakeChatClient(turns, new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(new FakeChatClientProvider([chat]));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IExecutionRuntimeProvider>(new FakeExecutionRuntimeProvider
        {
            NextResult = new ExecutionCommandResult(true, string.Concat(Enumerable.Repeat("./src/file.cs\n", 100_000)), null, 100),
        });
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine(new AgentLoopLimitsOptions { MaxCommandOutputChars = 4_000, ProtectedToolTokens = 2_000 });

        var loop = await services.BuildServiceProvider().GetRequiredService<IAgentLoopFactory>().CreateAsync(TestContext.Current.CancellationToken);
        await loop.RunAsync("look for problems in this repository", TestContext.Current.CancellationToken);

        var toolTexts = chat.LastMessages!.SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(r => r.Result?.ToString() ?? "").ToList();
        Assert.Equal(outputs, toolTexts.Count);
        Assert.Contains("[Output truncated: 1400000 characters in all", toolTexts[^1], StringComparison.Ordinal);
        Assert.All(toolTexts, t => Assert.True(t.Length < 4_500));
        Assert.True(toolTexts[0].Length < 1_000, "an old tool output was sent in full");
    }

    /// <summary>A run cut at its round limit ends like a finished one; the trace must tell them apart.</summary>
    [Theory]
    [InlineData(2, true)]
    [InlineData(10, false)]
    public async Task AnInspectionLoop_LeavesATraceEntry_WhenItUsedAllItsRounds(int maxRounds, bool expected)
    {
        var turns = Enumerable.Range(0, 2)
            .Select(i => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"c{i}", nameof(CodeExecutionTools.RunCommand), new Dictionary<string, object?> { ["command"] = "ls" })])))
            .ToList();
        var chat = new FakeChatClient(turns, new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(new FakeChatClientProvider([chat]));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IExecutionRuntimeProvider>(new FakeExecutionRuntimeProvider
        {
            NextResult = new ExecutionCommandResult(true, "src", null, 1),
        });
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine(new AgentLoopLimitsOptions { MaxIterationsPerRequest = maxRounds });

        var session = new ExecutionSessionHandle("s");
        var record = new InspectionRecord(new FakeExecutionRuntimeProvider(), session);
        var loop = await services.BuildServiceProvider().GetRequiredService<IInspectionAgentLoopFactory>()
            .CreateInspectionLoopAsync(session, Guid.NewGuid(), [], [], "Test it.", new PassToolMonitor(6), record, CancellationToken.None);
        await loop.RunAsync("look for problems in this repository", TestContext.Current.CancellationToken);

        Assert.Equal(expected, record.ToolCalls.Calls.Any(c => c.Tool == "RoundLimit" && !c.Success));
    }

    private static async Task<InspectionRecord> RunInspectionAsync(FakeChatClient chat)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(new FakeChatClientProvider([chat]));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        var execution = new FakeExecutionRuntimeProvider { NextResult = new ExecutionCommandResult(true, "src", null, 1) };
        services.AddSingleton<IExecutionRuntimeProvider>(execution);
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine();

        var session = new ExecutionSessionHandle("s");
        var record = new InspectionRecord(execution, session);
        var loop = await services.BuildServiceProvider().GetRequiredService<IInspectionAgentLoopFactory>()
            .CreateInspectionLoopAsync(session, Guid.NewGuid(), [], [], "Test it.", new PassToolMonitor(6), record, CancellationToken.None);
        await loop.RunAsync("look for problems in this repository", TestContext.Current.CancellationToken);
        return record;
    }

    private static ChatResponse Command(int id, string command) => new(new ChatMessage(ChatRole.Assistant,
        [new FunctionCallContent($"c{id}", nameof(CodeExecutionTools.RunCommand), new Dictionary<string, object?> { ["command"] = command })]));

    [Fact]
    public async Task AnInspectionLoop_IsEnded_WhenItKeepsMakingTheSameCall()
    {
        var chat = new FakeChatClient(
            Enumerable.Range(0, 20).Select(i => Command(i, "ls")), new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

        var record = await RunInspectionAsync(chat);

        Assert.Equal(3, record.ToolCalls.Calls.Count(c => c.Tool == nameof(CodeExecutionTools.RunCommand)));
        var note = Assert.Single(record.ToolCalls.Calls, c => c.Tool == "RepeatedCall");
        Assert.False(note.Success);
        Assert.Contains(nameof(CodeExecutionTools.RunCommand), note.Summary, StringComparison.Ordinal);
    }

    /// <summary>A check that still fails after an edit gives the same output again; that is no reason to stop.</summary>
    [Fact]
    public async Task AnInspectionLoop_MayRunTheSameCommandAgain_AfterDoingSomethingElse()
    {
        var chat = new FakeChatClient(
            Enumerable.Range(0, 12).Select(i => Command(i, i % 2 == 0 ? "test" : $"edit{i}")), new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

        var record = await RunInspectionAsync(chat);

        Assert.Equal(12, record.ToolCalls.Calls.Count);
        Assert.All(record.ToolCalls.Calls, c => Assert.Equal(nameof(CodeExecutionTools.RunCommand), c.Tool));
    }

    [Fact]
    public async Task AnInspectionLoop_TriesAModelCallAgain_WhenTheConnectionDropped()
    {
        var chat = new FakeChatClient([Command(0, "ls")], new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")))
        {
            FailSecondCallWith = new HttpRequestException(HttpRequestError.ConnectionError, "connection reset"),
        };

        var record = await RunInspectionAsync(chat);

        Assert.Equal(3, chat.Calls);
        Assert.Single(record.ToolCalls.Calls);
    }
}
