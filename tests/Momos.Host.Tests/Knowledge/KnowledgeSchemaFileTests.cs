using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Momos.Host.Knowledge;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Momos.Host.Tests.Knowledge;

/// <summary>
/// A server that refuses CREATE EXTENSION although pgvector is installed, as managed PostgreSQL
/// services do: an ordinary role, and an event trigger that rejects the statement before the server
/// looks at whether the extension exists.
/// </summary>
public sealed class KnowledgeSchemaFileTests(MomosHostFactory factory) : IClassFixture<MomosHostFactory>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("pgvector/pgvector:pg16").WithDatabase("momos_knowledge").Build();

    private string AppConnection => new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
    { Username = "app", Password = "app-password" }.ConnectionString;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        await ExecuteAsync(_container.GetConnectionString(), """
            create extension vector;
            create role app login password 'app-password';
            grant create, usage on schema public to app;
            create function refuse() returns event_trigger language plpgsql as $$ begin raise insufficient_privilege using message = 'extension refused'; end $$;
            create event trigger refuse_extension on ddl_command_start when tag in ('CREATE EXTENSION') execute function refuse();
            """);
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    [Fact]
    public void ProvisioningByTheHost_IsRefusedByTheServer()
    {
        using var host = HostWith(provisionSchema: true);

        Assert.Contains("extension refused", Assert.ThrowsAny<Exception>(() => host.Services).ToString());
    }

    [Fact]
    public void WithoutTheTables_StartupFailsNamingTheFileToApply()
    {
        using var host = HostWith(provisionSchema: false);

        Assert.Contains("scripts/knowledge-schema.sql", Assert.ThrowsAny<Exception>(() => host.Services).ToString());
    }

    [Fact]
    public async Task WithTablesOfAnotherEmbeddingSize_StartupFailsNamingTheSetting()
    {
        await ExecuteAsync(AppConnection, await File.ReadAllTextAsync(SchemaFile()));
        using var host = HostWith(provisionSchema: false, b => b.UseSetting("Momos:Host:Knowledge:EmbeddingDimension", "384"));

        Assert.Contains("Momos:Host:Knowledge:EmbeddingDimension", Assert.ThrowsAny<Exception>(() => host.Services).ToString());
    }

    [Fact]
    public async Task WithTheFileApplied_DocumentsAreIndexedFoundAndDeleted()
    {
        await ExecuteAsync(AppConnection, await File.ReadAllTextAsync(SchemaFile()));
        using var host = HostWith(provisionSchema: false);
        var index = host.Services.GetRequiredService<IKnowledgeIndex>();
        var filter = new Dictionary<string, object> { ["ProjectId"] = "p" };

        await index.IndexAsync("Vermilionwidget keeps ten entries", "d", new() { ["ProjectId"] = "p" }, CancellationToken.None);
        Assert.NotEmpty(await index.SearchAsync("Vermilionwidget", filter, 5, CancellationToken.None));

        await index.DeleteAsync("d", CancellationToken.None);
        Assert.Empty(await index.SearchAsync("Vermilionwidget", filter, 5, CancellationToken.None));
    }

    [Fact]
    public async Task TheFile_MakesTheSameTablesAsTheHost()
    {
        // The tables are FluxIndex's, so a new version of it can change them under this file.
        await ExecuteAsync(AppConnection, await File.ReadAllTextAsync(SchemaFile()));
        var index = factory.Services.GetRequiredService<IKnowledgeIndex>();
        await index.IndexAsync("any text", "schema", new() { ["ProjectId"] = "p" }, CancellationToken.None);

        var provisioned = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<KnowledgeOptions>>().Value.ConnectionString;
        Assert.Equal(await DescribeAsync(provisioned), await DescribeAsync(AppConnection));
    }

    private WebApplicationFactory<Program> HostWith(bool provisionSchema, Action<IWebHostBuilder>? configure = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Momos:Host:Knowledge:ConnectionString", AppConnection)
                .UseSetting("Momos:Host:Knowledge:ProvisionSchema", provisionSchema.ToString());
            configure?.Invoke(builder);
        });

    private static async Task<List<string>> DescribeAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            select line from (
              select format('%s.%s %s %s %s %s', c.relname, a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull, a.attidentity, pg_get_expr(d.adbin, d.adrelid)) as line
              from pg_class c join pg_attribute a on a.attrelid = c.oid and a.attnum > 0 and not a.attisdropped
              left join pg_attrdef d on d.adrelid = c.oid and d.adnum = a.attnum
              where c.relnamespace = 'public'::regnamespace and c.relkind = 'r'
              union all select indexdef from pg_indexes where schemaname = 'public'
              union all select conrelid::regclass || ' ' || pg_get_constraintdef(oid) from pg_constraint where connamespace = 'public'::regnamespace
            ) lines order by line collate "C"
            """, connection);
        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }

        Assert.NotEmpty(lines);
        return lines;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    // Found from the build output and not from the source path: a CI build maps source paths to /_/.
    private static string SchemaFile()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "scripts", "knowledge-schema.sql");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException($"No ancestor of '{AppContext.BaseDirectory}' contains 'scripts/knowledge-schema.sql'.");
    }
}
