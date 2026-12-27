using Microsoft.Extensions.Logging;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.IntegrationTests.Execution;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Momos.Worker.IntegrationTests.Inspection;

/// <summary>The program is only text until something compiles it: here it is built and run as in a sandbox, against a real server.</summary>
public sealed class SchemaLoaderTests : IAsyncLifetime
{
    private static readonly string DriverVersion = typeof(NpgsqlConnection).Assembly.GetName().Version!.ToString(3);

    private readonly PostgreSqlContainer _server = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly LocalProcessExecutionRuntimeProvider _sandbox = new();

    public async ValueTask InitializeAsync() => await _server.StartAsync();

    public async ValueTask DisposeAsync()
    {
        _sandbox.Dispose();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task FilesThatDependOnEachOther_AreAppliedInAnOrderThatWorks_AndTheRefusedOnesNamed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The sandbox is a Linux one; the program is started by a shell script.");
        var token = TestContext.Current.CancellationToken;
        var session = await _sandbox.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), token);
        await ShAsync(session, $"""
            git init -q . && mkdir -p schema/tables schema/other
            echo '<Project><ItemGroup><PackageReference Include="Npgsql" Version="{DriverVersion}" /></ItemGroup></Project>' > app.csproj
            echo 'CREATE TABLE a_line (id int PRIMARY KEY, order_id int NOT NULL REFERENCES b_order (id));' > schema/tables/a.sql
            echo 'CREATE TABLE b_order (id int PRIMARY KEY); CREATE UNIQUE INDEX ON b_order (id);' > schema/tables/b.sql
            echo 'CREATE VIEW x AS SELECT nothing FROM nowhere;' > schema/other/x.sql
            git add . && git commit -qm x
            """);

        var logger = new RecordingLogger();
        var loaders = await SchemaLoader.PlaceAsync(_sandbox, session, logger, token);
        Assert.True(loaders.Count == 1, string.Join('\n', logger.Messages));
        var loader = loaders[0];
        var connection = new NpgsqlConnectionStringBuilder(_server.GetConnectionString()) { Database = "it's new" }.ConnectionString.Replace("'", "'\\''", StringComparison.Ordinal);

        // Twice: the second time there is a database to replace.
        await ShAsync(session, $"{loader} '{connection}' schema/tables");
        Assert.Contains("BASE TABLE: 2", await ShAsync(session, $"{loader} '{connection}' schema/tables"));

        var query = $"{SchemaLoader.QueryBeside(loader)} '{connection}'";
        Assert.Equal("1 row(s) written", (await ShAsync(session, $"{query} 'INSERT INTO b_order VALUES (7)'")).Trim());
        Assert.Equal("id\tnothing\n7\tNULL", (await ShAsync(session, $"{query} 'SELECT id, NULL AS nothing FROM b_order'")).Trim());
        Assert.Contains("nowhere", (await _sandbox.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", $"{query} 'SELECT 1 FROM nowhere'"]), token)).Error);

        // Kept with what is in it, and brought back also after somebody built it anew.
        var database = new AppDatabase(_sandbox, session,
            new PreparedDatabase("true", new NpgsqlConnectionStringBuilder(_server.GetConnectionString()) { Database = "it's new" }.ConnectionString, null), loaders);
        Assert.Equal(new Dictionary<string, long> { ["a_line"] = 0, ["b_order"] = 1 }, await database.RowsAsync(token));
        Assert.Null((await database.KeepAsync(token)).Problem);
        await ShAsync(session, $"{loader} '{connection}' schema/tables");
        Assert.Equal(0, (await database.RowsAsync(token))!["b_order"]);
        Assert.Null(await database.ResetAsync(token));
        Assert.Equal(1, (await database.RowsAsync(token))!["b_order"]);
        Assert.Null(await database.ResetAsync(token));

        var refused = await _sandbox.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", $"{loader} '{connection}' schema"]), token);
        Assert.False(refused.Success);
        Assert.Contains("Refused: schema/other/x.sql", refused.Error);
        Assert.Contains("2 of 3 batches", refused.Output);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private async Task<string> ShAsync(ExecutionSessionHandle session, string line)
    {
        var result = await _sandbox.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", line]), TestContext.Current.CancellationToken);
        Assert.True(result.Success, $"{result.Output}\n{result.Error}");
        return result.Output!;
    }
}
