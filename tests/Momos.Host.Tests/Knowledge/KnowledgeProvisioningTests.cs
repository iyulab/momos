using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Momos.Host.Knowledge;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Momos.Host.Tests.Knowledge;

/// <summary>
/// A server that refuses CREATE EXTENSION even when pgvector is installed, as managed PostgreSQL
/// services do: an ordinary role, and an event trigger that rejects the statement before the server
/// looks at whether the extension exists.
/// </summary>
public sealed class KnowledgeProvisioningTests(MomosHostFactory factory) : IClassFixture<MomosHostFactory>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("pgvector/pgvector:pg16").WithDatabase("momos_knowledge").Build();

    private string AppConnection => new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
    { Username = "app", Password = "app-password" }.ConnectionString;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        await ExecuteAsAdministratorAsync("""
            create role app login password 'app-password';
            grant create, usage on schema public to app;
            create function refuse() returns event_trigger language plpgsql as $$ begin raise insufficient_privilege using message = 'extension refused'; end $$;
            create event trigger refuse_extension on ddl_command_start when tag in ('CREATE EXTENSION') execute function refuse();
            """);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    [Fact]
    public async Task WithoutPgvector_StartupFailsWithTheServersReason() =>
        Assert.Contains("extension refused", (await StartupFailureAsync()).ToString());

    [Fact]
    public async Task WithPgvectorInstalled_DocumentsAreIndexedFoundAndDeleted()
    {
        await InstallPgvectorAsync();
        await UseTheStoreAsync();

        // A second start finds the tables the first one made.
        await UseTheStoreAsync();
    }

    [Fact]
    public async Task WithTablesOfAnotherEmbeddingSize_StartupFailsNamingBothSizes()
    {
        await InstallPgvectorAsync();
        await UseTheStoreAsync();

        var thrown = await StartupFailureAsync(("Momos:Host:Knowledge:EmbeddingDimension", "384"));

        Assert.Contains("1024", thrown.ToString());
        Assert.Contains("384", thrown.ToString());
    }

    private async Task UseTheStoreAsync()
    {
        using var host = factory.WithWebHostBuilder(builder => builder
            .UseSetting("Momos:Host:Knowledge:ConnectionString", AppConnection));
        var index = host.Services.GetRequiredService<IKnowledgeIndex>();
        var filter = new Dictionary<string, object> { ["ProjectId"] = "p" };

        await index.IndexAsync("Vermilionwidget keeps ten entries", "d", new() { ["ProjectId"] = "p" }, CancellationToken.None);
        Assert.NotEmpty(await index.SearchAsync("Vermilionwidget", filter, 5, CancellationToken.None));

        await index.DeleteAsync("d", CancellationToken.None);
        Assert.Empty(await index.SearchAsync("Vermilionwidget", filter, 5, CancellationToken.None));
    }

    private Task<Exception> StartupFailureAsync(params (string, string)[] more) => factory.StartupFailureAsync(
    [
        ("Momos:Host:Knowledge:ConnectionString", AppConnection),
        .. more,
    ]);

    private Task InstallPgvectorAsync() => ExecuteAsAdministratorAsync("""
        alter event trigger refuse_extension disable;
        create extension vector;
        alter event trigger refuse_extension enable;
        """);

    private async Task ExecuteAsAdministratorAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
