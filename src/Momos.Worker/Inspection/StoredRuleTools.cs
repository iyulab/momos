using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Momos.Worker.Analysis;

namespace Momos.Worker.Inspection;

/// <summary>
/// What the pass over the stored data writes down: each rule that must hold, with the place that enforces it.
/// A rule for which no such place can be named is a suspicion. Asking for the place, and reading it, is the
/// point: asked only what may go wrong, a tester names what the code does and overlooks what it never does.
/// The kinds of record are named before any rule, and for each it is asked what tells two of them apart: left to
/// itself, a tester stays with the one or two records everybody thinks of first, and takes a record for done
/// once any rule for it is written down. Whether the schema holds the answer is looked up here, not taken from the tester.
/// </summary>
public sealed partial class StoredRuleTools(int maxSuspicions, SourceExcerpts sources)
{
    private const int MaxRecords = 30;

    // What a person tells two apart by is short: the order and its line, the item and its round. A longer list
    // describes the record, and two that agree in all of it are seldom a mistake anybody meets.
    private const int MaxColumnsOfAKey = 3;

    private readonly List<string> _records = [];
    private readonly HashSet<string> _toldApart = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _known = [];
    private readonly List<string> _rules = [];
    private readonly HashSet<string> _constraintsShown = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _definitionsShown = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _numbersShown = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _manyColumnsAsked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _schemaCited = new(StringComparer.OrdinalIgnoreCase);
    private bool _tablesShown;
    private readonly List<(bool Ordinary, bool OnlyOnce, Weight Weight, int Rank, int Record, Suspicion Suspicion)> _unenforced = [];

    // Only about half of all that is written down gets its turn before the tokens are gone. A number that counts what is under
    // one parent says by itself that there may be one of each. A log rightly tells of the same thing twice.
    private enum Weight { Numbered, Other, Log }

    // Of a tester that does nothing for this many records in a row, each asked for alone, nothing more is expected.
    private const int MaxAskedInVain = 3;

    private readonly HashSet<string> _askedAlone = new(StringComparer.OrdinalIgnoreCase);
    private int? _openWhenAsked;
    private int _askedInVain;

    /// <summary>The rules written down, each with what was named as enforcing it.</summary>
    public IReadOnlyList<string> Rules => _rules;

    /// <summary>The rules nothing enforces: those that ordinary work breaks first, and of these the ones about what may exist
    /// only once — an area's tester, who follows what the code does, does not come across a check that is not there —
    /// with the numbered ones first and those about a log last,
    /// and then one of every record before the second of any, those the users write most often first.</summary>
    public IReadOnlyList<Suspicion> Suspicions =>
        [.. _unenforced.OrderByDescending(u => u.Ordinary).ThenByDescending(u => u.OnlyOnce).ThenBy(u => u.Weight).ThenBy(u => u.Rank).ThenBy(u => u.Record).Take(maxSuspicions).Select(u => u.Suspicion)];

    /// <summary>The records that were named and of which it is not said yet what tells two apart.</summary>
    public IReadOnlyList<string> NotToldApart => [.. _records.Where(r => !_toldApart.Contains(r))];

    /// <summary>What a tester that stopped still has to write down, or null when nothing more is to be had from it.
    /// It is asked for every record left at once while that gets it on. Once it does not, for one record at a time: a tester
    /// that read many definitions in one go no longer has them in front of it, and reads them all again when asked for all.</summary>
    public string? Owed()
    {
        var open = NotToldApart;
        if (open.Count == 0)
        {
            return _rules.Count == 0 ? InspectionPrompts.StoredRulesNotBegun : null;
        }

        var gotOn = _openWhenAsked is not { } before || open.Count < before;
        _openWhenAsked = open.Count;
        if (gotOn && _askedAlone.Count == 0)
        {
            return InspectionPrompts.StoredRulesUnfinished(open);
        }

        _askedInVain = gotOn ? 0 : _askedInVain + 1;
        if (_askedInVain > MaxAskedInVain || open.FirstOrDefault(r => !_askedAlone.Contains(r)) is not { } next)
        {
            return null;
        }

        _askedAlone.Add(next);
        return InspectionPrompts.StoredRulesOneRecord(next);
    }

    public IReadOnlyList<AIFunction> All() =>
        [AIFunctionFactory.Create(NameRecords), AIFunctionFactory.Create(RecordIdentity), AIFunctionFactory.Create(RecordRule)];

    [Description("Name every kind of record this project stores that its users create or change, before you write down rules for them.")]
    public async Task<string> NameRecords(
        [Description("The tables, collections or files, as the code names them, those the users write most often first.")] string[] records,
        CancellationToken cancellationToken = default)
    {
        foreach (var record in (records ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()))
        {
            if (_records.Count < MaxRecords && !_records.Contains(record, StringComparer.OrdinalIgnoreCase))
            {
                _records.Add(record);
            }
        }

        if (_records.Count == 0)
        {
            return "Rejected: name at least one record.";
        }

        var others = "";
        if (!_tablesShown)
        {
            _tablesShown = true;
            var missing = (await sources.TablesAsync(cancellationToken)).Where(t => !_records.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
            others = missing.Count > 0
                ? $" The schema also defines: {string.Join(", ", missing)}. If the users create or change any of these, call NameRecords again with them."
                : "";
        }

        return "Recorded." + others + StillOpen();
    }

    private string StillOpen() => NotToldApart is { Count: > 0 } open ? $" RecordIdentity is still missing for: {string.Join(", ", open)}." : "";

    // The model says "Order", "dbo.Order" or "Order (the order table)" for the same record.
    private static bool IsSame(string said, string record) =>
        Regex.IsMatch(said, $@"(?<!\w){Regex.Escape(record)}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
        || Regex.IsMatch(record, $@"(?<!\w){Regex.Escape(said.Trim())}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private void ToldApart(string record) => _toldApart.UnionWith(_records.Where(r => IsSame(record, r)));

    [Description("Say what tells two records of one kind apart for a person, and what stops the same one from being stored twice.")]
    public async Task<string> RecordIdentity(
        [Description("What is stored: the table, collection or file, as the code names it.")] string record,
        [Description("The columns whose values together tell two of them apart for a person, as the schema names them, such as OrderId and LineNo. " +
            "Never the generated id. Empty if two that are alike in everything may rightly stand side by side.")] string[]? toldApartBy,
        [Description("The file that defines this record or writes it, as a path from the workspace root.")] string file,
        [Description("The lines in that file, such as 120-150.")] string lines,
        [Description("A check in the code, on every way that writes the record, that refuses the second one: file and lines that you have read. " +
            "Empty if there is none. The constraints of the schema are looked up for you.")] string? checkedAt = null,
        [Description("If nothing refuses it: the exact action that stores the same one twice, step by step.")] string? twiceBy = null,
        [Description("If nothing refuses it: what somebody then sees, counts or does wrongly because of the two.")] string? harm = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(record) || string.IsNullOrWhiteSpace(file))
        {
            return "Rejected: Record and File must not be empty.";
        }

        if (_records.Count == 0)
        {
            return "Rejected: call NameRecords first.";
        }

        record = record.Trim();
        string[] columns = [.. (toldApartBy ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim())];
        if (columns.Length == 1 && (columns[0].Equals("id", StringComparison.OrdinalIgnoreCase)
            || ModelIds.NormalizeTopic(columns[0]) == ModelIds.NormalizeTopic($"{record}Id")))
        {
            return $"Rejected: {columns[0]} is the generated id. The same thing entered twice gets two of them, so it tells nobody that the second is the first one again. "
                + "Give the columns a person would compare, or none if nobody would mind the second one.";
        }

        var definition = await sources.ReadAsync(file, lines, cancellationToken);
        if (columns.Length == 0)
        {
            if (definition is null)
            {
                return NoSuchFile(file);
            }

            if (_definitionsShown.Add(record))
            {
                return $"Not recorded yet. This is what you gave as {record}:\n{definition}\n"
                    + "By what would a person see that the second of two is the first one entered again: what it hangs on, and its number, round, kind or date? "
                    + "Send it again with those columns. Only if nobody would mind the second one, send the same again.";
            }

            // Said of many records in one go, this was also said of the lines of an order and of numbered rounds.
            if (_numbersShown.Add(record) && await sources.WholeNumbersOfAsync(record, definition, cancellationToken) is { Count: > 0 } numbers)
            {
                return $"Not recorded yet. {record} has these whole numbers: {string.Join(", ", numbers)}. Does one of them count the records under the same parent — its first, second, third? "
                    + "Then the same number twice under one parent is the same one entered twice: send it again with the column of the parent and that number. "
                    + "If they are all amounts or settings, send the same again.";
            }

            _rules.Add($"{record}: two that are alike may stand side by side");
            ToldApart(record);
            return "Recorded." + StillOpen();
        }

        // The item and its round were named together with ten more columns, down to the notes and the path of a file: so put,
        // the rule is broken only by two that agree in all of it, and it went to the end of the list, where nothing is tried.
        if (columns.Length > MaxColumnsOfAKey && _manyColumnsAsked.Add(record))
        {
            return $"Not recorded yet. These {columns.Length} columns describe {record}. Somebody who enters the same one again by mistake may well type another note or date, and it is still the same one. "
                + $"Which of them, {MaxColumnsOfAKey} at most, does a person go by: what it hangs on, and its number, round or kind? Send it again with only those. "
                + "If two that differ in any one of the columns are rightly two, send the same again.";
        }

        var rule = $"no two are stored with the same {string.Join(" and ", columns)}";
        if (!_known.Add($"identity {ModelIds.NormalizeTopic(record)}"))
        {
            return "Rejected: that is already written down for this record.";
        }

        var constraints = await sources.ConstraintsOnAsync(record, cancellationToken);
        if (constraints.FirstOrDefault(c => HoldsApart(c, columns)) is { } holds)
        {
            return Hold($"{record}: {rule} — {holds}");
        }

        if (definition is null)
        {
            return Again(NoSuchFile(file));
        }

        // Asked once, with the definition at hand: a tester names what the record hangs on and leaves out what counts the
        // records under it, and a constraint can be spread over lines or built in code, which only a reader sees.
        if (_definitionsShown.Add(record))
        {
            _constraintsShown.Add(record);
            return Again($"Not recorded yet. No constraint over {string.Join(" and ", columns)} was found on {record}."
                + (constraints.Count > 0 ? $" The repository has these:\n{string.Join('\n', constraints)}" : "")
                + $"\nThis is what you gave as {record}:\n{definition}\n"
                + $"1. May two of them rightly have the same {string.Join(" and ", columns)}? Then the columns in which those two differ, such as a round, a number, a kind or a date, belong to ToldApartBy too.\n"
                + "2. Leave out what somebody can change later while it stays the same one, such as a status, a note or a token: two entered by mistake may differ in it.\n"
                + "3. If a constraint or a check in the code refuses the second one, give it as CheckedAt.\nSend it again, corrected or the same.");
        }

        if (!string.IsNullOrWhiteSpace(checkedAt))
        {
            // Some named the very index that was just shown not to do it, and said so in the same line.
            if (constraints.Any(c => c.StartsWith($"{PlaceOf(checkedAt).File}:", StringComparison.OrdinalIgnoreCase)) && _schemaCited.Add(record))
            {
                return Again($"Not recorded yet. The constraints there were looked at, and none is over {string.Join(" and ", columns)}: one that is about another column does not refuse the second one. "
                    + "Leave CheckedAt empty and say in TwiceBy and Harm what happens — or send the same again if those lines do refuse it.");
            }

            if (await sources.ReadAsync(PlaceOf(checkedAt).File, PlaceOf(checkedAt).Lines, cancellationToken) is not { } check)
            {
                return Again($"Rejected: there is no file '{PlaceOf(checkedAt).File}' in the repository. Give the file and lines of the check, or leave CheckedAt empty if there is none.");
            }

            // Asked whether those lines do refuse it, a tester sent them again, and the rule passed for one that holds. In SQL
            // it can be read off: only code needs a reader.
            return PlaceOf(checkedAt).File.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) && !RefusesInSql(check, columns)
                ? Again($"Rejected: nothing in those lines makes {string.Join(" and ", columns)} unique. An index that is not UNIQUE, a foreign key or a CHECK of one value refuses no second one. "
                    + "Leave CheckedAt empty and say in TwiceBy and Harm what happens, or give the lines of the code that refuses it.")
                : Hold($"{record}: {rule} — {checkedAt.Trim()}");
        }

        if (string.IsNullOrWhiteSpace(twiceBy) || string.IsNullOrWhiteSpace(harm))
        {
            return Again("Rejected: if nothing refuses the second one, say in TwiceBy which action stores it and in Harm what then goes wrong for somebody. "
                + "If nothing does, two alike may stand side by side: leave ToldApartBy empty.");
        }

        var counting = await sources.WholeNumbersOfAsync(record, definition, cancellationToken);
        var weight = LogName().IsMatch(record) ? Weight.Log
            : columns.Length > 1 && columns.Intersect(counting, StringComparer.OrdinalIgnoreCase).Any() ? Weight.Numbered : Weight.Other;
        Unenforced(record, rule, file, lines, twiceBy, harm, definition, ordinary: columns.Length <= MaxColumnsOfAKey, onlyOnce: true, weight);
        ToldApart(record);
        return "Recorded. A tester will try it." + StillOpen();

        string Hold(string held)
        {
            _rules.Add(held);
            ToldApart(record);
            return $"Recorded: {held}." + StillOpen();
        }

        string Again(string answer)
        {
            _known.Remove($"identity {ModelIds.NormalizeTopic(record)}");
            return answer;
        }
    }

    // "OrderStateLog", "price_history", "AuditTrail", but no "Catalog".
    [GeneratedRegex(@"(?:(?<![A-Za-z])(?:log|history|trail|journal)|Log|History|Trail|Journal)s?(?![A-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex LogName();

    private static string NoSuchFile(string file) => $"Rejected: there is no file '{file}' in the repository. Give one path from the workspace root.";

    private static bool RefusesInSql(string numberedLines, string[] columns)
    {
        var sql = LineNumber().Replace(numberedLines, string.Empty);
        return Trigger().IsMatch(sql) || UniqueInSql().Matches(sql).Any(m => ColumnsIn(m.Groups["columns"].Value) is { Count: > 0 } over
            && over.All(o => columns.Contains(o, StringComparer.OrdinalIgnoreCase)));
    }

    private static List<string> ColumnsIn(string list) => [.. Name().Matches(list).Select(m => m.Value)
        .Where(n => !n.Equals("ASC", StringComparison.OrdinalIgnoreCase) && !n.Equals("DESC", StringComparison.OrdinalIgnoreCase))];

    // A unique index over some of the columns that tell two apart refuses the second one all the more. One that
    // skips some rows may hold for a token that is often empty and say nothing about the record: a reader decides.
    private static bool HoldsApart(string constraint, string[] columns) =>
        UniqueOver().Match(constraint) is { Success: true } unique
        && ColumnsIn(unique.Groups["columns"].Value) is { Count: > 0 } over
        && over.All(o => columns.Contains(o, StringComparer.OrdinalIgnoreCase))
        && !Filtered().IsMatch(constraint);

    private static (string File, string? Lines) PlaceOf(string place)
    {
        var match = Place().Match(place);
        return (match.Groups["file"].Value, match.Groups["lines"].Value);
    }

    private void Unenforced(string record, string rule, string file, string? lines, string brokenBy, string harm, string code, bool ordinary, bool onlyOnce, Weight weight = Weight.Other)
    {
        _rules.Add($"{record}: {rule} — nothing");
        var rank = _unenforced.Count(u => u.Suspicion.Title.StartsWith($"{record}:", StringComparison.OrdinalIgnoreCase));
        var named = _records.FindIndex(r => IsSame(record, r));
        _unenforced.Add((ordinary, onlyOnce, weight, rank, named < 0 ? int.MaxValue : named, new Suspicion(
            $"{record}: nothing enforces that {rule}", $"{file.Trim()} {lines?.Trim()}".TrimEnd(), brokenBy.Trim(),
            $"The action is refused, or the stored data still follows the rule: {rule}. Otherwise, it is said, this goes wrong: {harm.Trim()}", code, Stored: true, Twice: onlyOnce, Record: record)));
    }

    [Description("Write down one other rule that must always hold for something this project stores, and the place that enforces it.")]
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
        [Description("True if the rule says that something may exist only once, such as one open order for a customer.")] bool onlyOnce = false,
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
            var (path, at) = PlaceOf(enforcedAt);
            if (await sources.ReadAsync(path, at, cancellationToken) is null)
            {
                return $"Rejected: there is no file '{path}' in the repository. Give the file and lines that enforce the rule, or leave EnforcedAt empty if nothing does.";
            }

            _known.Add(key);
            _rules.Add($"{record.Trim()}: {rule.Trim()} — {enforcedAt.Trim()}");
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
            return NoSuchFile(file);
        }

        // Shown once for a record: a rule the schema holds all the time was written down as held by nothing, and a tester
        // then spent its whole turn finding that out.
        if (_constraintsShown.Add(record.Trim()) && await sources.ConstraintsOnAsync(record, cancellationToken) is { Count: > 0 } constraints)
        {
            return $"Not recorded yet. The repository has these constraints on {record.Trim()}:\n{string.Join('\n', constraints)}\n"
                + "If one of them holds the rule, give it as EnforcedAt. If none does, send the same rule again.";
        }

        _known.Add(key);
        Unenforced(record.Trim(), rule.Trim(), file, lines, brokenBy, harm, code, ordinaryWork, onlyOnce);
        return "Recorded. A tester will try it." + StillOpen();
    }

    // The first place named, when several are: "src/Orders.cs 40-52; src/Import.cs 8".
    [GeneratedRegex(@"^\s*(?<file>[^;,()]*?)(?:[\s:#]+L?(?<lines>\d+(?:\s*-\s*L?\d+)?))?\s*(?:[;,(].*)?$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Place();

    // "CONSTRAINT UK_No UNIQUE (OrderId, No)", "CREATE UNIQUE INDEX UK_No ON dbo.Line ([OrderId] ASC)", "HasIndex(l => new { l.OrderId, l.No }).IsUnique()".
    [GeneratedRegex(@"\bunique\b[^(]*\((?<columns>[^)]*)\)|HasIndex\s*\(\s*\w+\s*=>\s*(?:new\s*\{)?(?<columns>[^)}]*)[)}].*IsUnique\(\s*(?:true\s*)?\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UniqueOver();

    [GeneratedRegex(@"\b(?:unique|primary\s+key)\b[^(;]*\((?<columns>[^)]*)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UniqueInSql();

    [GeneratedRegex(@"\bcreate\s+(?:or\s+(?:alter|replace)\s+)?trigger\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Trigger();

    [GeneratedRegex(@"^\d+: ", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex LineNumber();

    [GeneratedRegex(@"\)\s*where\b|HasFilter\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Filtered();

    // The column of "l.OrderId", "[OrderId]" and "OrderId ASC"; not the "l".
    [GeneratedRegex(@"\w+(?!\w*\.)", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}
