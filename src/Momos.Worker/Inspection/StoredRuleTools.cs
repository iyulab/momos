using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Momos.Worker.Analysis;

namespace Momos.Worker.Inspection;

/// <summary>
/// What the pass over the stored data writes down: each rule that must hold, with the place that enforces it.
/// A rule for which no such place can be named is a suspicion. Asking for the place, and reading it, is the
/// point: asked only what may go wrong, a tester names what the code does and overlooks what it never does.
/// </summary>
public sealed partial class StoredRuleTools(int maxSuspicions, SourceExcerpts sources)
{
    private readonly HashSet<string> _known = [];
    private readonly List<string> _rules = [];
    private readonly List<(bool Ordinary, Suspicion Suspicion)> _unenforced = [];

    /// <summary>The rules written down, each with what was named as enforcing it.</summary>
    public IReadOnlyList<string> Rules => _rules;

    /// <summary>The rules nothing enforces, those that ordinary work breaks first.</summary>
    public IReadOnlyList<Suspicion> Suspicions =>
        [.. _unenforced.OrderByDescending(u => u.Ordinary).Take(maxSuspicions).Select(u => u.Suspicion)];

    public IReadOnlyList<AIFunction> All() => [AIFunctionFactory.Create(RecordRule)];

    [Description("Write down one rule that must always hold for something this project stores, and the place that enforces it.")]
    public async Task<string> RecordRule(
        [Description("What is stored: the table, collection or file, as the code names it.")] string record,
        [Description("The rule, in one line.")] string rule,
        [Description("The file that defines this record or writes it, as a path from the workspace root.")] string file,
        [Description("The lines in that file, such as 120-150.")] string lines,
        [Description("The place that refuses to store what breaks the rule: file and lines, such as src/Orders.cs 40-52. " +
            "A constraint in the schema or a check in the code that you have read. Empty if you looked and there is none.")] string? enforcedAt = null,
        [Description("Only if there is none: the exact action that breaks the rule, step by step.")] string? brokenBy = null,
        [Description("Only if there is none: true if one user gets there during ordinary work; false if it takes a race, an attack or a rare size.")] bool ordinaryWork = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(record) || string.IsNullOrWhiteSpace(rule) || string.IsNullOrWhiteSpace(file))
        {
            return "Rejected: Record, Rule and File must not be empty.";
        }

        var key = ModelIds.NormalizeTopic($"{record} {rule}");
        if (_known.Contains(key))
        {
            return "Rejected: that rule is already written down.";
        }

        if (!string.IsNullOrWhiteSpace(enforcedAt))
        {
            var place = Place().Match(enforcedAt);
            var path = place.Groups["file"].Value;
            if (await sources.ReadAsync(path, place.Groups["lines"].Value, cancellationToken) is null)
            {
                return $"Rejected: there is no file '{path}' in the repository. Give the file and lines that enforce the rule, or leave EnforcedAt empty if nothing does.";
            }

            _known.Add(key);
            _rules.Add($"{record.Trim()}: {rule.Trim()} — {enforcedAt.Trim()}");
            return "Recorded.";
        }

        if (string.IsNullOrWhiteSpace(brokenBy))
        {
            return "Rejected: if nothing enforces the rule, say in BrokenBy which action breaks it.";
        }

        var code = await sources.ReadAsync(file, lines, cancellationToken);
        if (code is null)
        {
            return $"Rejected: there is no file '{file}' in the repository. Give one path from the workspace root.";
        }

        _known.Add(key);
        _rules.Add($"{record.Trim()}: {rule.Trim()} — nothing");
        _unenforced.Add((ordinaryWork, new Suspicion(
            $"{record.Trim()}: nothing enforces that {rule.Trim()}", $"{file.Trim()} {lines?.Trim()}".TrimEnd(), brokenBy.Trim(),
            $"The action is refused, or the stored data still follows the rule: {rule.Trim()}", code)));
        return "Recorded. A tester will try it.";
    }

    // The first place named, when several are: "src/Orders.cs 40-52; src/Import.cs 8".
    [GeneratedRegex(@"^\s*(?<file>[^;,()]*?)(?:[\s:#]+L?(?<lines>\d+(?:\s*-\s*L?\d+)?))?\s*(?:[;,(].*)?$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Place();
}
