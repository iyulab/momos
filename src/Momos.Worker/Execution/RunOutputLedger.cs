using System.Text.RegularExpressions;

namespace Momos.Worker.Execution;

/// <summary>Where a quote was found: the call whose output carries it.</summary>
public sealed record QuotedOutput(string Source, string Quote);

/// <summary>
/// What this run's commands and browser calls returned, kept to check the output a finding quotes.
/// It stays in memory for the length of the run and goes into no log, trace or report: the inspected
/// project's output can carry its secrets.
/// </summary>
/// <remarks>
/// A finding says that something happened when the project ran. A quote shows that only if a call that
/// ran something returned it, so three things do not count: output of a command that only reads, text
/// the repository already contains, and text the agent typed itself — a script that prints its own
/// verdict proves nothing about the project.
/// </remarks>
public sealed partial class RunOutputLedger(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session)
{
    private const int MinQuoteLength = 8;
    private const int MaxKeptChars = 1_000_000;
    private const int MaxSource = 2_000;

    private static readonly HashSet<string> Readers = new(StringComparer.Ordinal)
    {
        "awk", "basename", "cat", "cd", "cut", "diff", "dirname", "du", "echo", "egrep", "fgrep", "file", "find", "git", "grep", "head",
        "less", "ls", "more", "nl", "printf", "pwd", "rg", "sed", "sort", "stat", "tail", "tr", "tree", "true", "uniq", "wc", "which", "xargs",
    };

    private readonly List<Entry> _entries = [];
    private readonly List<string> _typed = [];

    private sealed record Entry(string Source, string Output, bool IsCommand, bool OnlyReads);

    public void AddCommand(string command, IReadOnlyList<string> args, string? output, string? error)
    {
        var line = args.Count == 0 ? command : $"{command} {string.Join(' ', args)}";
        _typed.Add(Normalize(line));
        _entries.Add(new Entry(Clip(line), Normalize(Keep($"{error}\n{output}")), IsCommand: true, OnlyReads(command, args)));
    }

    /// <summary>Records what a browser showed. A page's text may well be in the repository too; that it was on the screen is what counts.</summary>
    public void AddBrowserCall(string tool, string summary, string output) =>
        _entries.Add(new Entry(Clip($"{tool} {summary}".TrimEnd()), Normalize(Keep(output)), IsCommand: false, OnlyReads: false));

    /// <summary>The call that returned <paramref name="quote"/>, or why the quote does not support a finding.</summary>
    public async Task<(QuotedOutput? Found, string? Problem)> FindAsync(string quote, CancellationToken cancellationToken = default)
    {
        var parts = Parts(quote);
        if (parts.Sum(p => p.Sum(l => l.Length)) < MinQuoteLength)
        {
            return (null, "Output must quote what the command or the browser returned, copied exactly, and enough of it to recognize.");
        }

        var texts = parts.Select(p => string.Join(' ', p)).ToList();
        var matches = _entries.Where(e => texts.TrueForAll(t => e.Output.Contains(t, StringComparison.Ordinal))).ToList();
        if (matches.Count == 0)
        {
            return (null, "Output was not returned by any call of this run. Copy it exactly from one call's output, without your own words or changes; "
                + "use a line with only ... where you leave something out. If that output is no longer in front of you, run the command again and quote it.");
        }

        // The latest one: after a correction the same text may come from a better reproduction.
        var match = matches.FindLast(e => !e.OnlyReads);
        if (match is null)
        {
            return (null, "Output comes from a command that only reads files. Reading code shows what it says, not what happens: run the behavior — "
                + "a small test, a script, a request — and quote what that returned.");
        }

        var kept = string.Join("\n...\n", parts.Select(p => string.Join('\n', p)));
        if (!match.IsCommand)
        {
            return (new QuotedOutput(match.Source, kept), null);
        }

        foreach (var line in parts.SelectMany(p => p))
        {
            if (!_typed.Exists(t => t.Contains(line, StringComparison.Ordinal)) && !await IsInRepositoryAsync(line, cancellationToken))
            {
                return (new QuotedOutput(match.Source, kept), null);
            }
        }

        return (null, "Every line of Output is text from the repository or from your own command, so it does not show that anything happened. "
            + "Include the part that only running it could produce: the failed assertion with its values, the status code, the exception.");
    }

    private async Task<bool> IsInRepositoryAsync(string line, CancellationToken cancellationToken) =>
        (await runtime.ExecuteAsync(session, new ExecutionCommand("git", ["grep", "-F", "-q", "-e", line, "HEAD"]), cancellationToken)).Success;

    // The quote's lines in runs that must each appear unbroken. Lines momos itself adds to an output are
    // dropped, and so are a pasted prompt line and code fences: none of them is the command's output.
    private static List<List<string>> Parts(string quote)
    {
        var parts = new List<List<string>> { new() };
        foreach (var raw in quote.Split('\n'))
        {
            var line = Normalize(raw);
            if (line is "..." or "…" or "[...]" || line.StartsWith("[Output truncated:", StringComparison.Ordinal))
            {
                parts.Add([]);
            }
            else if (line.Length > 0 && line != "stdout:" && !line.StartsWith("```", StringComparison.Ordinal)
                && !line.StartsWith("$ ", StringComparison.Ordinal) && !line.StartsWith("[momos] ", StringComparison.Ordinal))
            {
                parts[^1].Add(FailurePrefix().Replace(line, string.Empty));
            }
        }

        parts.RemoveAll(p => p.Count == 0);
        return parts;
    }

    private static bool OnlyReads(string command, IReadOnlyList<string> args)
    {
        var program = Program(command);
        if (program is not ("sh" or "bash"))
        {
            return Readers.Contains(program);
        }

        var script = args.Count > 1 && args[0].StartsWith('-') && args[0].EndsWith('c') ? args[1] : null;
        return script is not null && Separators().Split(script)
            .Select(s => Assignments().Replace(s.Trim(), string.Empty).Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries))
            .Where(words => words.Length > 0)
            .All(words => Readers.Contains(Program(words[0])));
    }

    private static string Program(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string Normalize(string text) => Whitespace().Replace(text, " ").Trim();

    private static string Keep(string output) => output.Length <= MaxKeptChars ? output : output[^MaxKeptChars..];

    private static string Clip(string source) => source.Length <= MaxSource ? source : source[..MaxSource] + " …";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\|\||&&|[;|\n]")]
    private static partial Regex Separators();

    [GeneratedRegex(@"^(?:[A-Za-z_][A-Za-z0-9_]*=\S*\s+)+")]
    private static partial Regex Assignments();

    [GeneratedRegex(@"^Command failed after \d+ms: ")]
    private static partial Regex FailurePrefix();
}
