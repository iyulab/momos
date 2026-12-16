using Microsoft.Extensions.AI;
using Momos.Worker.Execution;

namespace Momos.Worker.Agent;

/// <summary>
/// Puts an entry in the trace when a run used every tool round it was allowed
/// (<see cref="AgentLoopLimitsOptions.MaxIterationsPerRequest"/>). Function invocation ends such a
/// run like any other, so a report without findings would otherwise read as if the agent had
/// looked at all it meant to. Wraps the finished pipeline: from there one response carries every
/// round of the run.
/// </summary>
public sealed class RoundLimitNotingChatClient(IChatClient innerClient, int maxRounds, ToolCallTraceSink trace)
    : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        if (response.Messages.Count(m => m.Contents.OfType<FunctionCallContent>().Any()) >= maxRounds)
        {
            trace.Add(new ToolCallEntry("RoundLimit", $"The run used all {maxRounds} of its tool rounds; the agent may have had more to look at.", Success: false, 0));
        }

        return response;
    }
}
