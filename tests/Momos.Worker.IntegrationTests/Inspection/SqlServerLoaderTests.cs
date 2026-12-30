using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.IntegrationTests.Execution;

namespace Momos.Worker.IntegrationTests.Inspection;

/// <summary>What <see cref="SchemaLoaderTests"/> shows, for what the program does otherwise on SQL Server.</summary>
public sealed class SqlServerLoaderTests : IAsyncLifetime
{
    private const string Password = "Aa1!throwaway";

    private readonly IContainer _server = new ContainerBuilder("mcr.microsoft.com/mssql/server:2022-latest")
        .WithEnvironment("ACCEPT_EULA", "Y").WithEnvironment("MSSQL_PID", "Developer").WithEnvironment("MSSQL_SA_PASSWORD", Password)
        .WithPortBinding(1433, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("/opt/mssql-tools18/bin/sqlcmd", "-C", "-S", "127.0.0.1", "-U", "sa", "-P", Password, "-Q", "select 1"))
        .Build();
    private readonly LocalProcessExecutionRuntimeProvider _sandbox = new();

    public async ValueTask InitializeAsync() => await _server.StartAsync();

    public async ValueTask DisposeAsync()
    {
        _sandbox.Dispose();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task ADatabase_IsKeptAndBroughtBack_WithItsTextAsItWasWritten()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The sandbox is a Linux one; the program is started by a shell script.");
        var token = TestContext.Current.CancellationToken;
        var session = await _sandbox.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), token);
        await ShAsync(session, """
            git init -q . && mkdir schema
            echo '<Project><ItemGroup><PackageReference Include="Microsoft.Data.SqlClient" Version="6.1.1" /></ItemGroup></Project>' > app.csproj
            echo 'CREATE TABLE a_customer (id int PRIMARY KEY, name nvarchar(20) NOT NULL);' > schema/a.sql
            git add . && git commit -qm x
            """);
        var loaders = await SchemaLoader.PlaceAsync(_sandbox, session, NullLogger.Instance, token);
        var loader = Assert.Single(loaders);
        var connection = $"Server=127.0.0.1,{_server.GetMappedPublicPort(1433)};User Id=sa;Password={Password};TrustServerCertificate=True;Database=it's new";
        var quoted = connection.Replace("'", "'\\''", StringComparison.Ordinal);
        await ShAsync(session, $"{loader} '{quoted}' schema");

        // An apostrophe in a comment or a name begins no text, and what has its N keeps just that one.
        await ShAsync(session, $"""
            {SchemaLoader.QueryBeside(loader)} '{quoted}' "-- doesn't matter
            INSERT INTO a_customer VALUES (1, '김''s')"
            printf '%s\n' "INSERT INTO a_customer VALUES (2, N'이');" GO "INSERT INTO a_customer VALUES (3, 'plain')" > more.sql
            {SchemaLoader.QueryBeside(loader)} '{quoted}' more.sql
            """);
        var names = $"{SchemaLoader.QueryBeside(loader)} '{quoted}' \"SELECT name AS [it's] FROM a_customer WHERE name <> '박' ORDER BY id\"";
        Assert.Equal("it's\n김's\n이\nplain", (await ShAsync(session, names)).Trim());

        var database = new AppDatabase(_sandbox, session, new PreparedDatabase("true", connection, null), loaders);
        Assert.Equal(new Dictionary<string, long> { ["a_customer"] = 3 }, await database.RowsAsync(token));
        await ShAsync(session, $"{SchemaLoader.QueryBeside(loader)} '{quoted}' \"CREATE TABLE [Order] (id int IDENTITY PRIMARY KEY, customer_id int NOT NULL REFERENCES a_customer (id), code nvarchar(20) NOT NULL UNIQUE, "
            + "made datetime2 NOT NULL DEFAULT sysdatetime(), total AS id * 2, state char(1) NOT NULL CHECK (state IN ('a', 'b')), stamp rowversion NOT NULL, note nvarchar(max))\"");
        var needs = await database.NeedsAsync(["dbo.Order"], token);
        Assert.StartsWith("""
            1. [dbo].[a_customer]
               must have: id int, name nvarchar(20)
            2. [dbo].[Order]
               must have: customer_id int, code nvarchar(20), state char(1)
               refers to: customer_id -> [dbo].[a_customer] (id)
               holds: no two rows with the same code
               holds: ([state]='b' OR [state]='a')
               may be left out: id, made, total, stamp, note
            """.ReplaceLineEndings("\n"), needs, StringComparison.Ordinal);

        // The command it names for writing rows is run as it stands there.
        await ShAsync(session, $"printf '%s' \"INSERT INTO [Order] (customer_id, code, state) VALUES (1, 'o-1', 'a'), (2, 'o-2', 'b')\" > records.sql; {needs.Split('\n')[^1]}");
        Assert.Equal(2, (await database.RowsAsync(token))!["Order"]);
        Assert.Contains("o-2", (await database.ReadAsync("Order", token))![1]);
        await ShAsync(session, $"{SchemaLoader.QueryBeside(loader)} '{quoted}' 'DROP TABLE [Order]'");

        Assert.Null((await database.KeepAsync(token)).Problem);
        await ShAsync(session, $"{loader} '{quoted}' schema");
        Assert.Equal(0, (await database.RowsAsync(token))!["a_customer"]);
        Assert.Null(await database.ResetAsync(token));
        Assert.Equal("it's\n김's\n이\nplain", (await ShAsync(session, names)).Trim());
    }

    private async Task<string> ShAsync(ExecutionSessionHandle session, string line)
    {
        var result = await _sandbox.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", line]), TestContext.Current.CancellationToken);
        Assert.True(result.Success, $"{result.Output}\n{result.Error}");
        return result.Output!;
    }
}
