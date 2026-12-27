using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Momos.Worker.Execution;

/// <summary>
/// Gives up on a browser call that does not come back. A script in the page that waits for something that never
/// happens, or never ends, is waited for by the browser without a limit; it took a whole pass its time.
/// </summary>
internal sealed class TimedBrowserTool(AIFunction tool, TimeSpan limit) : DelegatingAIFunction(tool)
{
    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(limit);
        try
        {
            return await base.InvokeCoreAsync(arguments, stop.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var text = $"### Error\nNot finished within {limit.TotalSeconds:0} seconds, so it was given up; what it did until then stays done. Do not send the same again. "
                + "If it was a script, let it wait for nothing that may never come, and do less at once. If the page answers nothing now, open it again with browser_navigate.";
            return JsonSerializer.SerializeToElement(new { isError = true, content = new[] { new { type = "text", text } } });
        }
    }
}
