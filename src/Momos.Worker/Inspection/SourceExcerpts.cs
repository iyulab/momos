using System.Globalization;
using System.Text.RegularExpressions;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>Reads what one pass points the next one at, so that the next one starts with it instead of looking for it again.</summary>
public sealed partial class SourceExcerpts(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session)
{
    private static readonly string[] ScreenFiles = [".tsx", ".jsx", ".vue", ".svelte", ".astro", ".razor", ".cshtml", ".component.html", ".erb", ".blade.php"];

    /// <summary>Whether <paramref name="location"/>, a path that lines may follow, is the source of a screen.</summary>
    public static bool IsScreen(string location) => Array.Exists(ScreenFiles, e => $"{location} ".Contains(e + ' ', StringComparison.OrdinalIgnoreCase));

    private const int LinesAround = 15;
    private const int MaxLines = 120;
    private const int MaxChars = 6_000;
    private const int MaxConstraints = 12;

    // The columns come last, after the path and a name that often spells them out: cut short, a constraint no longer says what it is over.
    private const int MaxConstraint = 1000;
    private const int MaxTables = 80;
    private const int MaxViewFolders = 5;
    private const int MaxNames = 12;
    private const int MaxFilesSearched = 25;
    private const int MaxSaid = 6;
    private const int MaxSaidChars = 400;
    private const int LinesBelowAComment = 4;

    /// <summary>A file of the checked-out commit, the cited lines with some around them; null when there is no such file.</summary>
    public async Task<string?> ReadAsync(string file, string? lines, CancellationToken cancellationToken)
    {
        if (await ContentAsync("git", ["show", $"HEAD:{Relative(file)}"], cancellationToken) is not { } content)
        {
            return null;
        }

        var all = content.Split('\n');
        var (first, last) = Range(lines) is { } range && range.First <= all.Length ? range : (1, 1);
        var from = Math.Max(1, first - LinesAround);
        var to = Math.Min(Math.Min(all.Length, Math.Max(last, first) + LinesAround), from + MaxLines - 1);
        return Cap(string.Join('\n', all[(from - 1)..to].Select((l, i) => string.Create(CultureInfo.InvariantCulture, $"{from + i}: {l}"))));
    }

    /// <summary>Whether a file of the checked-out commit contains <paramref name="text"/>, whatever the spaces and line breaks.</summary>
    public async Task<bool> ContainsAsync(string file, string text, CancellationToken cancellationToken) =>
        Spaces().Replace(text, " ").Trim() is { Length: > 0 } sought
        && await ContentAsync("git", ["show", $"HEAD:{Relative(file)}"], cancellationToken) is { } content
        && Spaces().Replace(content, " ").Contains(sought, StringComparison.Ordinal);

    /// <summary>Whether <paramref name="name"/> stands as a word anywhere in the checked-out commit.</summary>
    public async Task<bool> NamesAsync(string name, CancellationToken cancellationToken) =>
        await ContentAsync("git", ["grep", "-l", "-i", "-I", "-w", "-F", "-e", name, "HEAD", "--"], cancellationToken) is { } found && !string.IsNullOrWhiteSpace(found);

    /// <summary>A file as it is in the sandbox now — one a tester wrote; null when there is none.</summary>
    public async Task<string?> ReadWrittenAsync(string file, CancellationToken cancellationToken, int maxChars = MaxChars) =>
        await ContentAsync("cat", ["--", Relative(file)], cancellationToken) is { } content ? Cap(content, maxChars) : null;

    /// <summary>Lines of the checked-out commit that make something unique or put a condition on it, and that name
    /// <paramref name="record"/> or stand in a file named after it. Empty when there are none.</summary>
    public async Task<IReadOnlyList<string>> ConstraintsOnAsync(string record, CancellationToken cancellationToken)
    {
        // "dbo.Order" and "Order (the order table)" are the Order record; what is not a name is not looked up.
        if (RecordName().Match(record) is not { Success: true } name)
        {
            return [];
        }

        var word = name.Groups["name"].Value;
        var found = await ContentAsync("git",
            ["grep", "-n", "-i", "-I", "-E", @"\bunique\b|IsUnique|HasIndex|UniqueConstraint|\bcheck[[:space:]]*\(|HasCheckConstraint", "HEAD", "--", ":!*.md", ":!*test*", ":!*Test*"], cancellationToken);
        var inFile = new Regex($@"^HEAD:(?:[^:]*/)?{Regex.Escape(word)}\.[^:/]+:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var inLine = new Regex($@"^HEAD:[^:]+:\d+:.*(?<![\p{{L}}\d]){Regex.Escape(word)}(?![\p{{L}}\d])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return [.. (found ?? "").Split('\n').Where(l => inFile.IsMatch(l) || inLine.IsMatch(l))
            .OrderByDescending(l => l.Contains("unique", StringComparison.OrdinalIgnoreCase))
            .Select(l => l["HEAD:".Length..].Trim()).Select(l => l.Length > MaxConstraint ? l[..MaxConstraint] : l).Take(MaxConstraints)];
    }

    /// <summary>The folders of the checked-out commit with SQL files that define views, procedures, functions or triggers and that
    /// are not among <paramref name="paths"/>, nor below one of them.</summary>
    public async Task<IReadOnlyList<string>> ViewFoldersOutsideAsync(IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var found = await ContentAsync("git",
            ["grep", "-l", "-i", "-I", "-E", @"^[[:space:]]*create[[:space:]]+(or[[:space:]]+(alter|replace)[[:space:]]+)?(view|proc|procedure|function|trigger)[[:space:]]", "HEAD", "--", "*.sql"], cancellationToken);
        var given = paths.Select(p => Relative(p).TrimEnd('/')).ToList();
        return [.. (found ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l["HEAD:".Length..].Trim())
            .Where(f => !given.Exists(p => p is "." || f.Equals(p, StringComparison.Ordinal) || f.StartsWith(p + '/', StringComparison.Ordinal)
                || p.EndsWith('/' + f, StringComparison.Ordinal) || IsBelowRooted(f, p)))
            .Select(f => f.LastIndexOf('/') is >= 0 and var end ? f[..end] : f).Distinct(StringComparer.Ordinal).Take(MaxViewFolders)];
    }

    // "/workspace/db/views" holds "db/views/Orders.sql": the root that the sandbox gives the checkout is not known here.
    private static bool IsBelowRooted(string file, string path)
    {
        for (var end = file.LastIndexOf('/'); path.StartsWith('/') && end > 0; end = file.LastIndexOf('/', end - 1))
        {
            if (path.EndsWith('/' + file[..end], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the checked-out commit holds the code of screens that open in a browser.</summary>
    public async Task<bool> HasScreensAsync(CancellationToken cancellationToken) =>
        !string.IsNullOrWhiteSpace(await ContentAsync("git",
            ["ls-files", "--", .. ScreenFiles.Select(e => "*" + e)], cancellationToken));

    /// <summary>The names of the tables the checked-out commit defines, in SQL or as sets of a data context.</summary>
    public async Task<IReadOnlyList<string>> TablesAsync(CancellationToken cancellationToken)
    {
        var found = await ContentAsync("git",
            ["grep", "-h", "-i", "-I", "-E", @"create[[:space:]]+table|\bDbSet<", "HEAD", "--", ":!*.md", ":!*test*", ":!*Test*"], cancellationToken);
        return [.. Table().Matches(found ?? "").Select(m => m.Groups["name"].Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTables)];
    }

    /// <summary>What comments, tests and documents of the checked-out commit say near the names that stand in <paramref name="text"/>:
    /// "file:line text", what names the most and the rarest of them first. Empty when there is nothing.</summary>
    public async Task<IReadOnlyList<string>> SaidAboutAsync(string text, CancellationToken cancellationToken)
    {
        var names = CodeName().Matches(text).Select(m => m.Value).Distinct(StringComparer.Ordinal).Take(MaxNames).ToList();
        if (names.Count == 0)
        {
            return [];
        }

        var found = await ContentAsync("git", ["grep", "-o", "-n", "-I", "-w", "-E", string.Join('|', names), "HEAD", "--"], cancellationToken);
        var places = (found ?? "").Split('\n').Select(l => l.Split(':', 4)).Where(p => p.Length == 4).Select(p => (File: p[1], Name: p[3].Trim())).ToList();
        var weight = places.GroupBy(p => p.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => 1 / Math.Sqrt(1 + g.Count()), StringComparer.Ordinal);
        var files = places.GroupBy(p => p.File, StringComparer.Ordinal)
            .OrderByDescending(g => g.Select(p => p.Name).Distinct(StringComparer.Ordinal).Sum(n => weight[n])).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(MaxFilesSearched).Select(g => g.Key);

        var said = new List<(double Weight, string Line)>();
        foreach (var file in files)
        {
            if (await ContentAsync("git", ["show", $"HEAD:{file}"], cancellationToken) is { } content)
            {
                said.AddRange(SaidIn(file, content.Split('\n'), weight));
            }
        }

        return [.. said.OrderByDescending(s => s.Weight).Take(MaxSaid).Select(s => s.Line)];
    }

    // A comment is about the code right under it, which often holds the name when the comment does not. A line of a document
    // stands for itself: one that names a single thing says little, and a long one names many by chance.
    private static IEnumerable<(double Weight, string Line)> SaidIn(string file, string[] lines, Dictionary<string, double> weight)
    {
        var document = file.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < lines.Length; i++)
        {
            var from = i;
            if (!document)
            {
                while (i < lines.Length && Comment().IsMatch(lines[i]))
                {
                    i++;
                }

                if (i == from)
                {
                    continue;
                }

                i--;
            }

            var words = Spaces().Replace(string.Join(' ', lines[from..(i + 1)]), " ").Trim();
            var around = document ? words : $"{words} {string.Join(' ', lines[(i + 1)..Math.Min(lines.Length, i + 1 + LinesBelowAComment)])}";
            var named = Word().Matches(around).Select(m => m.Value).Where(weight.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
            if (named.Count >= (document ? 2 : 1) && !Generated().IsMatch(words))
            {
                var at = words.Length <= MaxSaidChars ? 0 : named.Select(n => words.IndexOf(n, StringComparison.Ordinal)).Where(x => x >= 0).DefaultIfEmpty(0).Min();
                var shown = words.Length <= MaxSaidChars ? words : words.Substring(Math.Min(Math.Max(0, at - 60), words.Length - MaxSaidChars), MaxSaidChars);
                yield return (named.Sum(n => weight[n]) / (document ? 1 + (words.Length / 2000.0) : 1), string.Create(CultureInfo.InvariantCulture, $"{file}:{from + 1} {shown}"));
            }
        }
    }

    /// <summary>The columns of <paramref name="record"/> that hold a whole number and point to no other record, from the statement
    /// that creates its table, or from <paramref name="excerpt"/> when the commit has none.</summary>
    public async Task<IReadOnlyList<string>> WholeNumbersOfAsync(string record, string excerpt, CancellationToken cancellationToken)
    {
        var word = RecordName().Match(record).Groups["name"].Value;
        var found = await ContentAsync("git", ["grep", "-h", "-i", "-I", "-A", "80", "-E", $@"create[[:space:]]+table[^(]*\b{word}\b", "HEAD", "--", ":!*.md", ":!*test*", ":!*Test*"], cancellationToken) ?? "";
        var from = Table().Matches(found).FirstOrDefault(m => m.Groups["name"].Value.Equals(word, StringComparison.OrdinalIgnoreCase))?.Index;
        var definition = from is { } at ? found[at..] : excerpt;
        var end = from is null ? null : TableEnd().Match(definition) is { Success: true } last ? last : null;
        return [.. WholeNumber().Matches(end is null ? definition : definition[..end.Index]).Select(m => m.Groups["name"].Value)
            .Where(n => !n.EndsWith("id", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private async Task<string?> ContentAsync(string command, string[] args, CancellationToken cancellationToken)
    {
        var result = await runtime.ExecuteAsync(session, new ExecutionCommand(command, args), cancellationToken);
        return result.Success ? result.Output : null;
    }

    private static string Relative(string file) => file.Trim().StartsWith("./", StringComparison.Ordinal) ? file.Trim()[2..] : file.Trim();

    private static string Cap(string text, int max = MaxChars) => text.Length <= max ? text : text[..max] + "\n[cut here]";

    private static (int First, int Last)? Range(string? lines) =>
        lines is not null && LineRange().Match(lines) is { Success: true } m && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var first)
            ? (first, int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var last) ? last : first)
            : null;

    [GeneratedRegex(@"^\s*[\[""`]?(?:\w+[\]""`]?\.[\[""`]?)*(?<name>\w+)", RegexOptions.CultureInvariant)]
    private static partial Regex RecordName();

    [GeneratedRegex(@"create\s+table\s+(?:if\s+not\s+exists\s+)?(?:[\[""`]?\w+[\]""`]?\.)*[\[""`]?(?<name>\w+)|\bDbSet<(?:\w+\.)*(?<name>\w+)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Table();

    // "OrderLine", "order_line", the "Settled" of "Status.Settled" or of "'Settled'", the "Order" of "the Order table".
    [GeneratedRegex(@"\b[A-Z][a-z0-9]+(?:[A-Z][a-z0-9]+)+\b|\b[a-z][a-z0-9]*(?:_[a-z0-9]+)+\b|(?<=[a-z]\.)[A-Z][a-z]+\b|(?<=['""])[A-Z][a-z]+(?=['""])|\b[A-Z][a-z]+(?= (?:table|entity|record)\b)", RegexOptions.CultureInvariant)]
    private static partial Regex CodeName();

    [GeneratedRegex(@"^\s*(?://|--|#|\*|/\*|<!--|\{/\*)", RegexOptions.CultureInvariant)]
    private static partial Regex Comment();

    [GeneratedRegex(@"\w+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex("do not edit|auto-?generated", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Generated();

    // The line that closes the statement: ");", ")" or ") ON [PRIMARY]".
    [GeneratedRegex(@"^\s*\)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TableEnd();

    // "[Round] INT NOT NULL", "round integer", "public int Round { get; set; }", "round: number".
    [GeneratedRegex(@"[\[""`]?\b(?<name>\w+)\b[\]""`]?\s+\[?(?:tiny|small|medium|big)?int(?:eger|[248])?\b(?!\s*\??\s+\w+\s*[{;=])|\b(?:int|long|short)\??\s+(?<name>\w+)\s*[{;=]|\b(?<name>\w+)\??:\s*number\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WholeNumber();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"(\d+)(?:\s*-\s*L?(\d+))?")]
    private static partial Regex LineRange();
}
