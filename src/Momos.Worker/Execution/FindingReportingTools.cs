using System.ComponentModel;

namespace Momos.Worker.Execution;

/// <summary>What a tester may call a defect. That something is only a question is not its to choose: it would be the
/// easy way out of every doubt.</summary>
public enum DefectCategory
{
    FunctionalDefect,
    UxConsistency,
}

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
    public int Refused => _refusals.Count;

    /// <summary>Why, once each. The words are the tool's own and quote nothing of the project.</summary>
    public IEnumerable<string> Refusals => _refusals.Distinct(StringComparer.Ordinal);

    private readonly List<string> _refusals = [];

    internal string Refuse(string why)
    {
        // What follows the first line can quote the project's output, which no log gets.
        _refusals.Add(why.Split('\n')[0]);
        return $"Rejected: {why}";
    }

    [Description(
        "Report one concrete finding (a functional defect or a UX inconsistency) you reproduced " +
        "in this run with RunCommand or the browser tools. The quoted output is checked: it must be " +
        "what a call that ran something returned. Do not call this to report a clean " +
        "bill of health — if nothing was found, simply finish without calling it.")]
    public Task<string> ReportFinding(
        DefectCategory category,
        [Description("The defect: what happens, when, and what should happen instead.")] string description,
        [Description("How to reproduce it, step by step.")] string steps,
        [Description("The part of one call's output that shows the defect, copied exactly. A line with only ... marks what you leave out, and separates what different browser calls returned.")] string output,
        CancellationToken cancellationToken = default) =>
        ReportAsync(category == DefectCategory.UxConsistency ? FindingCategory.UxConsistency : FindingCategory.FunctionalDefect, description, steps, output, cancellationToken);

    internal async Task<string> ReportAsync(FindingCategory category, string description, string steps, string output, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(steps))
        {
            return Refuse("Description and Steps must not be empty.");
        }

        var (found, problem) = await outputs.FindAsync(output ?? string.Empty, cancellationToken);
        if (found is null)
        {
            return Refuse(problem!);
        }

        var shown = $"\n\n$ {found.Source}\n{found.Quote}";
        if (sink.Findings.Any(f => f.Evidence.EndsWith(shown, StringComparison.Ordinal)))
        {
            return Refuse("a finding with this same output is already reported. If it is the same defect, it needs no second finding.");
        }

        sink.Add(new FindingPayload(category, description.Trim(), $"{steps.Trim()}{shown}"));
        return "Recorded.";
    }
}
