using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Momos.Worker.Analysis;

namespace Momos.Worker.Inspection;

/// <summary>
/// What the pass over the stored data writes down: each rule that must hold, with the place that enforces it.
/// A rule for which no such place can be named is a suspicion. Asking for the place, and reading it, is the
/// point: asked only what may go wrong, a tester names what the code does and overlooks what it never does.
/// The kinds of record are named before any rule, and those left without one are asked for: left to itself, a
/// tester stays with the one or two records everybody thinks of first.
/// </summary>
public sealed partial class StoredRuleTools(int maxSuspicions, SourceExcerpts sources)
{
    private const int MaxRecords = 24;

    private readonly List<string> _records = [];
    private readonly HashSet<string> _covered = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _known = [];
    private readonly List<string> _rules = [];
    private readonly HashSet<string> _constraintsShown = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(bool Ordinary, bool OnlyOnce, int Rank, Suspicion Suspicion)> _unenforced = [];

    /// <summary>The rules written down, each with what was named as enforcing it.</summary>
    public IReadOnlyList<string> Rules => _rules;

    /// <summary>The rules nothing enforces: those that ordinary work breaks first, and of these the ones about what may exist
    /// only once — an area's tester, who follows what the code does, does not come across a check that is not there —
    /// and then one of every record before the second of any.</summary>
    public IReadOnlyList<Suspicion> Suspicions =>
        [.. _unenforced.OrderByDescending(u => u.Ordinary).ThenByDescending(u => u.OnlyOnce).ThenBy(u => u.Rank).Take(maxSuspicions).Select(u => u.Suspicion)];

    /// <summary>The records that were named and have no rule yet.</summary>
    public IReadOnlyList<string> WithoutRule => [.. _records.Where(r => !_covered.Contains(r))];

    public IReadOnlyList<AIFunction> All() => [AIFunctionFactory.Create(NameRecords), AIFunctionFactory.Create(RecordRule)];

    [Description("Name every kind of record this project stores that its users create or change, before you write down rules for them.")]
    public string NameRecords(
        [Description("The tables, collections or files, as the code names them, those the users write most often first.")] string[] records)
    {
        foreach (var record in (records ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()))
        {
            if (_records.Count < MaxRecords && !_records.Contains(record, StringComparer.OrdinalIgnoreCase))
            {
                _records.Add(record);
            }
        }

        return _records.Count == 0 ? "Rejected: name at least one record." : "Recorded." + StillOpen();
    }

    private string StillOpen() => WithoutRule is { Count: > 0 } open ? $" Without a rule so far: {string.Join(", ", open)}." : "";

    // The model says "Order", "dbo.Order" or "Order (the order table)" for the same record.
    private void Cover(string record) =>
        _covered.UnionWith(_records.Where(r => Regex.IsMatch(record, $@"(?<!\w){Regex.Escape(r)}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            || Regex.IsMatch(r, $@"(?<!\w){Regex.Escape(record.Trim())}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));

    [Description("Write down one rule that must always hold for something this project stores, and the place that enforces it.")]
    public async Task<string> RecordRule(
        [Description("What is stored: the table, collection or file, as the code names it.")] string record,
        [Description("The rule, in one line.")] string rule,
        [Description("The file that defines this record or writes it, as a path from the workspace root.")] string file,
        [Description("The lines in that file, such as 120-150.")] string lines,
        [Description("The place that refuses to store what breaks the rule: file and lines, such as src/Orders.cs 40-52. " +
            "A constraint in the schema or a check in the code that you have read. Empty if you looked and there is none.")] string? enforcedAt = null,
        [Description("Only if there is none: the exact action that breaks the rule, step by step.")] string? brokenBy = null,
        [Description("Only if there is none: what somebody then sees, counts or does wrongly because of it — name the screen, the number or the step. " +
            "If two such records may rightly stand side by side, or nobody is worse off, it is no rule: do not record it.")] string? harm = null,
        [Description("Only if there is none: true if one user gets there during ordinary work; false if it takes a race, an attack or a rare size.")] bool ordinaryWork = false,
        [Description("True if the rule says that something may exist only once: which two of these records must not both be stored.")] bool onlyOnce = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(record) || string.IsNullOrWhiteSpace(rule) || string.IsNullOrWhiteSpace(file))
        {
            return "Rejected: Record, Rule and File must not be empty.";
        }

        if (_records.Count == 0)
        {
            return "Rejected: call NameRecords first.";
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
            Cover(record);
            return "Recorded." + StillOpen();
        }

        if (string.IsNullOrWhiteSpace(brokenBy))
        {
            return "Rejected: if nothing enforces the rule, say in BrokenBy which action breaks it.";
        }

        if (string.IsNullOrWhiteSpace(harm))
        {
            return "Rejected: if nothing enforces the rule, say in Harm what somebody then sees, counts or does wrongly. If there is no such thing, it is no rule: go on to the next.";
        }

        var code = await sources.ReadAsync(file, lines, cancellationToken);
        if (code is null)
        {
            return $"Rejected: there is no file '{file}' in the repository. Give one path from the workspace root.";
        }

        // Shown once for a record: a rule the schema holds all the time was written down as held by nothing, and a tester
        // then spent its whole turn finding that out.
        if (_constraintsShown.Add(record.Trim()) && await sources.ConstraintsOnAsync(record, cancellationToken) is { Count: > 0 } constraints)
        {
            return $"Not recorded yet. The repository has these constraints on {record.Trim()}:\n{string.Join('\n', constraints)}\n"
                + "If one of them holds the rule, give it as EnforcedAt. If none does, send the same rule again.";
        }

        _known.Add(key);
        _rules.Add($"{record.Trim()}: {rule.Trim()} — nothing");
        Cover(record);
        var rank = _unenforced.Count(u => u.Suspicion.Title.StartsWith($"{record.Trim()}:", StringComparison.OrdinalIgnoreCase));
        _unenforced.Add((ordinaryWork, onlyOnce, rank, new Suspicion(
            $"{record.Trim()}: nothing enforces that {rule.Trim()}", $"{file.Trim()} {lines?.Trim()}".TrimEnd(), brokenBy.Trim(),
            $"The action is refused, or the stored data still follows the rule: {rule.Trim()}. Otherwise, it is said, this goes wrong: {harm.Trim()}", code)));
        return "Recorded. A tester will try it." + StillOpen();
    }

    // The first place named, when several are: "src/Orders.cs 40-52; src/Import.cs 8".
    [GeneratedRegex(@"^\s*(?<file>[^;,()]*?)(?:[\s:#]+L?(?<lines>\d+(?:\s*-\s*L?\d+)?))?\s*(?:[;,(].*)?$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Place();
}
