using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Momos.Host.Tests;
using Testcontainers.PostgreSql;

namespace Momos.Worker.IntegrationTests.Execution;

/// <summary>
/// Boots the real <c>Momos.Host</c> pipeline in-process against real PostgreSQL containers, so
/// <see cref="Momos.Worker.Execution.HostApiClient"/> can be exercised against the actual wire
/// contract without a second OS process.
/// </summary>
public sealed class TestMomosHostFactory : WebApplicationFactory<global::Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _dbContainer = new PostgreSqlBuilder("postgres:16-alpine")
        .Build();

    private readonly PostgreSqlContainer _knowledgeContainer = new PostgreSqlBuilder("pgvector/pgvector:pg16")
        .Build();

    public async ValueTask InitializeAsync()
    {
        await _dbContainer.StartAsync();
        await _knowledgeContainer.StartAsync();

        // Migrate before the Host starts, as a deployment does: the Host's hosted services read
        // the schema as soon as it starts, so migrating through Services (which starts it) would
        // race them against a database that has no tables yet.
        await using var db = new Momos.Host.Data.MomosDbContext(
            new DbContextOptionsBuilder<Momos.Host.Data.MomosDbContext>().UseNpgsql(_dbContainer.GetConnectionString()).Options);
        await db.Database.MigrateAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder
            .UseSetting("ConnectionStrings:MomosDb", _dbContainer.GetConnectionString())
            .UseSetting("Momos:Host:Knowledge:ConnectionString", _knowledgeContainer.GetConnectionString())
            .UseSetting("Momos:Host:WorkerAuth:Keys:test-worker", RoleKeyHandler.WorkerKey)
            .UseSetting("Momos:Host:OperatorAuth:ApiKey", RoleKeyHandler.OperatorKey);

    /// <summary>A client for arranging and reading back — the right key for each route.</summary>
    public HttpClient CreateAuthorizedClient() => CreateDefaultClient(new RoleKeyHandler());

    /// <summary>What a real Worker holds: its own key and nothing else.</summary>
    public HttpClient CreateWorkerClient()
    {
        var client = CreateDefaultClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RoleKeyHandler.WorkerKey);
        return client;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _dbContainer.DisposeAsync();
        await _knowledgeContainer.DisposeAsync();
    }
}
