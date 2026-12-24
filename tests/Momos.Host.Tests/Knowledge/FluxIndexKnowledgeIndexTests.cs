using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Momos.Host.Data;
using Momos.Host.Knowledge;
using Npgsql;

namespace Momos.Host.Tests.Knowledge;

public sealed class FluxIndexKnowledgeIndexTests(MomosHostFactory factory) : IClassFixture<MomosHostFactory>
{
    [Fact]
    public async Task ConcurrentCalls_AllSucceed()
    {
        // The Host indexes from requests and from a background service at the same time, so the
        // one index instance they share must take overlapping calls.
        var index = factory.Services.GetRequiredService<IKnowledgeIndex>();
        var projectId = Guid.NewGuid().ToString();
        var filter = new Dictionary<string, object> { ["ProjectId"] = projectId };

        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            var documentId = $"concurrency-{projectId}-{i}";
            await index.DeleteAsync(documentId, CancellationToken.None);
            await index.IndexAsync($"Concurrent document {i} about Vermilionwidget", documentId,
                new Dictionary<string, object> { ["ProjectId"] = projectId }, CancellationToken.None);
            await index.SearchAsync("Vermilionwidget", filter, 5, CancellationToken.None);
        })));

        Assert.NotEmpty(await index.SearchAsync("Vermilionwidget", filter, 20, CancellationToken.None));

        // More overlapping writers than the pool has connections: a writer that waits for a second
        // connection while it holds one would leave the rest waiting until the pool times out.
        await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Task.Run(async () =>
        {
            await index.IndexAsync($"Overlapping document {i} says the limit of unit{i} is {i} minutes", $"overlap-{projectId}-{i}",
                new Dictionary<string, object> { ["ProjectId"] = projectId }, CancellationToken.None);
            await index.SearchAsync($"unit{i}", filter, 5, CancellationToken.None);
        })));

        // Idle connections stay in their pools, so what is open now is the most that was in use.
        // Counted at the server: were the index to open more than one pool from one connection
        // string, a ceiling on each would say nothing about their sum.
        var options = factory.Services.GetRequiredService<IOptions<KnowledgeOptions>>().Value;
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "select count(*) from pg_stat_activity where datname = current_database() and backend_type = 'client backend' and pid <> pg_backend_pid()", connection);
        Assert.InRange((long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!, 1, ConnectionPoolDefaults.DefaultMaximumPoolSize);
    }
}
