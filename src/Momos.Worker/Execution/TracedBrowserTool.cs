using System.Diagnostics;
using Microsoft.Extensions.AI;

namespace Momos.Worker.Execution;

/// <summary>
/// Records a browser tool's calls in the run's trace. Like a command's, an entry says what was done
/// and not what came back — nor what was typed, which may be someone's data.
/// </summary>
internal sealed class TracedBrowserTool(AIFunction tool, ToolCallTraceSink trace) : DelegatingAIFunction(tool)
{
    private const int MaxSummary = 200;

    // What a call was aimed at. The text of browser_type and browser_fill_form is left out.
    private static readonly string[] Shown = ["url", "element", "key", "action", "filter"];

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var summary = string.Join(' ', Shown.Select(n => arguments.TryGetValue(n, out var v) ? v?.ToString() : null).Where(v => !string.IsNullOrEmpty(v)));
        summary = summary.Length > MaxSummary ? summary[..MaxSummary] : summary;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await base.InvokeCoreAsync(arguments, cancellationToken);
            trace.Add(new ToolCallEntry(Name, summary, !IsError(result), (int)stopwatch.ElapsedMilliseconds));
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            trace.Add(new ToolCallEntry(Name, summary, Success: false, (int)stopwatch.ElapsedMilliseconds));
            throw;
        }
    }

    private static bool IsError(object? result) =>
        result is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Object } json
        && json.TryGetProperty("isError", out var error) && error.ValueKind == System.Text.Json.JsonValueKind.True;
}
