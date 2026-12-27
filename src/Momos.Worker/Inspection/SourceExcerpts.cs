using System.Globalization;
using System.Text.RegularExpressions;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>Reads what one pass points the next one at, so that the next one starts with it instead of looking for it again.</summary>
public sealed partial class SourceExcerpts(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session)
{
    private const int LinesAround = 15;
    private const int MaxLines = 120;
    private const int MaxChars = 6_000;
    private const int MaxConstraints = 12;
    private const int MaxTables = 80;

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
            .Select(l => l["HEAD:".Length..].Trim()).Select(l => l.Length > 200 ? l[..200] : l).Take(MaxConstraints)];
    }

    /// <summary>Whether the checked-out commit holds the code of screens that open in a browser.</summary>
    public async Task<bool> HasScreensAsync(CancellationToken cancellationToken) =>
        !string.IsNullOrWhiteSpace(await ContentAsync("git",
            ["ls-files", "--", "*.tsx", "*.jsx", "*.vue", "*.svelte", "*.astro", "*.razor", "*.cshtml", "*.component.html", "*.erb", "*.blade.php"], cancellationToken));

    /// <summary>The names of the tables the checked-out commit defines, in SQL or as sets of a data context.</summary>
    public async Task<IReadOnlyList<string>> TablesAsync(CancellationToken cancellationToken)
    {
        var found = await ContentAsync("git",
            ["grep", "-h", "-i", "-I", "-E", @"create[[:space:]]+table|\bDbSet<", "HEAD", "--", ":!*.md", ":!*test*", ":!*Test*"], cancellationToken);
        return [.. Table().Matches(found ?? "").Select(m => m.Groups["name"].Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTables)];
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
