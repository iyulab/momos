using IronHive.Agent.Loop;
using IronHive.Agent.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Momos.Worker;
using Momos.Worker.Execution;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Agent;

/// <summary>
/// Proves Momos's own agent wiring (<c>AddIronHiveAgentEngine</c>) runs a
/// full turn end-to-end, with a fake provider standing in for the real
/// LLM backend — no network required.
/// </summary>
public class AgentLoopSmokeTests
{
    [Fact]
    public async Task RunAsync_ThroughDiWiredAgentLoop_ReturnsFakeProviderReply()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(new FakeChatClientProvider("hello from momos"));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IExecutionRuntimeProvider>(new FakeExecutionRuntimeProvider());
        services.AddSingleton<IHostApiClient>(new FakeHostApiClient([]));
        services.AddIronHiveAgentEngine();
        await using var provider = services.BuildServiceProvider();

        var factory = provider.GetRequiredService<IAgentLoopFactory>();
        var agentLoop = await factory.CreateAsync(new AgentLoopFactoryOptions
        {
            Provider = "fake",
            Model = "fake-model",
        }, TestContext.Current.CancellationToken);

        var response = await agentLoop.RunAsync("hi", TestContext.Current.CancellationToken);

        Assert.Contains("hello from momos", response.Content);
    }
}
