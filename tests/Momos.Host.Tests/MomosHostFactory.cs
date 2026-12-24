using System.Net.Http.Headers;
using System.Reflection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Momos.Host.Tests;

/// <summary>
/// Boots the real <c>Momos.Host</c> pipeline (migrations included) against a throwaway
/// PostgreSQL container per factory instance — the same engine production runs, so EF
/// translation differences (see MomosDbContextTests) can't hide behind a different test-only
/// provider.
/// </summary>
public sealed class MomosHostFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _dbContainer = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("momos")
        .Build();

    private readonly PostgreSqlContainer _knowledgeContainer = new PostgreSqlBuilder("pgvector/pgvector:pg16")
        .WithDatabase("momos_knowledge")
        .Build();

    /// <summary>
    /// Overridable so a reclaim test can shrink it far below the production default and
    /// observe a claim going stale within a normal test's lifetime, instead of waiting out
    /// the real timeout.
    /// </summary>
    public TimeSpan InspectionClaimReclaimTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Overridable so a reclaim test can advance a fake time provider (e.g.
    /// <c>Microsoft.Extensions.Time.Testing.FakeTimeProvider</c>) instead of waiting out a
    /// real timeout — the claim-next endpoint reads
    /// <see cref="TimeProvider.GetUtcNow"/> rather than <see cref="DateTimeOffset.UtcNow"/>
    /// for exactly this reason.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    public async ValueTask InitializeAsync()
    {
        await _dbContainer.StartAsync();
        await _knowledgeContainer.StartAsync();

        // Migrate before the Host starts, as a deployment does: the Host's hosted services read
        // the schema as soon as it starts, so migrating through Services (which starts it) would
        // race them against a database that has no tables yet.
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
    }

    /// <summary>
    /// A context over this factory's database that does not start the Host — for tests that
    /// must put rows in place without any host's background services seeing them first.
    /// </summary>
    public Momos.Host.Data.MomosDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<Momos.Host.Data.MomosDbContext>().UseNpgsql(_dbContainer.GetConnectionString()).Options);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in Settings())
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureServices(services => services.AddSingleton(TimeProvider));
    }

    /// <summary>The Workers the Host knows, by name.</summary>
    public Dictionary<string, string> WorkerKeys { get; init; } = new() { [RoleKeyHandler.WorkerName] = RoleKeyHandler.WorkerKey };

    private Dictionary<string, string> Settings() => new(WorkerKeys.Select(w => KeyValuePair.Create($"Momos:Host:WorkerAuth:Keys:{w.Key}", w.Value)))
    {
        ["ConnectionStrings:MomosDb"] = _dbContainer.GetConnectionString(),
        ["Momos:Host:Knowledge:ConnectionString"] = _knowledgeContainer.GetConnectionString(),
        ["Momos:Host:InspectionClaim:ReclaimTimeout"] = InspectionClaimReclaimTimeout.ToString(),
        ["Momos:Host:OperatorAuth:ApiKey"] = RoleKeyHandler.OperatorKey,
    };

    /// <summary>
    /// What stops the Host from starting when these settings are laid over the factory's own.
    /// Runs the entry point itself: <see cref="WebApplicationFactory{TEntryPoint}"/> starts the Host
    /// on another thread, and when startup fails quickly it can find the Host already disposed and
    /// report that instead of the reason.
    /// </summary>
    public async Task<Exception> StartupFailureAsync(params (string Key, string Value)[] overrides)
    {
        var settings = Settings();
        settings["environment"] = "Development"; // as the factory does
        settings["urls"] = "http://127.0.0.1:0";
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        string[] args = [.. settings.Select(s => $"--{s.Key}={s.Value}")];
        var main = typeof(Program).Assembly.EntryPoint!;
        var run = Task.Run(() => main.Invoke(null, BindingFlags.DoNotWrapExceptions, null, [args], null));

        // A Host that starts after all never returns: the wait then fails the test.
        return await Assert.ThrowsAnyAsync<Exception>(() => run.WaitAsync(TimeSpan.FromSeconds(60))) switch
        {
            TimeoutException timeout when !run.IsCompleted => throw new InvalidOperationException("The Host started.", timeout),
            var failure => failure,
        };
    }

    /// <summary>A client that presents the right key for each route — see <see cref="RoleKeyHandler"/>.</summary>
    public HttpClient CreateAuthorizedClient() => CreateDefaultClient(new RoleKeyHandler());

    /// <summary>A client presenting one fixed key, for tests about who is let in.</summary>
    public HttpClient CreateClientWithKey(string key)
    {
        var client = CreateDefaultClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _dbContainer.DisposeAsync();
        await _knowledgeContainer.DisposeAsync();
    }
}
