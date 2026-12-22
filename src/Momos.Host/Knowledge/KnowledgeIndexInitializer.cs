using FluxIndex.SDK;

namespace Momos.Host.Knowledge;

/// <summary>
/// Builds the knowledge store while the Host starts. Building it connects to the database,
/// creates what is missing (pgvector, the tables) and checks the vector size, so a store that is
/// unreachable, lacks pgvector or was provisioned for another embedding size stops startup here —
/// instead of the Host starting cleanly and the first request that touches knowledge failing with
/// a 500.
/// </summary>
internal sealed class KnowledgeIndexInitializer(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            services.GetRequiredService<IFluxIndexContext>();
            return Task.CompletedTask;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The project knowledge store ({KnowledgeOptions.SectionName}:ConnectionString) could not be initialized: {ex.Message}",
                ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
