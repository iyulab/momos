using Microsoft.Extensions.AI;
using Momos.Worker.Execution;

namespace Momos.Worker.Agent;

/// <summary>
/// Puts an entry in the trace when a run did not end by itself: it used every tool round it was allowed
/// (<see cref="AgentLoopLimitsOptions.MaxIterationsPerRequest"/>), or kept making the same call. Function invocation ends such a
/// run like any other, so a report without findings would otherwise read as if the agent had
/// looked at all it meant to. Wraps the finished pipeline: from there one response carries every
/// round of the run.
/// </summary>
public sealed class EarlyEndNotingChatClient(IChatClient innerClient, int maxRounds, ToolCallTraceSink trace)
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
        // A run that ends by itself ends with the agent's own words; one a loop guard ended, with that guard's answer to a call.
        else if (response.Messages is [.., { } last] && last.Role == ChatRole.Tool)
        {
            var call = last.Contents.OfType<FunctionResultContent>().LastOrDefault()?.CallId;
            var tool = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().LastOrDefault(c => c.CallId == call)?.Name;
            trace.Add(new ToolCallEntry("RepeatedCall", $"The run was ended because it kept repeating the same {tool} call; the agent may have had more to look at.", Success: false, 0));
        }

        return response;
    }
}
