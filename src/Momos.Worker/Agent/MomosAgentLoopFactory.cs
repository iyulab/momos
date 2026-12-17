using IronHive.Agent.Context;
using IronHive.Agent.ErrorRecovery;
using IronHive.Agent.Loop;
using IronHive.Agent.Providers;
using IronHive.Agent.Tracking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;

namespace Momos.Worker.Agent;

/// <summary>
/// Momos's implementation of <c>IronHive.Agent</c>'s <see cref="IAgentLoopFactory"/> —
/// the library registers the surrounding collaborators
/// (<see cref="IUsageTracker"/>,
/// <see cref="IErrorRecoveryService"/>) via <c>AddIronHiveAgent()</c> but leaves
/// the top-level factory and chat-client resolution to the consumer.
///
/// Every loop it builds gets a command tool bound to an execution session. The inspection and analysis
/// passes run against a session their caller owns (the repository is checked out into it before the first
/// pass) and add their own tools; <see cref="CreateAsync(AgentLoopFactoryOptions,CancellationToken)"/>
/// opens and owns one for a caller with no repository. A requested tool call is only ever invoked by the
/// chat client's <c>UseFunctionInvocation()</c> (see
/// <see cref="Momos.Worker.ServiceCollectionExtensions.AddIronHiveAgentEngine"/>).
/// </summary>
public sealed class MomosAgentLoopFactory(
    MomosChatClientFactory chatClients,
    IUsageTracker usageTracker,
    UsageLimiter usageLimiter,
    AgentLoopLimitsOptions limits,
    IErrorRecoveryService errorRecovery,
    IToolRetriever toolRetriever,
    IExecutionRuntimeProvider executionRuntimeProvider,
    IHostApiClient hostApiClient,
    ILoggerFactory loggerFactory) : IAgentLoopFactory, IInspectionAgentLoopFactory, IAnalysisAgentLoopFactory
{
    public Task<IAgentLoop> CreateAsync(CancellationToken cancellationToken = default) =>
        CreateAsync(new AgentLoopFactoryOptions(), cancellationToken);

    public async Task<IAgentLoop> CreateAsync(AgentLoopFactoryOptions options, CancellationToken cancellationToken = default)
    {
        // "native" is a placeholder until repo language detection exists —
        // NativeProcessRuntime's catch-all environment covers it without inventing a
        // result we can't observe.
        // Only reached by a caller with no repo to check out first (see
        // IInspectionAgentLoopFactory) — this factory owns this session's lifetime.
        var session = await executionRuntimeProvider.CreateSessionAsync(
            new ExecutionSessionRequest("native"), cancellationToken);
        var context = InspectionContext();
        var agentLoop = await BuildLoopAsync(
            options,
            [AIFunctionFactory.Create(new CodeExecutionTools(
                executionRuntimeProvider, session, new ToolCallTraceSink(), loggerFactory.CreateLogger<CodeExecutionTools>(), context.MaxCommandOutputChars).RunCommand)],
            context,
            cancellationToken);
        return new SessionScopedAgentLoop(agentLoop, executionRuntimeProvider, session);
    }

    public async Task<IAgentLoop> CreateAnalysisLoopAsync(
        ExecutionSessionHandle session, Guid projectId, IReadOnlyList<AIFunction> proposalTools, string? model, string systemPrompt,
        AgentContextOptions context, PassToolMonitor monitor, CancellationToken cancellationToken)
    {
        var toolCalls = new ToolCallTraceSink();
        var tools = new List<AIFunction>
        {
            AIFunctionFactory.Create(
                new CodeExecutionTools(executionRuntimeProvider, session, toolCalls, loggerFactory.CreateLogger<CodeExecutionTools>(), context.MaxCommandOutputChars).RunCommand),
            AIFunctionFactory.Create(
                new KnowledgeQueryTools(hostApiClient, projectId, toolCalls, loggerFactory.CreateLogger<KnowledgeQueryTools>()).QueryProjectKnowledge),
        };
        tools.AddRange(proposalTools);
        return await BuildLoopAsync(new AgentLoopFactoryOptions { Model = model, SystemPrompt = systemPrompt }, monitor.Watch(tools), context, cancellationToken);
    }

    public async Task<IAgentLoop> CreateInspectionLoopAsync(
        ExecutionSessionHandle session, Guid projectId, IReadOnlyList<AIFunction> passTools, IReadOnlyList<AIFunction> browserTools, string systemPrompt,
        PassToolMonitor monitor, InspectionRecord record, CancellationToken cancellationToken)
    {
        var context = InspectionContext();
        var tools = new List<AIFunction>
        {
            AIFunctionFactory.Create(
                new CodeExecutionTools(executionRuntimeProvider, session, record.ToolCalls, loggerFactory.CreateLogger<CodeExecutionTools>(), context.MaxCommandOutputChars, record.Outputs,
                    kind => record.RefuseCommand?.Invoke(kind)).RunCommand),
            AIFunctionFactory.Create(
                new KnowledgeQueryTools(hostApiClient, projectId, record.ToolCalls, loggerFactory.CreateLogger<KnowledgeQueryTools>()).QueryProjectKnowledge),
        };
        tools.AddRange(passTools);
        tools.AddRange(browserTools.Select(t => new TracedBrowserTool(t, record.ToolCalls, record.Outputs)));
        return await BuildLoopAsync(new AgentLoopFactoryOptions { SystemPrompt = systemPrompt }, monitor.Watch(tools), context, cancellationToken, record.ToolCalls);
    }

    private AgentContextOptions InspectionContext() => new(limits.MaxCommandOutputChars, limits.MaxContextTokens, limits.ProtectedToolTokens);

    private async Task<IAgentLoop> BuildLoopAsync(
        AgentLoopFactoryOptions options, IReadOnlyList<AIFunction> tools, AgentContextOptions context, CancellationToken cancellationToken,
        ToolCallTraceSink? roundLimitTrace = null)
    {
        // usageLimiter is a single process-wide instance (see
        // ServiceCollectionExtensions.AddIronHiveAgentEngine) tracked against by
        // UsageLimitingChatClient on every model call — reset it here so one loop's usage never
        // counts against the next. Safe because PullExecutionBackgroundService processes requests
        // strictly sequentially; this factory is not built concurrently for two overlapping
        // sessions. An analysis's passes are separate loops too; the allowance that spans them
        // is a TokenBudget, which this reset does not touch.
        usageLimiter.Reset();

        // Each loop gets its own manager rather than a shared one: a manager tracks one conversation's
        // goal and window, and each loop is its own conversation. The same manager goes to the loop
        // (once per turn) and to the reducer inside function invocation (every tool round), since a run
        // is one turn made of many rounds. The window is given, not looked up: a self-hosted model is
        // not in the library's catalog.
        var loopContext = ContextManager.ForModel(options.Model ?? "default", new CompactionConfig
        {
            MaxContextTokens = context.MaxContextTokens,
            EnableObservationMasking = true,
            ObservationMaskingProtectedTokens = context.ProtectedToolTokens,
            EnableToolResultCompaction = true,
            // Room for the note a capped output carries — cut at the bare cap, the note itself is what is lost.
            MaxToolResultChars = context.MaxCommandOutputChars + CodeExecutionTools.TruncationNoteRoom,
        }, summarizer: null);

        var clients = chatClients.For(loopContext);
        var chatClient = string.IsNullOrEmpty(options.Provider)
            ? await clients.CreateAsync(options.Model, cancellationToken)
            : await clients.CreateAsync(options.Provider, options.Model, cancellationToken);

        if (roundLimitTrace is not null)
        {
            chatClient = new RoundLimitNotingChatClient(chatClient, limits.MaxIterationsPerRequest, roundLimitTrace);
        }

        var agentOptions = new AgentOptions
        {
            SystemPrompt = options.SystemPrompt,
            ModelId = options.Model,
            Temperature = options.Temperature,
            MaxTokens = options.MaxTokens,
            // AgentOptions.Tools is IList<AITool> — List<AIFunction> isn't assignment-compatible
            // with it (IList<T> isn't covariant), so this is copied into the base AITool.
            Tools = [.. tools.Cast<AITool>()],
            // Momos's tool retriever (KeywordToolRetriever) scores tools against the
            // prompt's keywords and drops anything under its relevance threshold —
            // a filter meant for large, discoverable tool sets. None of these tools are
            // optional or query-dependent from the retriever's point of view (even the
            // knowledge-query tool, which is only situationally *useful*, must still be
            // visible to the agent every time it's present) — they must always survive
            // retrieval regardless of what the prompt happens to say.
            ToolRetrievalOptions = new ToolRetrievalOptions { AlwaysInclude = [.. tools.Select(t => t.Name)] },
        };

        return new AgentLoop(chatClient, agentOptions, usageTracker, loopContext, errorRecovery, toolRetriever);
    }
}
