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
    public async Task AnApplication_IsTakenOnceSomebodyIsInside_AndItStartedAgain()
    {
        var tools = await ToolsAsync();

        Assert.Contains("Orders of today", await tools.StartApp(Run, FakeApp.Address, Token));
        _app.OpenPage = "open page localhost with 1";
        Assert.Contains("asks for a password", await tools.RecordApp("admin / admin", Token));
        _app.OpenPage = "open page  with 0"; // about:blank
        Assert.Contains("no page of the application", await tools.RecordApp("admin / admin", Token));
        Assert.Contains("no page of the application", tools.Owed());
        _app.OpenPage = "open page localhost with 0";
        await tools.RecordApp("admin / admin", Token);

        Assert.Equal(new RunningApp(Run, FakeApp.Address, "admin / admin"), tools.App);
        Assert.Null(tools.Owed());
        Assert.Equal(2, tools.Refusals.Count);
        Assert.Equal(["end", $"start {Run}", "end", $"start {Run}"], _app.Log);
        Assert.DoesNotContain(_trace.Calls, c => c.Summary.Contains("dotnet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RecordsThatWentIn_ArePutInAfterEveryStart()
    {
        var tools = await ToolsAsync();
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        Assert.NotNull(tools.OwedRecords());

        await tools.RecordRecords(FakeApp.PutRecords, FakeApp.ListRecords, "One calendar to order.", Token);

        Assert.Null(tools.OwedRecords());
        Assert.Contains("One calendar to order.", tools.App!.Records);
        Assert.Contains("[calendar 1]", tools.App.Records);
        _app.Log.Clear();
        Assert.True(await tools.RestartAsync(Token));
        Assert.Equal(["end", $"start {Run}", "put records"], _app.Log);
        Assert.Equal("[calendar 1]", _app.Records);
    }

    [Fact]
    public async Task RecordsThatDidNotGoIn_AreNotTaken()
    {
        var tools = await ToolsAsync();
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);

        // Something that works, but puts nothing in.
        Assert.Contains("the same before and after", await tools.RecordRecords(FakeApp.ListRecords, FakeApp.ListRecords, "One calendar.", Token));
        _app.TakesRecords = false;
        Assert.Contains("400 Name is required", await tools.RecordRecords(FakeApp.PutRecords, FakeApp.ListRecords, "One calendar.", Token));
        Assert.Contains("400 Name is required", tools.OwedRecords());
        Assert.Null(tools.App!.RecordsCommand);

        tools.GiveUpRecords("Its orders come from another system.");

        Assert.Null(tools.OwedRecords());
        Assert.Contains("Its orders come from another system.", tools.App.Records);
    }

    [Fact]
    public async Task RecordsAlreadyTaken_Stay_WhenALaterTryFails()
    {
        var tools = await ToolsAsync();
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        await tools.RecordRecords(FakeApp.PutRecords, FakeApp.ListRecords, "One calendar.", Token);

        _app.TakesRecords = false;
        await tools.RecordRecords(FakeApp.PutRecords, FakeApp.ListRecords, "Two calendars.", Token);
        tools.GiveUpRecords("No more go in.");

        Assert.Equal(FakeApp.PutRecords, tools.App!.RecordsCommand);
        Assert.Contains("One calendar.", tools.App.Records);
    }

    [Fact]
    public async Task WhoOnlyReads_IsToldToTry()
    {
        var tools = await ToolsAsync();
        for (var i = 0; i < 12; i++)
        {
            Assert.Null(tools.RefuseCommand(CommandKind.Reads));
            _outputs.AddCommand("cat", ["Program.cs"], "code", null);
        }

        Assert.Contains("call StartApp", tools.RefuseCommand(CommandKind.Reads));
        Assert.Null(tools.RefuseCommand(CommandKind.Runs));
    }

    [Fact]
    public async Task WhatACommandPrinted_ComesBack_WhenNothingOpens()
    {
        _app.Starts = false;
        var tools = await ToolsAsync();

        Assert.Contains("port 5432 refused", await tools.StartApp(Run, FakeApp.Address, Token));
        Assert.Contains("port 5432 refused", tools.Owed());
        Assert.StartsWith("Rejected: call StartApp first.", await tools.RecordApp("x", Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnApplicationThatNeedsWhatItsCommandDoesNotStart_IsNotTaken()
    {
        _app.Detaches = true;
        var tools = await ToolsAsync();

        await tools.StartApp(Run, FakeApp.Address, Token);

        Assert.Contains("still listens after everything StartApp started was ended:\ndotnet run\n", await tools.RecordApp("admin", Token));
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
