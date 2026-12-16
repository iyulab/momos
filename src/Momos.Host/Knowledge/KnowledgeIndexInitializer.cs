using FluxIndex.SDK;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Momos.Host.Knowledge;

/// <summary>
/// Builds the knowledge store while the Host starts. Building it connects to the database,
/// creates the pgvector extension and checks the vector size, so a store that is unreachable,
/// lacks pgvector or was provisioned for another embedding size stops startup here — instead of
/// the Host starting cleanly and the first request that touches knowledge failing with a 500.
/// With <see cref="KnowledgeOptions.ProvisionSchema"/> off, building it touches nothing, so the
/// same things are checked here.
/// </summary>
internal sealed class KnowledgeIndexInitializer(IServiceProvider services, IOptions<KnowledgeOptions> options) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            services.GetRequiredService<IFluxIndexContext>();
            if (!options.Value.ProvisionSchema)
            {
                await CheckProvisionedSchemaAsync(options.Value, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The project knowledge store ({KnowledgeOptions.SectionName}:ConnectionString) could not be initialized: {ex.Message}",
                ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task CheckProvisionedSchemaAsync(KnowledgeOptions options, CancellationToken cancellationToken)
    {
        // Not pooled: this one connection would otherwise stay open beside the index's own pools.
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(options.ConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            select format_type(atttypid, atttypmod) from pg_attribute
            where attrelid = to_regclass('vectors') and attname = 'Embedding'
              and to_regclass('bm25_chunks') is not null and to_regclass('fluxindex_vector_identity') is not null
            """, connection);
        var actual = await command.ExecuteScalarAsync(cancellationToken) as string
            ?? throw new InvalidOperationException(
                $"its tables do not exist and {KnowledgeOptions.SectionName}:ProvisionSchema is false. Apply scripts/knowledge-schema.sql first.");

        // The type is schema-qualified when pgvector lives outside the search path.
        if (!actual.EndsWith($"vector({options.EmbeddingDimension})", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"its embedding column is {actual}, but {KnowledgeOptions.SectionName}:EmbeddingDimension is {options.EmbeddingDimension}.");
        }
    }
}
