using FluxIndex.Providers.OpenAI.Services;
using FluxIndex.SDK;
using FluxIndex.SDK.Services;
using FluxIndex.Storage.PostgreSQL;
using Microsoft.AspNetCore.Diagnostics;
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
                .UsePostgreSQL(ConnectionPoolDefaults.WithMaximumPoolSize(options.ConnectionString))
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
        services.AddExceptionHandler<KnowledgeUnavailableHandler>();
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

/// <summary>The index cannot be used for now, because the service that embeds text for it does not answer.</summary>
public sealed class KnowledgeUnavailableException(Exception inner)
    : Exception("The embedding service the knowledge index depends on does not answer.", inner);

// The context is shared by every request and by the model projection service, which call in parallel.
internal sealed class FluxIndexKnowledgeIndex(IFluxIndexContext context, IOptions<KnowledgeOptions> options) : IKnowledgeIndex
{
    public Task IndexAsync(string content, string documentId, Dictionary<string, object> metadata, CancellationToken cancellationToken) =>
        EmbeddingAsync(() => context.Indexer.IndexDocumentAsync(content, documentId, metadata, cancellationToken), cancellationToken);

    // DeleteByDocumentIdAsync removes the vector chunks and the keyword postings together; its
    // bool result only says whether anything existed, which callers don't need.
    public Task DeleteAsync(string documentId, CancellationToken cancellationToken) =>
        context.Indexer.DeleteByDocumentIdAsync(documentId, cancellationToken);

    public async Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(string query, Dictionary<string, object> filter, int maxResults, CancellationToken cancellationToken)
    {
        // Retriever.SearchAsync is vector-only (its own doc comment: "벡터 유사도 검색") — with
        // no production embedding endpoint configured (e.g. in tests, see KnowledgeOptions),
        // FluxIndex falls back to InMemoryEmbeddingService, whose similarity scores are not
        // semantically meaningful and can miss an exact-term match entirely. HybridSearchAsync's
        // keyword leg is unaffected by embedding quality, so it catches what pure vector search
        // would drop while still counting toward relevance when a real embedding IS configured.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(options.Value.SearchTimeout);
        var results = await EmbeddingAsync(
            () => context.Retriever.HybridSearchAsync(query, query, maxResults, vectorWeight: 0.5, filter, stop.Token), cancellationToken);
        return results
            .OrderByDescending(r => r.Score)
            .Select(r => new KnowledgeSearchHit(r.DocumentChunk.Content, r.Score))
            .ToList();
    }

    // The embedding service is the only thing the index reaches over HTTP; its client gives up with a
    // cancellation of its own when an answer takes too long.
    private static async Task<T> EmbeddingAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && Causes(ex).Any(c => c is HttpRequestException or OperationCanceledException))
        {
            throw new KnowledgeUnavailableException(ex);
        }
    }

    private static IEnumerable<Exception> Causes(Exception exception)
    {
        for (var cause = exception; cause is not null; cause = cause.InnerException)
        {
            yield return cause;
        }
    }
}

/// <summary>Tells the caller that it may try again, rather than that the Host is broken.</summary>
internal sealed class KnowledgeUnavailableHandler(IProblemDetailsService problems, ILogger<KnowledgeUnavailableHandler> logger) : IExceptionHandler
{
    public ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not KnowledgeUnavailableException)
        {
            return ValueTask.FromResult(false);
        }

        logger.LogWarning(exception, "The knowledge index could not be used");
        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = { Status = StatusCodes.Status503ServiceUnavailable, Title = "The knowledge index is not available right now.", Detail = "The embedding service does not answer. Try again later." },
        });
    }
}
