using System.Text.RegularExpressions;
using Docker.DotNet;
using System.Net.Http.Headers;
using CodeBeaker.Core.Interfaces;
using CodeBeaker.Core.Sessions;
using CodeBeaker.Core.Storage;
using CodeBeaker.Runtimes.Docker;
using CodeBeaker.Runtimes.Native;
using IronHive.Agent.Context;
using IronHive.Agent.Extensions;
using IronHive.Agent.Loop;
using IronHive.Agent.Providers;
using IronHive.Agent.Tracking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Momos.Worker.Agent;
using Momos.Worker.Analysis;
using Momos.Worker.Analysis.Synthesis;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.Quality;
using Momos.Worker.SelfUpdate;
using YEnclave;
using YEnclave.Client;

namespace Momos.Worker;

public static partial class ServiceCollectionExtensions
{
    /// <summary>Which images local sandboxes run on; without it, the ones published with the CodeBeaker version in use.</summary>
    private const string DockerSection = "Momos:Worker:Docker";

    public static IServiceCollection AddMomosWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<GpuStackLlmOptions>()
            .Bind(configuration.GetSection(GpuStackLlmOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<IChatClientProvider, GpuStackChatClientProvider>();

        // code-beaker as an in-process execution sandbox: Docker and native are both
        // registered so RuntimeSelector's Security preference
        // has an isolated runtime to actually pick when one is reachable, instead of
        // always resolving to the unsandboxed native fallback — leaving only native
        // registered made that preference a no-op regardless of host state. Node/Python
        // stay unregistered: Worker doesn't detect a checked-out repo's language yet
        // (still "dotnet" below), so they'd add untestable, unreachable code (YAGNI).
        services.AddSingleton<ISessionStore, InMemorySessionStore>();
        services.AddSingleton<IExecutionRuntime, NativeProcessRuntime>();
        services
            .AddOptions<DockerRuntimeOptions>()
            .Bind(configuration.GetSection(DockerSection))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ImageTag), $"{DockerSection}:{nameof(DockerRuntimeOptions.ImageTag)} must not be empty")
            .Validate(
                o => o.Services.All(s => ServiceName().IsMatch(s.Key) && !string.IsNullOrWhiteSpace(s.Value.Image)),
                $"{DockerSection}:{nameof(DockerRuntimeOptions.Services)} entries need an {nameof(DockerServiceOptions.Image)} and a name of letters, digits and hyphens")
            .ValidateOnStart();
        services.AddSingleton<IExecutionRuntime>(sp => new DockerRuntime(sp.GetRequiredService<IOptions<DockerRuntimeOptions>>().Value));
        services.AddSingleton<ISessionManager, SessionManager>();
        services.AddSingleton<IProjectModelExtractor, ProjectModelExtractor>();
        services
            .AddOptions<AnalysisOptions>()
            .Bind(configuration.GetSection(AnalysisOptions.SectionName))
            .Validate(AnalysisOptions.IsValid, $"{AnalysisOptions.SectionName} limits must all be greater than zero")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IManualSynthesizer, ManualSynthesizer>();
        services.AddSingleton<IProjectAnalyzer, ProjectAnalyzer>();

        // The cheap ones first: the time limit takes the last ones.
        services.AddSingleton<IQualityCheck, LargeFilesAxis>();
        services.AddSingleton<IQualityCheck, SecretsAxis>();
        services.AddSingleton<IQualityCheck, DotNetCheck>();
        services
            .AddOptions<StaticQualityOptions>()
            .Bind(configuration.GetSection(StaticQualityOptions.SectionName))
            .Validate(o => o.MaxDuration > TimeSpan.Zero && o.MaxDuration < TimeSpan.FromDays(1), $"{StaticQualityOptions.SectionName}:{nameof(StaticQualityOptions.MaxDuration)} must be longer than zero and shorter than a day")
            .Validate(o => o.MaxTestDuration > TimeSpan.Zero && o.MaxTestDuration < TimeSpan.FromDays(1), $"{StaticQualityOptions.SectionName}:{nameof(StaticQualityOptions.MaxTestDuration)} must be longer than zero and shorter than a day")
            .ValidateOnStart();
        services.AddSingleton<IStaticQualityExam, StaticQualityExam>();
        services
            .AddOptions<GitCredentialOptions>()
            .Bind(configuration.GetSection(GitCredentialOptions.SectionName))
            .Validate(
                o => o.CredentialedRepositories.All(GitCredentialOptions.IsValidEntry),
                $"{GitCredentialOptions.SectionName}:CredentialedRepositories entries must be HTTPS repository or owner URLs without credentials, a query or a fragment")
            .ValidateOnStart();
        services.AddSingleton<IGitCredentialSource, HostGitCredentialSource>();
        services.AddExecutionSandbox(configuration);
        services
            .AddOptions<WebRuntimeOptions>()
            .Bind(configuration.GetSection(WebRuntimeOptions.SectionName))
            .Validate(
                WebRuntimeOptions.IsValid,
                $"{WebRuntimeOptions.SectionName}:Targets entries need an Origin (and AlsoAllowed origins) of scheme, host and port only, and Secrets named in upper case, digits and underscores whose values use only letters, digits and . _ ~ @ -")
            .ValidateOnStart();
        services.AddSingleton<IWebRuntimeProvider, PlaywrightWebRuntimeProvider>();

        var agentLoopLimits = configuration.GetSection(AgentLoopLimitsOptions.SectionName).Get<AgentLoopLimitsOptions>()
            ?? new AgentLoopLimitsOptions();
        if (!AgentLoopLimitsOptions.IsValid(agentLoopLimits))
        {
            throw new InvalidOperationException($"{AgentLoopLimitsOptions.SectionName} values must all be greater than zero");
        }

        services.AddIronHiveAgentEngine(agentLoopLimits);

        services
            .AddOptions<InspectionOptions>()
            .Bind(configuration.GetSection(InspectionOptions.SectionName))
            .Validate(InspectionOptions.IsValid, $"{InspectionOptions.SectionName} values must all be greater than zero")
            .ValidateOnStart();
        services.AddSingleton<IInspector, Inspector>();

        services
            .AddOptions<HostClientOptions>()
            .Bind(configuration.GetSection(HostClientOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services
            .AddOptions<PullExecutionOptions>()
            .Bind(configuration.GetSection(PullExecutionOptions.SectionName));

        services.AddSingleton(sp => new WorkerCapabilities(
            sp.GetRequiredService<IOptions<GitCredentialOptions>>().Value.CredentialedRepositories,
            [.. sp.GetRequiredService<IOptions<WebRuntimeOptions>>().Value.Targets.Select(t => t.Origin)]));
        services.AddHttpClient<IHostApiClient, HostApiClient>((sp, client) =>
        {
            var hostOptions = sp.GetRequiredService<IOptions<HostClientOptions>>().Value;
            client.BaseAddress = new Uri(hostOptions.BaseUrl);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hostOptions.ApiKey);
        });

        services
            .AddOptions<WorkerSelfUpdateOptions>()
            .Bind(configuration.GetSection(WorkerSelfUpdateOptions.SectionName));

        // A named client, not AddHttpClient<TClient, TImplementation> — that helper always
        // registers the typed client transient, but WorkerSelfUpdater carries instance state
        // (a last-suppressed-notice cache) that is only correct with exactly one instance per
        // process. Registering it explicitly as a singleton makes that an actual guarantee
        // rather than an accident of PullExecutionBackgroundService being its only consumer.
        services.AddHttpClient(nameof(WorkerSelfUpdater), client =>
        {
            // Unlike IHostApiClient's HttpClient above, this one talks to GitHub: say who is asking.
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("momos-worker", WorkerVersionInfo.Version));
        });
        services.AddSingleton<IWorkerSelfUpdater>(sp => new WorkerSelfUpdater(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(WorkerSelfUpdater)),
            sp.GetRequiredService<IOptions<WorkerSelfUpdateOptions>>(),
            sp.GetRequiredService<ILogger<WorkerSelfUpdater>>()));

        services.AddHostedService<PullExecutionBackgroundService>();

        return services;
    }

    // Where a session's sandbox is opened. A repository gets there the same way everywhere: the Worker
    // fetches it and uploads it, so no sandbox needs to reach the repository's host or is given a credential.
    private static void AddExecutionSandbox(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IRepositoryCheckout, BundleCheckout>();
        services
            .AddOptions<EnclaveOptions>()
            .Bind(configuration.GetSection(EnclaveOptions.SectionName))
            .Validate(
                EnclaveOptions.IsValid,
                $"{EnclaveOptions.SectionName} needs an http(s) BaseUrl without credentials, an ApiKey and a Preset, and limits greater than zero")
            .ValidateOnStart();

        var enclave = configuration.GetSection(EnclaveOptions.SectionName).Get<EnclaveOptions>() ?? new EnclaveOptions();
        if (!enclave.IsEnabled)
        {
            services.AddSingleton<CodeBeakerExecutionRuntimeProvider>();
            services.AddSingleton<IExecutionRuntimeProvider>(sp => sp.GetRequiredService<CodeBeakerExecutionRuntimeProvider>());
            services.AddSingleton<ISessionFileUpload>(sp => sp.GetRequiredService<CodeBeakerExecutionRuntimeProvider>());
            if (configuration.GetSection($"{DockerSection}:{nameof(DockerRuntimeOptions.Services)}").GetChildren().Any())
            {
                services.AddSingleton<ISessionServices, CodeBeakerSessionServices>();
            }

            // A Worker that was killed leaves its sandbox behind; nothing else would ever remove it.
            services.AddHostedService(sp => new DockerCleanupService(
                new DockerClientBuilder().Build(), sp.GetRequiredService<ILogger<DockerCleanupService>>()));
            return;
        }

        // A command answers when it ends, so a call may take as long as a command may; past that, nobody is answering.
        services.AddHttpClient(
            nameof(EnclaveExecutionRuntimeProvider),
            client => client.Timeout = enclave.CommandTimeout + TimeSpan.FromMinutes(1));
        services.AddSingleton<IEnclaveControl>(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<EnclaveOptions>>().Value;
            return new EnclaveControlClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(EnclaveExecutionRuntimeProvider)),
                new Uri(settings.BaseUrl!.TrimEnd('/') + "/"),
                settings.ApiKey!);
        });
        services.AddSingleton<EnclaveExecutionRuntimeProvider>();
        services.AddSingleton<IExecutionRuntimeProvider>(sp => sp.GetRequiredService<EnclaveExecutionRuntimeProvider>());
        services.AddSingleton<ISessionFileUpload>(sp => sp.GetRequiredService<EnclaveExecutionRuntimeProvider>());
    }

    /// <summary>
    /// Wires the provider-agnostic <c>ironhive-agent</c> plumbing that
    /// <c>AddIronHiveAgent()</c> itself leaves to the consumer — tool
    /// retrieval and chat-client resolution across the registered
    /// <see cref="IChatClientProvider"/>s. Callers must register at least one
    /// <see cref="IChatClientProvider"/> before calling this.
    /// </summary>
    public static IServiceCollection AddIronHiveAgentEngine(this IServiceCollection services, AgentLoopLimitsOptions? limits = null)
    {
        limits ??= new AgentLoopLimitsOptions();
        services.AddSingleton(limits);

        services.AddIronHiveAgent(o =>
        {
            // AgentLoop never actually reads this (confirmed by reflection: no
            // IUsageLimiter/UsageLimitsConfig field on the type) — set it anyway so the
            // UsageLimiter this registers in DI (below) carries momos's real limit, and so
            // a future IronHive.Agent version that does wire it through picks it up for
            // free. MaxSessionCost is left at the library default: GPUStack's self-hosted
            // model id has no pricing entry (confirmed: EstimatedCostUsd stays 0.00m), so a
            // cost cap would never trip for momos's current deployment — token count is the
            // real guard, see UsageLimitingChatClient.
            o.UsageLimits = new UsageLimitsConfig { MaxSessionTokens = limits.MaxSessionTokens, StopOnLimit = true };
        });

        services.AddSingleton<IToolRetriever, KeywordToolRetriever>();
        services.AddSingleton(sp =>
        {
            var providers = sp.GetServices<IChatClientProvider>().ToDictionary(p => p.ProviderName);

            // Without UseFunctionInvocation, AgentLoop.RunAsync only extracts a requested
            // FunctionCallContent into an unexecuted ToolCallResult — nothing ever calls
            // the AITool or reports its result back to the model. This decorator is what
            // actually runs CodeExecutionTools/FindingReportingTools and feeds their
            // results back for the next turn.
            //
            // ChatClientBuilder layers in call order — the *first* .Use()/.UseXxx() call
            // ends up outermost, the *last* ends up closest to the raw client (confirmed
            // empirically: reversing this once made UsageLimitingChatClient wrap the whole
            // multi-iteration FunctionInvokingChatClient call instead of each iteration of
            // it, so the pre-call check only ran once per RunAsync and never tripped).
            // UseFunctionInvocation must therefore come *first* so
            // UsageLimitingChatClient — registered last — ends up wrapping the raw
            // provider client directly, called once per tool-call iteration rather than
            // once per top-level RunAsync; that's the only vantage point that can stop a
            // runaway loop mid-flight instead of after every iteration already ran.
            //
            // The tool-round reducer sits between the two for the same reason: inside function
            // invocation it sees every round's request, which re-sends the whole conversation;
            // outside it would run once per turn, before the rounds that grow the conversation.
            //
            // ConfigureOptions, outermost, pins reasoning off unless a caller asks for it.
            // Leaving ChatOptions.Reasoning unset no longer means "no thinking": the provider
            // then sends no thinking controls at all and a reasoning model falls back to its own
            // default, which for the self-hosted models in use is to think before every reply —
            // an order of magnitude more output tokens per tool-call iteration. An explicit
            // ReasoningEffort.None keeps the agent's replies direct.
            var usageLimiter = sp.GetRequiredService<UsageLimiter>();
            return new MomosChatClientFactory(providers, (client, toolRoundContext) =>
            {
                var builder = client.AsBuilder()
                    .ConfigureOptions(o => o.Reasoning ??= new ReasoningOptions { Effort = ReasoningEffort.None })
                    .UseFunctionInvocation(configure: c => c.MaximumIterationsPerRequest = limits.MaxIterationsPerRequest);
                if (toolRoundContext is not null)
                {
                    builder = builder.UseToolRoundContext(toolRoundContext);
                }

                return builder.Use(inner => new UsageLimitingChatClient(inner, usageLimiter)).Build(sp);
            });
        });
        // Kept for consumers that resolve the library's factory directly; same pipeline, no reducer.
        services.AddSingleton(sp => sp.GetRequiredService<MomosChatClientFactory>().For(toolRoundContext: null));
        services.AddSingleton<MomosAgentLoopFactory>();
        services.AddSingleton<IAgentLoopFactory>(sp => sp.GetRequiredService<MomosAgentLoopFactory>());
        services.AddSingleton<IInspectionAgentLoopFactory>(sp => sp.GetRequiredService<MomosAgentLoopFactory>());
        services.AddSingleton<IAnalysisAgentLoopFactory>(sp => sp.GetRequiredService<MomosAgentLoopFactory>());

        return services;
    }

    /// <summary>A host name in the sandbox, and part of a container name.</summary>
    [GeneratedRegex("^[A-Za-z0-9]([A-Za-z0-9-]{0,40}[A-Za-z0-9])?$")]
    private static partial Regex ServiceName();
}
