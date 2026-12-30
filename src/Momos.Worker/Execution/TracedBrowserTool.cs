using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Momos.Worker.Execution;

/// <summary>
/// Records a browser tool's calls in the run's trace. Like a command's, an entry says what was done
/// and not what came back — nor what was typed, which may be someone's data. What came back goes to the
/// run's <see cref="RunOutputLedger"/>, where a finding that quotes it is checked.
/// </summary>
/// <param name="evaluate">Runs a script in the page, to ask it what it showed for a moment; null to leave that out.</param>
internal sealed partial class TracedBrowserTool(AIFunction tool, ToolCallTraceSink trace, RunOutputLedger outputs, AIFunction? evaluate = null) : DelegatingAIFunction(tool)
{
    private const int MaxSummary = 200;

    // What a call was aimed at. The text of browser_type and browser_fill_form is left out.
    private static readonly string[] Shown = ["url", "element", "key", "action", "filter", "width"];

    // The calls that look at the page. Asking takes half a second, so not after every one.
    private static readonly HashSet<string> Looks = ["browser_snapshot", "browser_find", "browser_evaluate", "browser_wait_for"];

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var summary = string.Join(' ', Shown.Select(n => arguments.TryGetValue(n, out var v) ? v?.ToString() : null).Where(v => !string.IsNullOrEmpty(v)));
        summary = summary.Length > MaxSummary ? summary[..MaxSummary] : summary;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await base.InvokeCoreAsync(arguments, cancellationToken);
            trace.Add(new ToolCallEntry(Name, summary, !IsError(result), (int)stopwatch.ElapsedMilliseconds));
            outputs.AddAction(Name, Name == "browser_resize" && arguments.TryGetValue("width", out var width) && int.TryParse(width?.ToString(), out var pixels) ? pixels : null,
                PasswordField().IsMatch(JsonSerializer.Serialize(arguments.Where(a => a.Key is "element" or "fields"), AIJsonUtilities.DefaultOptions)));
            var text = Text(result);
            if (evaluate is not null && Looks.Contains(Name) && !IsError(result) && await ShownAndGone.SinceLastLookAsync(evaluate, cancellationToken) is { } gone)
            {
                // Before the rest: the browser puts the agent's own script last, and what stands after that is not taken as evidence.
                text = gone + text;
            }

            outputs.AddBrowserCall(Name, summary, text, Name == "browser_evaluate" && arguments.TryGetValue("function", out var script) ? script?.ToString() : null);
            // As text, not as the JSON around it: what the agent reads is what it has to quote.
            return text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            trace.Add(new ToolCallEntry(Name, summary, Success: false, (int)stopwatch.ElapsedMilliseconds));
            throw;
        }
    }

    // An MCP result is an object whose content holds the text blocks the agent reads.
    internal static string Text(object? result) => result switch
    {
        JsonElement { ValueKind: JsonValueKind.Object } json when json.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array =>
            string.Join('\n', content.EnumerateArray().Select(c => c.TryGetProperty("text", out var text) ? text.GetString() : null)),
        _ => result?.ToString() ?? string.Empty,
    };

    [GeneratedRegex("password|passwd|비밀번호|암호", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordField();

    private static bool IsError(object? result) =>
        result is JsonElement { ValueKind: JsonValueKind.Object } json
        && json.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True;
}
