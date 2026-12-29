using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Inspection;

public sealed class DatabaseToolsTests
{
    private const string Reset = "dotnet run --project /tmp/reset";
    private const string Run = "dotnet test --filter OnDatabase";

    private readonly ToolCallTraceSink _trace = new();
    private readonly List<string> _ran = [];
    private RunOutputLedger _outputs = null!;
    private string? _test = "var connection = \"Host=postgres\"; await client.PostAsync(\"/orders\", order);";
    private string? _views;
    private Func<string, ExecutionCommandResult> _shell = _ => new(true, "stored 1", null, 1);

    private sealed class Postgres : ISessionServices
    {
        public IReadOnlyList<string> Offered => ["postgres"];

        public Task<StartedSessionService> StartAsync(ExecutionSessionHandle session, string service, CancellationToken cancellationToken = default) =>
            Task.FromResult(new StartedSessionService(service, "Host=postgres;Password=throwaway", null));
    }

    private async Task<DatabaseTools> ToolsAsync(bool started = true)
    {
        var session = new ExecutionSessionHandle("s");
        var runtime = new FakeExecutionRuntimeProvider
        {
            Respond = c =>
            {
                if (c.Name == "cat")
                {
                    return new ExecutionCommandResult(_test is not null, _test, null, 1);
                }

                if (c.Name == "git")
                {
                    return new ExecutionCommandResult(_views is not null, _views, null, 1);
                }

                _ran.Add(c.Args[1]);
                return _shell(c.Args[1]);
            },
        };
        var services = new ServiceTools(new Postgres(), session, new ToolCallTraceSink());
        if (started)
        {
            await services.StartService("postgres", TestContext.Current.CancellationToken);
        }

        return new DatabaseTools(runtime, session, new SourceExcerpts(runtime, session), services, _trace, _outputs = new RunOutputLedger(runtime, session));
    }

    private static Task<string> Record(DatabaseTools tools) =>
        tools.RecordDatabase(Reset, "Host=postgres;Database=shop", TestContext.Current.CancellationToken);

    private static Task<string> RecordTest(DatabaseTools tools, string command = Run, string storedBy = "POST /orders") =>
        tools.RecordDatabaseTest("tests/OnDatabase.cs", command, storedBy, "An order needs a customer.", TestContext.Current.CancellationToken);

    /// <summary>Without a name it opens the server's own database, and the records of later passes were looked for there.</summary>
    [Theory]
    [InlineData("/tmp/momos/apply-postgres 'Host=postgres;Database=shop' db", "Host=postgres;User Id=a", "Host=postgres;Database=shop")]
    [InlineData("/tmp/momos/apply-postgres 'Host=postgres;Database=shop' db", "postgresql://a@postgres/shop", "postgresql://a@postgres/shop")]
    [InlineData("/tmp/momos/apply-sqlserver 'Server=s;Database=shop' db", " Server=s;Initial Catalog=shop ", "Server=s;Initial Catalog=shop")]
    [InlineData(Reset, "Host=postgres;User Id=a", null)]
    public async Task AConnection_NamesTheDatabase(string reset, string connection, string? taken)
    {
        var tools = await ToolsAsync();

        var answer = await tools.RecordDatabase(reset, connection, TestContext.Current.CancellationToken);

        Assert.Equal(taken, tools.Prepared?.Connection);
        Assert.Equal(taken is null, answer.Contains("does not name the database", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADatabase_IsTakenOnceItWasRebuilt_AndItsTestOnceItRan()
    {
        var tools = await ToolsAsync();

        await Record(tools);
        Assert.Equal(new PreparedDatabase(Reset, "Host=postgres;Database=shop", null), tools.Prepared);
        // What the test printed goes back: a runner that found no test succeeds too.
        Assert.Contains("stored 1", await RecordTest(tools));

        Assert.Equal([Reset, Reset, Run], _ran);
        Assert.Equal(new DatabaseTest("tests/OnDatabase.cs", _test!, Run, "An order needs a customer."), tools.Prepared!.Test);
        Assert.DoesNotContain(_trace.Calls, c => !c.Success || c.Summary.Contains("Host=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALongTest_IsHandedOnWhole()
    {
        _test += new string('x', 10_000);
        var tools = await ToolsAsync();
        await Record(tools);
        await RecordTest(tools);

        Assert.Equal(_test, tools.Prepared!.Test!.Content);
    }

    [Fact]
    public async Task ACommandThatOnlyWorksOnce_IsReturnedWithItsOutput()
    {
        var tools = await ToolsAsync();
        _shell = _ => _ran.Count == 2 ? new(false, "database \"shop\" already exists", "exit code 1", 1) : new(true, "ok", null, 1);

        var answer = await Record(tools);

        Assert.StartsWith("Rejected: resetCommand, run a second time, failed.", answer, StringComparison.Ordinal);
        Assert.Contains("already exists", answer);
        Assert.Null(tools.Prepared);
        Assert.Equal([true, false], _trace.Calls.Select(c => c.Success));
    }

    [Fact]
    public async Task ATestThatWasTurnedAway_IsSentBackOnce_AndThenHandedOnWithAWarning()
    {
        var tools = await ToolsAsync();
        await Record(tools);
        _shell = _ => new(true, "POST /orders: 401 Unauthorized\nPassed!", null, 1);

        Assert.StartsWith("Rejected: it ran, but the project answered \"401 Unauthorized\"", await RecordTest(tools), StringComparison.Ordinal);
        Assert.Null(tools.Prepared!.Test);

        await RecordTest(tools);
        Assert.StartsWith("An order needs a customer.\n", tools.Prepared.Test!.Notes, StringComparison.Ordinal);
        Assert.Contains("401 Unauthorized", tools.Prepared.Test.Notes);
    }

    [Fact]
    public async Task GivingUpAfterTheDatabaseIsRecorded_IsNoReasonToGoWithoutATest()
    {
        var tools = await ToolsAsync();
        await Record(tools);

        Assert.Contains("nothing to give up", tools.GiveUpBeforeDatabase("Not applicable, it is done."));
        Assert.Null(tools.Without);
    }

    [Fact]
    public async Task ATestThatFails_DoesNotCostTheDatabase()
    {
        var tools = await ToolsAsync();
        await Record(tools);
        _shell = _ => new(false, "500 Internal Server Error", "exit code 1", 1);

        Assert.Contains("500 Internal Server Error", await RecordTest(tools));
        tools.GiveUpDatabase("The sign-in service is missing.");

        Assert.NotNull(tools.Prepared);
        Assert.Null(tools.Prepared.Test);
        Assert.Equal("The sign-in service is missing.", tools.Prepared.WithoutTest);
    }

    [Theory]
    [InlineData("")]
    [InlineData("INSERT INTO orders")]
    [InlineData("db.SaveChangesAsync")]
    [InlineData("/customers")]
    public async Task ATestInWhichTheProjectStoresNothing_IsNotHandedOn(string storedBy)
    {
        _test += " db.SaveChangesAsync(); INSERT INTO orders";
        var tools = await ToolsAsync();
        await Record(tools);
        _ran.Clear();

        Assert.StartsWith("Rejected: StoredBy", await RecordTest(tools, storedBy: storedBy), StringComparison.Ordinal);
        Assert.Empty(_ran);
        Assert.Null(tools.Prepared!.Test);
    }

    [Fact]
    public async Task ATestThatDoesNotNameTheService_IsNotRun_UnlessItsCommandDoes()
    {
        _test = "UseInMemoryDatabase(); client.PostAsync(\"/orders\", order)";
        var tools = await ToolsAsync();
        await Record(tools);
        _ran.Clear();

        Assert.Contains("postgres", await RecordTest(tools));
        Assert.Empty(_ran);

        await RecordTest(tools, "DB='Host=postgres' " + Run);
        Assert.NotNull(tools.Prepared!.Test);
    }

    [Fact]
    public async Task WhatIsMissing_IsSaid_AndNothingIsRun()
    {
        Assert.Contains("StartService", await Record(await ToolsAsync(started: false)));
        var tools = await ToolsAsync();
        Assert.Contains("RecordDatabase first", await RecordTest(tools));
        Assert.Contains("Rejected", tools.GiveUpDatabase(" "));
        Assert.Empty(_ran);

        await Record(tools);
        _test = null;
        Assert.Contains("no file", await RecordTest(tools));
        Assert.Equal([Reset, Reset], _ran);
    }

    [Theory]
    [InlineData("cd . && /tmp/momos/apply-postgres 'Host=postgres;Database=shop' db/tables db/views 2>&1 | tail -5", true)]
    [InlineData("/tmp/momos/apply-postgres \"Host=postgres;Database=shop\" db/tables db/views", true)]
    [InlineData("/tmp/momos/apply-postgres 'Host=postgres;Database=shop' db/tables db/views", false)]
    public async Task WhatAppliedInFull_IsTaken_WhenTheTesterGivesUpAfterwards(string line, bool all)
    {
        var tools = await ToolsAsync();
        _outputs.AddCommand("sh", ["-c", line], $"BASE TABLE: 9\n{(all ? 12 : 11)} of 12 batches from 12 files were applied to shop.", null);
        _outputs.AddCommand("sh", ["-c", "/tmp/momos/apply-postgres 'Host=postgres;Database=shop' db old"], "12 of 14 batches from 13 files were applied to shop.", null);
        tools.GiveUpBeforeDatabase("The old migrations are refused.");

        await tools.TakeWhatAppliedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(all ? "Host=postgres;Database=shop" : null, tools.Prepared?.Connection);
        Assert.Equal(all ? null : "The old migrations are refused.", tools.Without);
        Assert.Equal(all ? null : "The old migrations are refused.", tools.LeftWithoutDatabase);
        Assert.All(_ran, r => Assert.Matches("^/tmp/momos/apply-postgres ['\"]Host=postgres;Database=shop['\"] db/tables db/views$", r));
        Assert.Equal(all ? 2 : 0, _ran.Count);
    }

    [Theory]
    [InlineData("db/tables", true)]
    [InlineData("db/tables db/view", true)]
    [InlineData("db/tables ./db/views/", false)]
    [InlineData("/workspace/db/tables /workspace/db/views", false)]
    [InlineData("/workspace/db", false)]
    [InlineData("db", false)]
    [InlineData(".", false)]
    [InlineData("db/tables db/views/Orders.sql db/views/Lines.sql", false)]
    public async Task ASchemaWithoutItsViews_IsAskedAboutOnce(string folders, bool asked)
    {
        _views = "HEAD:db/views/Orders.sql\nHEAD:db/views/Lines.sql\n";
        var tools = await ToolsAsync();
        Task<string> Again() => tools.RecordDatabase($"/tmp/momos/apply-postgres 'Host=postgres;Database=shop' {folders}", "Host=postgres;Database=shop", TestContext.Current.CancellationToken);

        var answer = await Again();

        Assert.Equal(asked, answer.StartsWith("Not recorded yet", StringComparison.Ordinal));
        Assert.Equal(asked, answer.Contains("leaves out:\ndb/views\n", StringComparison.Ordinal));
        Assert.Equal(asked, tools.Prepared is null);
        await Again();
        Assert.NotNull(tools.Prepared);
    }

    [Fact]
    public async Task WhenNobodyIsLeftToAnswer_ASchemaWithoutItsViewsIsTaken()
    {
        _views = "HEAD:db/views/Orders.sql\n";
        var tools = await ToolsAsync();
        _outputs.AddCommand("sh", ["-c", "/tmp/momos/apply-postgres 'Host=postgres;Database=shop' db/tables"], "12 of 12 batches from 12 files were applied to shop.", null);

        await tools.TakeWhatAppliedAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(tools.Prepared);
    }

    [Fact]
    public async Task ATesterWhoOnlyReads_IsStoppedReading()
    {
        var tools = await ToolsAsync();
        for (var i = 0; i < 12; i++)
        {
            Assert.Null(tools.RefuseCommand(CommandKind.Reads));
            _outputs.AddCommand("cat", ["a.cs"], "x", null);
        }

        Assert.Contains("program that creates the database", tools.RefuseCommand(CommandKind.Reads));
        Assert.Null(tools.RefuseCommand(CommandKind.Writes));
        await Record(tools);
        Assert.Contains("Write the test", tools.RefuseCommand(CommandKind.Reads));
    }
}
