using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Inspection;

public sealed class AppToolsTests
{
    private const string Run = "npm run dev & dotnet run";

    private static readonly ProjectInfo Project = new(Guid.NewGuid(), "acme", "https://example.invalid/acme.git", null, "Take orders.", "Reliable.", "The shop.");

    private readonly FakeApp _app = new();
    private readonly ToolCallTraceSink _trace = new();
    private RunOutputLedger _outputs = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<AppTools> ToolsAsync(params string[]? loaders) => ToolsAsync(TimeSpan.FromMinutes(1), loaders);

    private async Task<AppTools> ToolsAsync(TimeSpan maxIdle, string[]? loaders)
    {
        var session = new ExecutionSessionHandle("s");
        var runtime = new FakeExecutionRuntimeProvider { Respond = c => _app.Respond(c) ?? new(false, null, "exit code 1", 1) };
        _outputs = new RunOutputLedger(runtime, session);
        return new AppTools(runtime, session, (await _app.Browser().OpenAsync(session, Token))!, _outputs, _trace, TimeProvider.System,
            loaders is null ? null : new AppDatabase(runtime, session, new PreparedDatabase(FakeApp.Reset, "Database=shop", null), loaders))
        { MaxIdle = maxIdle };
    }

    [Fact]
    public async Task AnApplicationThatDoesNothingMore_IsNotWaitedFor()
    {
        (_app.Starts, _app.Hangs) = (false, true);
        var tools = await ToolsAsync(TimeSpan.FromSeconds(1), null);

        var answer = await tools.StartApp(Run, FakeApp.Address, Token);

        Assert.Contains("printed nothing and done nothing for 1 seconds. Nothing listens on any port. It printed:\nport 5432 refused", answer);
        Assert.Contains("did not open", Assert.Single(tools.Refusals));
    }

    [Fact]
    public async Task AnApplicationThatStillWorks_IsWaitedFor()
    {
        (_app.Starts, _app.Hangs) = (false, true);
        var asked = 0;
        _app.Activity = () =>
        {
            _app.IsUp = ++asked == 3;
            return $"120\n{asked * 1000}";
        };
        var tools = await ToolsAsync(TimeSpan.FromSeconds(1), null);

        Assert.Contains("Orders of today", await tools.StartApp(Run, FakeApp.Address, Token));
    }

    [Fact]
    public async Task AnApplication_IsTakenOnceSomebodyIsInside_AndItStartedAgain()
    {
        var tools = await ToolsAsync(null);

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
        var tools = await ToolsAsync(null);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        Assert.NotNull(tools.OwedRecords());

        await tools.ForRecordsAsync(["the calendar", "a second one of this record: Order"], Token);

        await tools.RecordRecords(FakeApp.PutRecords, "One calendar to order.", cancellationToken: Token);
        Assert.NotNull(tools.OwedRecords());
        Assert.Contains("1 of these 2 lines have no entry:\n1. the calendar\n2. a second one of this record: Order", await tools.FinishRecords(["calendar 1"], Token));
        Assert.Contains("for line 2 was not read back from the application", await tools.FinishRecords(["calendar 1", "order 77"], Token));
        await tools.FinishRecords(["calendar 1", "calendar 1 too"], Token);

        Assert.Null(tools.OwedRecords());
        Assert.Equal("One calendar to order.\nRead back, they are:\n[calendar 1]\nWhat testers begin with:\n- calendar 1\n- calendar 1 too", tools.App!.Records!.Notes);
        _app.Log.Clear();
        Assert.True(await tools.RestartAsync(Token));
        Assert.Equal(["end", $"start {Run}", "put records"], _app.Log);
        Assert.Equal("[calendar 1]", _app.Records);
        Assert.Null(tools.NotPutIn);
        _app.TakesRecords = false;
        await tools.RestartAsync(Token);
        Assert.NotNull(tools.NotPutIn);
    }

    [Fact]
    public async Task RecordsThatDidNotGoIn_AreNotTaken()
    {
        var tools = await ToolsAsync(null);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);

        var nothingStored = await tools.RecordRecords(FakeApp.OnlyReturns, "One calendar.", cancellationToken: Token);
        Assert.Contains("no request that stores something", nothingStored);
        Assert.Contains("Refused:\nPOST /orders 400 Name is required", nothingStored);
        Assert.Contains("Command failed", await tools.RecordRecords(FakeApp.PutRecords, "One calendar.", "sqlcmd -i /tmp/none.sql", Token));
        _app.Answered = "-";
        Assert.Contains("stood in an answer of the application", await tools.RecordRecords(FakeApp.PutRecords, "One calendar.", cancellationToken: Token));
        _app.TakesRecords = false;
        Assert.Contains("400 Name is required", await tools.RecordRecords(FakeApp.PutRecords, "One calendar.", cancellationToken: Token));
        Assert.Contains("400 Name is required", tools.OwedRecords());
        Assert.Null(tools.App!.Records);

        await tools.ForRecordsAsync(["orders"], Token);
        Assert.Contains("line 1 cannot be begun", await tools.FinishRecords(["none: its orders come from another system"], Token));
        Assert.NotNull(tools.OwedRecords());
        await tools.FinishRecords(["none: its orders come from another system"], Token);

        Assert.Null(tools.OwedRecords());
    }

    [Fact]
    public async Task RecordsAlreadyTaken_Stay_WhenALaterTryFails()
    {
        var tools = await ToolsAsync(null);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        await tools.RecordRecords(FakeApp.PutRecords, "One calendar.", cancellationToken: Token);

        _app.TakesRecords = false;
        await tools.RecordRecords(FakeApp.PutRecords, "Two calendars.", cancellationToken: Token);

        Assert.Contains("One calendar.", tools.App!.Records!.Notes);
    }

    [Fact]
    public async Task AScriptThatLeavesOutWhatTheOneBeforePutIn_IsTakenOnlyWhenItIsSentAgain()
    {
        var tools = await ToolsAsync(null);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        Assert.Contains("2 x POST /calendars", await tools.RecordRecords(FakeApp.PutRecords, "Calendars.", cancellationToken: Token));

        _app.Stores = "orders";
        Assert.Contains("also stored something with POST /calendars", await tools.RecordRecords(FakeApp.PutRecords, "Orders.", cancellationToken: Token));
        Assert.Contains("Calendars.", tools.App!.Records!.Notes);

        await tools.RecordRecords(FakeApp.PutRecords, "Orders.", cancellationToken: Token);
        Assert.Contains("Orders.", tools.App!.Records!.Notes);
    }

    [Fact]
    public async Task TheDatabase_IsMadeCleanBeforeEveryStart()
    {
        var tools = await ToolsAsync([]);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        await tools.RecordRecords(FakeApp.PutRecords, "One calendar.", cancellationToken: Token);
        _app.Log.Clear();

        await tools.RestartAsync(Token);

        Assert.Equal(["end", FakeApp.Reset, $"start {Run}", "put records"], _app.Log);
    }

    [Fact]
    public async Task ADatabaseThatCanBeKept_IsKeptAsTheTesterLeavesIt_AndBroughtBackAtEveryStart()
    {
        var tools = await ToolsAsync(FakeApp.Loader);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);

        var offered = await tools.ForRecordsAsync(["the calendar"], Token);
        Assert.DoesNotContain(offered, t => t.Name == "RecordRecords");
        _app.Log.Clear();
        await tools.RestartApp(Token);
        Assert.DoesNotContain(FakeApp.Reset, _app.Log);

        // The program that builds the schema takes SQL files, but not without taking everything else away.
        Assert.Contains("drops the database", tools.RefuseCommand(CommandKind.Runs, $"cd /x && {FakeApp.Loader} 'Database=shop' seed.sql"));
        Assert.Contains("drops the database", tools.RefuseCommand(CommandKind.Runs, FakeApp.Reset));
        Assert.Null(tools.RefuseCommand(CommandKind.Runs, "/tmp/momos/query-postgres 'Database=shop' seed.sql"));

        // The tester ran out before it said anything about them.
        _app.Rows = "Order\t2\nLog\t0";
        await tools.KeepRecordsAsync(Token);

        Assert.Contains("Order 2", tools.App!.Records!.Notes);
        Assert.DoesNotContain("Log", tools.App.Records.Notes);
        _app.Log.Clear();
        await tools.RestartAsync(Token);
        Assert.Equal(["end", "bring back", $"start {Run}"], _app.Log);
        Assert.Null(tools.RefuseCommand(CommandKind.Runs, FakeApp.Reset));
    }

    [Fact]
    public async Task RecordsThatAreGoneAfterTheNextStart_AreNotPromisedToTheTesters()
    {
        var tools = await ToolsAsync(FakeApp.Loader);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        await tools.ForRecordsAsync(["the calendar"], Token);

        _app.Rows = "Order\t2\nLog\t0";
        _app.RowsAfterStart = "Order\t0\nLog\t0";
        await tools.KeepRecordsAsync(Token);

        Assert.Null(tools.App!.Records);
        Assert.Contains("gone after the next start", tools.WithoutRecords);
        Assert.Contains("Order", tools.WithoutRecords);
    }

    [Fact]
    public async Task WhatBuildsTheDatabaseAnew_IsNoPartOfTheStart_AndNotRunWhileTheApplicationIsUsed()
    {
        var tools = await ToolsAsync(FakeApp.Loader);

        Assert.Contains("builds the database anew", await tools.StartApp($"{FakeApp.Loader} 'Database=shop' schema && {Run}", FakeApp.Address, Token));
        Assert.DoesNotContain(_app.Log, l => l.StartsWith("start", StringComparison.Ordinal));

        var refused = tools.RefuseReplacing(CommandKind.Runs, $"echo 'SELECT 1' | {FakeApp.Loader} 'Database=shop'");
        Assert.Contains("all records gone", refused);
        Assert.Contains("/tmp/momos/query-postgres", refused);
        Assert.Null(tools.RefuseReplacing(CommandKind.Runs, "/tmp/momos/query-postgres 'Database=shop' 'SELECT 1'"));
        Assert.Null(tools.RefuseReplacing(CommandKind.Reads, $"cat {FakeApp.Loader}.cs"));
    }

    [Fact]
    public async Task ADatabaseIntoWhichNothingWasPut_IsNotKept()
    {
        var tools = await ToolsAsync(FakeApp.Loader);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        await tools.ForRecordsAsync(["the calendar"], Token);

        Assert.Contains("no request or query", await tools.FinishRecords(["order 77"], Token));
        await tools.KeepRecordsAsync(Token);

        Assert.Null(tools.App!.Records);
        _app.Log.Clear();
        await tools.RestartAsync(Token);
        Assert.Contains(FakeApp.Reset, _app.Log);
    }

    [Fact]
    public async Task WhoSaysThatNothingCanBePutIn_IsToldWhatTheEmptyTablesNeed()
    {
        var tools = await ToolsAsync(FakeApp.Loader);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        await tools.ForRecordsAsync(["the calendar"], Token);
        Assert.Contains("/tmp/momos/query-", await tools.WhatRecordsNeed(["[dbo].[Item]", "Order"], Token));

        _app.Rows = "Order\t2\nItem\t0\nLog\t0";
        var answer = await tools.FinishRecords(["none: there is no product"], Token);

        Assert.Contains("have no row yet: Item.", answer);
        Assert.Equal("Noted. Finish now.", await tools.FinishRecords(["none: there is no product"], Token));
    }

    [Fact]
    public async Task WhoOnlyReads_IsToldToTry()
    {
        var tools = await ToolsAsync(null);
        for (var i = 0; i < 12; i++)
        {
            Assert.Null(tools.RefuseCommand(CommandKind.Reads));
            _outputs.AddCommand("cat", ["Program.cs"], "code", null);
        }

        Assert.Contains("call StartApp", tools.RefuseCommand(CommandKind.Reads));
        Assert.Null(tools.RefuseCommand(CommandKind.Runs));
    }

    [Fact]
    public async Task WhoPutsRecordsIn_AndOnlyLooks_IsStopped_UntilARecordIsThere()
    {
        var tools = await ToolsAsync(FakeApp.Loader);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        await tools.ForRecordsAsync(["the calendar"], Token);

        // A look at the application between the reads: it begins the count of reads in a row anew.
        async Task<int> ReadsUntilRefusedAsync()
        {
            for (var reads = 0; ; reads++)
            {
                if (await tools.RefuseCommandAsync(CommandKind.Reads, "cat a.sql", Token) is { } refusal)
                {
                    Assert.Contains("WhatRecordsNeed", refusal);
                    return reads;
                }

                _outputs.AddCommand("cat", ["a.sql"], "code", null);
                if (reads % 5 == 4)
                {
                    _outputs.AddBrowserCall("browser_snapshot", "", "- heading");
                }
            }
        }

        Assert.Equal(20, await ReadsUntilRefusedAsync());
        Assert.Equal(0, await ReadsUntilRefusedAsync());
        Assert.Null(await tools.RefuseCommandAsync(CommandKind.Runs, "/tmp/momos/query-postgres 'Database=shop' 'INSERT INTO log VALUES (1)'", Token));

        // One that was refused lets the tester look up why, and no more.
        _outputs.AddCommand("/tmp/momos/query-postgres", ["Database=shop", "INSERT INTO log VALUES (1)"], null, "violates a check");
        Assert.Equal(4, await ReadsUntilRefusedAsync());

        _app.Rows = "Order\t1\nLog\t0";
        Assert.Equal(20, await ReadsUntilRefusedAsync());
        _app.Rows = "Order\t9\nLog\t0";
        Assert.Equal(0, await ReadsUntilRefusedAsync());

        await tools.KeepRecordsAsync(Token);
        Assert.Null(await tools.RefuseCommandAsync(CommandKind.Reads, "cat a.sql", Token));
    }

    [Fact]
    public async Task WhatRecordsNeed_IsAskedOfTheDatabase_TableByTable()
    {
        var tools = await ToolsAsync(FakeApp.Loader);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);
        Assert.Contains(await tools.ForRecordsAsync(["the calendar"], Token), t => t.Name == "WhatRecordsNeed");

        Assert.StartsWith("Rejected", await tools.WhatRecordsNeed([" "], Token), StringComparison.Ordinal);
        Assert.StartsWith("needs of Order, Log\n", await tools.WhatRecordsNeed([" Order", "Log"], Token), StringComparison.Ordinal);
        Assert.Contains(_trace.Calls, c => c is { Tool: "WhatRecordsNeed", Summary: "Order, Log" });
    }

    [Fact]
    public async Task WhatTheRecordsOfTheListNeed_IsAskedBeforehand()
    {
        var tools = await ToolsAsync(FakeApp.Loader);
        await tools.StartApp(Run, FakeApp.Address, Token);
        await tools.RecordApp("admin", Token);

        await tools.ForRecordsAsync(["the calendar", "a second one of this record: Order: nothing enforces it"], Token);

        Assert.StartsWith("needs of Order\n", tools.NeedsOfListed, StringComparison.Ordinal);
        var prompt = InspectionPrompts.Records(Project, ["the calendar"], null, tools.App!, tools.FillsDatabase, tools.NeedsOfListed);
        Assert.Contains("needs of Order", prompt);
        Assert.DoesNotContain("Send the application's own requests", prompt);

        await tools.ForRecordsAsync(["the calendar"], Token);
        Assert.Null(tools.NeedsOfListed);
        Assert.Contains("Send the application's own requests", InspectionPrompts.Records(Project, ["the calendar"], null, tools.App!, tools.FillsDatabase, tools.NeedsOfListed));
    }

    [Fact]
    public async Task WhatACommandPrinted_ComesBack_WhenNothingOpens()
    {
        _app.Starts = false;
        var tools = await ToolsAsync(null);

        Assert.Contains("port 5432 refused", await tools.StartApp(Run, FakeApp.Address, Token));
        Assert.Contains("port 5432 refused", tools.Owed());
        Assert.StartsWith("Rejected: call StartApp first.", await tools.RecordApp("x", Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnApplicationThatNeedsWhatItsCommandDoesNotStart_IsNotTaken()
    {
        _app.Detaches = true;
        var tools = await ToolsAsync(null);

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
        var tools = await ToolsAsync(null);

        Assert.StartsWith("Rejected:", await tools.StartApp(Run, address, Token), StringComparison.Ordinal);
        Assert.Empty(_app.Log);
    }

    [Fact]
    public async Task GivingUp_LeavesNothingOwed()
    {
        var tools = await ToolsAsync(null);
        Assert.NotNull(tools.Owed());

        tools.GiveUpApp("It is a desktop application.");

        Assert.Null(tools.Owed());
    }
}
