using IronHive.Agent.Tracking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Momos.Worker.Agent;

namespace Momos.Worker.Tests.Agent;

public sealed class TokenBudgetTests
{
    private static ChatResponse Reply(long tokens) =>
        new(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = new UsageDetails { TotalTokenCount = tokens } };

    private static UsageLimitingChatClient Client(params ChatResponse[] replies) => Client(int.MaxValue, replies);

    private static UsageLimitingChatClient Client(int sessionLimit, params ChatResponse[] replies) =>
        new(new FakeChatClient(replies[..^1], replies[^1]),
            new UsageLimiter(new UsageLimitsConfig { MaxSessionTokens = sessionLimit, StopOnLimit = true }), TimeProvider.System);

    [Fact]
    public async Task TheSessionLimit_HoldsOnlyWhereThereIsNoBudget()
    {
        var client = Client(100, Reply(250), Reply(250), Reply(250));

        using (TokenBudget.Enter(new TokenBudget(1_000)))
        {
            await client.GetResponseAsync("a", cancellationToken: TestContext.Current.CancellationToken);
            await client.GetResponseAsync("b", cancellationToken: TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<UsageLimitExceededException>(() => client.GetResponseAsync("c", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OutsideAnyScope_CallsGoThroughWithNoBudgetCurrent()
    {
        var client = Client(Reply(500), Reply(500));

        await client.GetResponseAsync("a", cancellationToken: TestContext.Current.CancellationToken);
        await client.GetResponseAsync("b", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(TokenBudget.Current);
    }

    [Fact]
    public async Task InsideAScope_UsageIsChargedToItAndItsParent()
    {
        var total = new TokenBudget(1_000);
        var chapter = new TokenBudget(600, total);
        var client = Client(Reply(250));

        using (TokenBudget.Enter(chapter))
        {
            await client.GetResponseAsync("a", cancellationToken: TestContext.Current.CancellationToken);
        }

        Assert.Equal(250, chapter.Used);
        Assert.Equal(250, total.Used);
        Assert.Null(TokenBudget.Current);
    }

    [Fact]
    public async Task WhatTheServerHadKept_CountsATenth()
    {
        var total = new TokenBudget(1_000);
        var pass = new TokenBudget(600, total);
        var client = Client(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            Usage = new UsageDetails { TotalTokenCount = 1_000, CachedInputTokenCount = 900 },
        });

        using (TokenBudget.Enter(pass))
        {
            await client.GetResponseAsync("a", cancellationToken: TestContext.Current.CancellationToken);
        }

        Assert.Equal((190, 900, 1), (pass.Used, pass.Cached, pass.Calls));
        Assert.Equal((190, 900, 1), (total.Used, total.Cached, total.Calls));
    }

    [Fact]
    public async Task AnExhaustedScope_StopsTheNextCallBeforeItReachesTheModel()
    {
        var chapter = new TokenBudget(100);
        var client = Client(Reply(150), Reply(1));

        using (TokenBudget.Enter(chapter))
        {
            await client.GetResponseAsync("first", cancellationToken: TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<UsageLimitExceededException>(() => client.GetResponseAsync("second", cancellationToken: TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task ABudgetSpentAcrossScopes_StopsTheNextCall()
    {
        var total = new TokenBudget(300);
        var client = Client(Reply(200), Reply(200), Reply(1));

        using (TokenBudget.Enter(new TokenBudget(1_000, total)))
        {
            await client.GetResponseAsync("chapter one", cancellationToken: TestContext.Current.CancellationToken);
        }

        using (TokenBudget.Enter(new TokenBudget(1_000, total)))
        {
            await client.GetResponseAsync("chapter two", cancellationToken: TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<UsageLimitExceededException>(() => client.GetResponseAsync("chapter two, again", cancellationToken: TestContext.Current.CancellationToken));
        }

        Assert.True(total.IsExhausted);
    }

    [Fact]
    public async Task EveryCallIsTimed_AlsoOneThatFails()
    {
        var clock = new FakeTimeProvider();
        var total = new TokenBudget(1_000);
        var pass = new TokenBudget(600, total);
        var model = new FakeChatClient([Reply(10)], new HttpRequestException("endpoint down")) { Clock = clock, Delay = TimeSpan.FromSeconds(8) };
        var client = new UsageLimitingChatClient(model, new UsageLimiter(new UsageLimitsConfig()), clock);

        Assert.Equal(TimeSpan.Zero, total.AverageCall);
        using (TokenBudget.Enter(pass))
        {
            await client.GetResponseAsync("a", cancellationToken: TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetResponseAsync("b", cancellationToken: TestContext.Current.CancellationToken));
        }

        Assert.Equal((1, 2, TimeSpan.FromSeconds(8)), (total.Calls, total.TimedCalls, total.AverageCall));
        Assert.Equal(TimeSpan.FromSeconds(8), pass.AverageCall);
    }

    [Fact]
    public void ANonPositiveLimit_IsRefused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new TokenBudget(0));
}
