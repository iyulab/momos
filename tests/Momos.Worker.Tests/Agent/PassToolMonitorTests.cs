using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Momos.Worker.Agent;

namespace Momos.Worker.Tests.Agent;

public sealed class PassToolMonitorTests
{
    private static string RunCommand(string command) => $"ran {command}";

    private static string ProposeClaim(int count) => $"Recorded {count}.";

    private static string Explode() => throw new InvalidOperationException("boom");

    private static string Cancel() => throw new OperationCanceledException();

    private static (AIFunction Read, AIFunction Propose) Tools(PassToolMonitor monitor)
    {
        var tools = monitor.Watch(
        [
            AIFunctionFactory.Create(RunCommand, "RunCommand"),
            AIFunctionFactory.Create(ProposeClaim, "ProposeClaim"),
        ]);
        return (tools[0], tools[1]);
    }

    private static async Task<string> Text(AIFunction tool, AIFunctionArguments args) =>
        (await tool.InvokeAsync(args)) switch
        {
            string s => s,
            System.Text.Json.JsonElement e => e.GetString()!,
            var other => other?.ToString() ?? string.Empty,
        };

    private static AIFunctionArguments Read(string command) => new() { ["command"] = command };

    [Fact]
    public async Task EveryCall_IsCountedByTool()
    {
        var monitor = new PassToolMonitor(readsBeforeNudge: 10);
        var (read, propose) = Tools(monitor);

        await Text(read, Read("ls"));
        await Text(read, Read("cat"));
        await Text(propose, new() { ["count"] = 1 });

        Assert.Equal(2, monitor.CallsTo("RunCommand"));
        Assert.Equal(1, monitor.CallsTo("ProposeClaim"));
        Assert.Equal("ProposeClaim 1, RunCommand 2", monitor.Summary());
    }

    [Fact]
    public async Task ACallWhoseArgumentsCannotBeBound_IsAnsweredWithWhy_AndCountedAsFailed()
    {
        var monitor = new PassToolMonitor(readsBeforeNudge: 10);
        var (_, propose) = Tools(monitor);

        var answer = await Text(propose, new() { ["count"] = "not a number" });

        Assert.StartsWith("Rejected: this call could not be carried out (", answer, StringComparison.Ordinal);
        Assert.Equal(1, monitor.FailedCallsTo("ProposeClaim"));
        Assert.Equal("ProposeClaim 1 (1 failed)", monitor.Summary());
    }

    [Fact]
    public async Task AToolThatThrows_IsAnsweredInsteadOfFailingTheTurn()
    {
        var monitor = new PassToolMonitor(readsBeforeNudge: 10);
        var tool = Assert.Single(monitor.Watch([AIFunctionFactory.Create(Explode, "Explode")]));

        var answer = await Text(tool, []);

        Assert.Contains("InvalidOperationException", answer, StringComparison.Ordinal);
        Assert.Equal(1, monitor.Failed);
    }

    [Fact]
    public async Task ACancelledCall_StillCancels()
    {
        var monitor = new PassToolMonitor(readsBeforeNudge: 10);
        var tool = Assert.Single(monitor.Watch([AIFunctionFactory.Create(Cancel, "Slow")]));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.InvokeAsync([], TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ReadsInARow_GetAReminderToPropose_AndAProposalResetsTheCount()
    {
        var monitor = new PassToolMonitor(readsBeforeNudge: 3);
        var (read, propose) = Tools(monitor);

        Assert.Equal("ran a", await Text(read, Read("a")));
        Assert.Equal("ran b", await Text(read, Read("b")));
        var third = await Text(read, Read("c"));
        Assert.StartsWith("ran c", third, StringComparison.Ordinal);
        Assert.Contains("3 reads in a row without a proposal", third, StringComparison.Ordinal);

        Assert.Equal("ran d", await Text(read, Read("d"))); // the reminder restarts the count
        await Text(propose, new() { ["count"] = 1 });
        Assert.Equal("ran e", await Text(read, Read("e")));
        Assert.Equal("ran f", await Text(read, Read("f")));
        Assert.Contains("without a proposal", await Text(read, Read("g")), StringComparison.Ordinal);
        Assert.Equal(2, monitor.Nudges);
    }

    [Theory]
    [InlineData("RunCommand", true)]
    [InlineData("browser_click", true)]
    [InlineData("ProposeSuspicion", false)]
    public void UsingTheApplication_CountsAsReading(string tool, bool reading) => Assert.Equal(reading, PassToolMonitor.IsReading(tool));

    [Fact]
    public async Task ABudgetNearlySpent_IsAnnounced_AndReadingStops()
    {
        var budget = new TokenBudget(1_000);
        var monitor = new PassToolMonitor(readsBeforeNudge: 10, wrapUp: new(budget, "Finish now."));
        var (read, propose) = Tools(monitor);

        budget.Charge(799);
        Assert.Equal("ran a", await Text(read, Read("a")));

        budget.Charge(1);
        var announced = await Text(propose, new() { ["count"] = 1 });
        Assert.StartsWith("Recorded 1.", announced, StringComparison.Ordinal);
        Assert.Contains("200 of 1,000 tokens are left. Finish now.", announced, StringComparison.Ordinal);

        var refused = await Text(read, Read("b"));
        Assert.DoesNotContain("ran b", refused, StringComparison.Ordinal);
        Assert.Contains("Finish now.", refused, StringComparison.Ordinal);
        Assert.Equal(1, monitor.RefusedReads);
        Assert.Equal("Recorded 2.", await Text(propose, new() { ["count"] = 2 })); // proposals go on, without repeating it
    }

    [Fact]
    public async Task WhatThePassCannotBeFinishedWithout_StillRuns()
    {
        var budget = new TokenBudget(1_000);
        var monitor = new PassToolMonitor(readsBeforeNudge: 10, wrapUp: new(budget, "Finish now.", IsNeeded: tool => tool == "RunCommand"));
        var (read, _) = Tools(monitor);
        budget.Charge(900);

        Assert.StartsWith("ran a", await Text(read, Read("a")), StringComparison.Ordinal);
        Assert.Equal("ran b", await Text(read, Read("b")));
        Assert.Equal(0, monitor.RefusedReads);
    }

    [Fact]
    public async Task ModelCallsNearlyUsedUp_AreAnnounced_AndReadingStops()
    {
        var budget = new TokenBudget(1_000_000);
        var monitor = new PassToolMonitor(readsBeforeNudge: 10, wrapUp: new(budget, "Finish now.", Calls: 10));
        var (read, _) = Tools(monitor);

        for (var i = 0; i < 7; i++)
        {
            budget.Charge(1);
        }

        Assert.Equal("ran a", await Text(read, Read("a")));

        budget.Charge(1);
        Assert.Contains("2 of 10 answers are left. Finish now.", await Text(read, Read("b")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TimeNearlyUp_IsAnnounced_AndReadingStops()
    {
        var clock = new FakeTimeProvider();
        var monitor = new PassToolMonitor(readsBeforeNudge: 10, wrapUp: new(new TokenBudget(1_000), "Finish now.", new(clock, TimeSpan.FromSeconds(100))));
        var (read, _) = Tools(monitor);

        clock.Advance(TimeSpan.FromSeconds(79));
        Assert.Equal("ran a", await Text(read, Read("a")));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains("20 seconds are left. Finish now.", await Text(read, Read("b")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASharedBudgetNearlySpent_StopsReading_EvenWhenThePassHasSpentLittle()
    {
        var all = new TokenBudget(10_000);
        var monitor = new PassToolMonitor(readsBeforeNudge: 10, wrapUp: new(new TokenBudget(1_000, all), "Finish now."));
        var (read, _) = Tools(monitor);

        Assert.Equal("ran a", await Text(read, Read("a")));
        all.Charge(9_850);

        Assert.Contains("150 of 1,000 tokens are left. Finish now.", await Text(read, Read("b")), StringComparison.Ordinal);
    }
}
