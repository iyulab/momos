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
    private string? _test = "var connection = \"Host=postgres\";";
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

                _ran.Add(c.Args[1]);
                return _shell(c.Args[1]);
            },
        };
        var services = new ServiceTools(new Postgres(), session, new ToolCallTraceSink());
        if (started)
        {
            await services.StartService("postgres", TestContext.Current.CancellationToken);
        }

        return new DatabaseTools(runtime, session, new SourceExcerpts(runtime, session), services, _trace);
    }

    private static Task<string> Record(DatabaseTools tools, string example = Run) =>
        tools.RecordDatabase(Reset, "tests/OnDatabase.cs", example, "An order needs a customer.", TestContext.Current.CancellationToken);

    [Fact]
    public async Task ADatabase_IsTakenOnceItWasRebuiltAndTheTestRan()
    {
        var tools = await ToolsAsync();

        // What the test printed goes back: a runner that found no test succeeds too.
        Assert.Contains("stored 1", await Record(tools));

        Assert.Equal([Reset, Reset, Run], _ran);
        Assert.Equal(new PreparedDatabase(Reset, "tests/OnDatabase.cs", _test!, Run, "An order needs a customer."), tools.Prepared);
        Assert.True(Assert.Single(_trace.Calls).Success);
    }

    [Fact]
    public async Task ACommandThatOnlyWorksOnce_IsReturnedWithItsOutput()
    {
        var tools = await ToolsAsync();
        _shell = _ => _ran.Count == 2 ? new(false, "database \"shop\" already exists", "exit code 1", 1) : new(true, "ok", null, 1);

        var answer = await Record(tools);

        Assert.StartsWith("Rejected: resetCommand, run a second time, failed.", answer, StringComparison.Ordinal);
        Assert.Contains("already exists", answer);
        Assert.False(tools.IsSettled);
        Assert.False(Assert.Single(_trace.Calls).Success);
    }

    [Fact]
    public async Task ATestThatDoesNotNameTheService_IsNotRun_UnlessItsCommandDoes()
    {
        _test = "UseInMemoryDatabase()";
        var tools = await ToolsAsync();

        Assert.Contains("postgres", await Record(tools));
        Assert.Empty(_ran);

        await Record(tools, "DB='Host=postgres' " + Run);
        Assert.NotNull(tools.Prepared);
    }

    [Fact]
    public async Task WithoutARunningServiceOrATest_NothingIsTaken()
    {
        Assert.Contains("StartService", await Record(await ToolsAsync(started: false)));
        _test = null;
        Assert.Contains("no file", await Record(await ToolsAsync()));

        Assert.Empty(_ran);
    }

    [Fact]
    public async Task ThatThereIsNone_NeedsAReason_AndDoesNotReplaceOneThatWorks()
    {
        var tools = await ToolsAsync();
        Assert.Contains("Rejected", tools.NoDatabase(" "));
        Assert.False(tools.IsSettled);
        await Record(tools);

        Assert.Contains("Rejected", tools.NoDatabase("changed my mind"));

        Assert.NotNull(tools.Prepared);
        Assert.Null(tools.Without);
    }
}
