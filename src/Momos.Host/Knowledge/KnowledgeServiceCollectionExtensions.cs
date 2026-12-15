using FluxIndex.Providers.OpenAI.Services;
using FluxIndex.SDK;
using FluxIndex.SDK.Services;
using FluxIndex.Storage.PostgreSQL;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Momos.Host.Data;

namespace Momos.Host.Knowledge;

public static class KnowledgeServiceCollectionExtensions
{
    public static IServiceCollection AddKnowledgeIndex(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<KnowledgeOptions>>().Value;

            var builder = FluxIndexContext.CreateBuilder()
                .UsePostgreSQL(ConnectionPoolDefaults.WithMaximumPoolSize(options.ConnectionString, ConnectionPoolDefaults.KnowledgeMaximumPoolSize))
                .ConfigureServices(s =>
                {
                    // FluxIndex's own warnings (a vector size mismatch, a resolved embedder that is
                    // not the one configured) belong in the Host's log, not a null provider.
                    s.AddSingleton(sp.GetRequiredService<ILoggerFactory>());
                    s.AddLogging();
                    // AddPostgreSQLStorage() below registers its own Configure<PostgreSQLOptions>
                    // after this, which would overwrite a Configure() call here — PostConfigure
                    // runs after all Configure calls and wins.
                    s.PostConfigure<PostgreSQLOptions>(o => o.EmbeddingDimensions = options.EmbeddingDimension);
                });
            if (!string.IsNullOrEmpty(options.EmbeddingEndpoint))
            {
                // The builder's explicit selection: it states that this, not the in-memory
                // default, is the embedding service. (A registration through ConfigureServices
                // is also honored since FluxIndex 0.52.1.)
                builder.UseEmbeddingService(fluxServices => new OpenAICompatibleEmbeddingService(
                    options.EmbeddingEndpoint, options.EmbeddingApiKey,
                    options.EmbeddingModel, options.EmbeddingDimension,
                    fluxServices.GetRequiredService<ILoggerFactory>().CreateLogger<OpenAICompatibleEmbeddingService>()));
            }
            else
            {
                // Since FluxIndex 0.65.0 a context with no embedder is keyword-only; the in-memory
                // embedder has to be chosen explicitly (the validator only lets this through
                // outside production). It is built here rather than with UseInMemoryEmbedding()
                // because that one always returns 384 numbers, which a table made for
                // EmbeddingDimension refuses.
                builder.UseEmbeddingService(_ => new InMemoryEmbeddingService(options.EmbeddingDimension));
                sp.GetRequiredService<ILogger<FluxIndexKnowledgeIndex>>().LogWarning(
                    "Momos:Host:Knowledge:EmbeddingEndpoint is not set — the project " +
                    "knowledge index will use FluxIndex's in-memory embedding fallback, " +
                    "whose vectors are not semantically meaningful. Set it (and " +
                    "EmbeddingApiKey) to a real embedding endpoint for knowledge search " +
                    "to work.");
            }

            builder.Options.GraphStore.AutoMigrate = false;
            builder.Options.SemanticCache.AutoMigrate = false;

            return builder.AddPostgreSQLStorage().Build();
        });
        services.AddSingleton<IKnowledgeIndex, FluxIndexKnowledgeIndex>();
        services.AddSingleton<IValidateOptions<KnowledgeOptions>, KnowledgeOptionsValidator>();
        services.AddHostedService<KnowledgeIndexInitializer>();
        return services;
    }
}

public interface IKnowledgeIndex
{
    Task IndexAsync(string content, string documentId, Dictionary<string, object> metadata, CancellationToken cancellationToken);

    Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(string query, Dictionary<string, object> filter, int maxResults, CancellationToken cancellationToken);

    /// <summary>Removes a document and all of its chunks from the index. Deleting a document
    /// that was never indexed is not an error.</summary>
    Task DeleteAsync(string documentId, CancellationToken cancellationToken);
}

public sealed record KnowledgeSearchHit(string Content, double Score);

internal sealed class FluxIndexKnowledgeIndex(IFluxIndexContext context) : IKnowledgeIndex
{
    // The context is shared by every request and by the model projection service, which call in
    // parallel; FluxIndex opens a database context per operation, so no caller-side serialization
    // is needed (ConcurrentCalls_AllSucceed pins this against PostgreSQL).
    // TODO(upstream: FluxIndex concurrent identity table creation): the first write or search on a
    // new database creates the embedding-identity table. FluxIndex 0.106.1 made that safe by taking
    // a schema lock, but it rents a further connection from the same pool while overlapping callers
    // hold theirs, so with a pool as small as ConnectionPoolDefaults' the first calls wait for each
    // other until the rent times out. Until a release creates the table without that, calls go one
    // at a time until one write or search has completed; after that they overlap freely.
    private readonly SemaphoreSlim _firstUse = new(1, 1);
    private volatile bool _identityTableExists;

    public Task IndexAsync(string content, string documentId, Dictionary<string, object> metadata, CancellationToken cancellationToken) =>
        UntilTheTableExistsAsync(
            async () =>
            {
                await context.Indexer.IndexDocumentAsync(content, documentId, metadata, cancellationToken);
                return true;
            },
            createsTheTable: true, cancellationToken);

    // DeleteByDocumentIdAsync removes the vector chunks and the keyword postings together; its
    // bool result only says whether anything existed, which callers don't need.
    public Task DeleteAsync(string documentId, CancellationToken cancellationToken) =>
        UntilTheTableExistsAsync(
            () => context.Indexer.DeleteByDocumentIdAsync(documentId, cancellationToken),
            createsTheTable: false, cancellationToken);

    public async Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(string query, Dictionary<string, object> filter, int maxResults, CancellationToken cancellationToken)
    {
        // Retriever.SearchAsync is vector-only (its own doc comment: "벡터 유사도 검색") — with
        // no production embedding endpoint configured (e.g. in tests, see KnowledgeOptions),
        // FluxIndex falls back to InMemoryEmbeddingService, whose similarity scores are not
        // semantically meaningful and can miss an exact-term match entirely. HybridSearchAsync's
        // keyword leg is unaffected by embedding quality, so it catches what pure vector search
        // would drop while still counting toward relevance when a real embedding IS configured.
        var results = await UntilTheTableExistsAsync(
            () => context.Retriever.HybridSearchAsync(query, query, maxResults, vectorWeight: 0.5, filter, cancellationToken),
            createsTheTable: true, cancellationToken);
        return results
            .OrderByDescending(r => r.Score)
            .Select(r => new KnowledgeSearchHit(r.DocumentChunk.Content, r.Score))
            .ToList();
    }

    private async Task<T> UntilTheTableExistsAsync<T>(Func<Task<T>> action, bool createsTheTable, CancellationToken cancellationToken)
    {
        if (_identityTableExists)
        {
            return await action();
        }

        await _firstUse.WaitAsync(cancellationToken);
        try
        {
            var result = await action();
            if (createsTheTable)
            {
                _identityTableExists = true;
            }

            return result;
        }
        finally
        {
            _firstUse.Release();
        }
    }
}
