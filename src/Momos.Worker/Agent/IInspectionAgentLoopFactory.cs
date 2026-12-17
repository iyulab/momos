using IronHive.Agent.Loop;
using Microsoft.Extensions.AI;
using Momos.Worker.Execution;
using Momos.Worker.Inspection;

namespace Momos.Worker.Agent;

/// <summary>
/// Builds the agent loop for one inspection pass against a session the caller owns: the command and
/// knowledge tools, the pass's own tools, and a browser's when the run has one. Every call goes to
/// <c>record</c>, which the passes of one inspection share, and is watched by <c>monitor</c>.
/// </summary>
public interface IInspectionAgentLoopFactory
{
    Task<IAgentLoop> CreateInspectionLoopAsync(
        ExecutionSessionHandle session,
        Guid projectId,
        IReadOnlyList<AIFunction> passTools,
        IReadOnlyList<AIFunction> browserTools,
        string systemPrompt,
        PassToolMonitor monitor,
        InspectionRecord record,
        CancellationToken cancellationToken);
}
