using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Inspection;

public sealed class AppToolsTests
{
    private const string Run = "npm run dev & dotnet run";

    private readonly FakeApp _app = new();
    private readonly ToolCallTraceSink _trace = new();
    private RunOutputLedger _outputs = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<AppTools> ToolsAsync()
    {
        var session = new ExecutionSessionHandle("s");
        var runtime = new FakeExecutionRuntimeProvider { Respond = c => _app.Respond(c) ?? new(false, null, "exit code 1", 1) };
        _outputs = new RunOutputLedger(runtime, session);
        return new AppTools(runtime, session, (await _app.Browser().OpenAsync(session, Token))!, _outputs, _trace, TimeProvider.System);
    }

    [Fact]
    public async Task AnApplication_IsTakenOnceSomebodyWasInside_AndItStartedAgain()
    {
        var tools = await ToolsAsync();

        _outputs.AddBrowserCall("browser_snapshot", "", "- heading \"Orders of last year\"");
        Assert.Contains("Orders of today", await tools.StartApp(Run, FakeApp.Address, Token));
        Assert.StartsWith("Rejected: Shown must come from the browser", await tools.RecordApp("admin / admin", "Orders of last year", Token), StringComparison.Ordinal);
        _outputs.AddBrowserCall("browser_snapshot", "", "- heading \"Orders of today\"");
        Assert.Contains("enough of it to recognize", await tools.RecordApp("admin / admin", "Orders", Token));
        await tools.RecordApp("admin / admin", "Orders of today", Token);

        Assert.Equal(new RunningApp(Run, FakeApp.Address, "admin / admin"), tools.App);
        Assert.Null(tools.Owed());
        Assert.Equal(["end", $"start {Run}", "end", $"start {Run}"], _app.Log);
        Assert.DoesNotContain(_trace.Calls, c => c.Summary.Contains("dotnet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhatWasTaken_Stays_WhenALaterTryFails()
    {
        var tools = await ToolsAsync();
        await tools.StartApp(Run, FakeApp.Address, Token);
        _outputs.AddBrowserCall("browser_snapshot", "", "- heading \"Orders of today\"");
        Assert.Contains("the testers after you have it", await tools.RecordApp("admin", "Orders of today", Token));

        _app.Starts = false;
        await tools.StartApp("npm run dev-with-records", FakeApp.Address, Token);
        await tools.RecordApp("admin, with records", "Orders of next year", Token);

        Assert.Equal(new RunningApp(Run, FakeApp.Address, "admin"), tools.App);
        Assert.Null(tools.Owed());
        Assert.StartsWith("Rejected: Shown must come from the browser", Assert.Single(tools.Refusals), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatACommandPrinted_ComesBack_WhenNothingOpens()
    {
        _app.Starts = false;
        var tools = await ToolsAsync();

        Assert.Contains("port 5432 refused", await tools.StartApp(Run, FakeApp.Address, Token));
        Assert.Contains("port 5432 refused", tools.Owed());
        Assert.StartsWith("Rejected: call StartApp first.", await tools.RecordApp("x", "Orders of today", Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnApplicationThatNeedsWhatItsCommandDoesNotStart_IsNotTaken()
    {
        _app.Detaches = true;
        var tools = await ToolsAsync();

        await tools.StartApp(Run, FakeApp.Address, Token);
        _outputs.AddBrowserCall("browser_snapshot", "", "- heading \"Orders of today\"");

        Assert.Contains("still listens after everything StartApp started was ended:\ndotnet run\n", await tools.RecordApp("admin", "Orders of today", Token));
        Assert.Null(tools.App);
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("http://192.168.0.1/")]
    [InlineData("localhost:5173")]
    public async Task OnlyTheSandboxItself_IsOpened(string address)
    {
        var tools = await ToolsAsync();

        Assert.StartsWith("Rejected:", await tools.StartApp(Run, address, Token), StringComparison.Ordinal);
        Assert.Empty(_app.Log);
    }

    [Fact]
    public async Task GivingUp_LeavesNothingOwed()
    {
        var tools = await ToolsAsync();
        Assert.NotNull(tools.Owed());

        tools.GiveUpApp("It is a desktop application.");

        Assert.Null(tools.Owed());
    }
}
