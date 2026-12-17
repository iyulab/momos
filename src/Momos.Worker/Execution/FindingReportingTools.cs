using System.ComponentModel;

namespace Momos.Worker.Execution;

/// <summary>
/// Exposes finding submission as a native in-process agent tool (mirrors
/// <see cref="CodeExecutionTools"/>'s <c>AIFunctionFactory.Create</c> wrapping) — the
/// agent calls this once per reproduced defect. The output it quotes is checked against what this
/// run's calls really returned (<see cref="RunOutputLedger"/>), and the finding's evidence names the
/// call it came from, so a defect that was only read out of the code cannot pass as a reproduced one.
/// </summary>
public sealed class FindingReportingTools(FindingSink sink, RunOutputLedger outputs)
{
    /// <summary>How many calls were answered with a rejection.</summary>
    public int Refused { get; private set; }

    [Description(
        "Report one concrete finding (a functional defect or a UX inconsistency) you reproduced " +
        "in this run with RunCommand or the browser tools. The quoted output is checked: it must be " +
        "what a call that ran something returned. Do not call this to report a clean " +
        "bill of health — if nothing was found, simply finish without calling it.")]
    public async Task<string> ReportFinding(
        FindingCategory category,
        [Description("The defect: what happens, when, and what should happen instead.")] string description,
        [Description("How to reproduce it, step by step.")] string steps,
        [Description("The part of one call's output that shows the defect, copied exactly. A line with only ... marks what you leave out.")] string output,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(steps))
        {
            Refused++;
            return "Rejected: Description and Steps must not be empty.";
        }

        var (found, problem) = await outputs.FindAsync(output ?? string.Empty, cancellationToken);
        if (found is null)
        {
            Refused++;
            return $"Rejected: {problem}";
        }

        var shown = $"\n\n$ {found.Source}\n{found.Quote}";
        if (sink.Findings.Any(f => f.Evidence.EndsWith(shown, StringComparison.Ordinal)))
        {
            Refused++;
            return "Rejected: a finding with this same output is already reported. If it is the same defect, it needs no second finding.";
        }

        sink.Add(new FindingPayload(category, description.Trim(), $"{steps.Trim()}{shown}"));
        return "Recorded.";
    }
}
