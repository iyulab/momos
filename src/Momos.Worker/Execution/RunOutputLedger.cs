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

    private readonly List<Entry> _entries = [];
    private readonly List<string> _typed = [];

    private sealed record Entry(string Source, string Output, bool IsCommand, bool OnlyReads, bool IsScript = false)
    {
        public string Bare { get; } = Bare(Output);
    }

    /// <summary>Calls so far that may have run the project: commands other than reading, writing files and building, and browser calls.</summary>
    public int Runs { get; private set; }

    /// <summary>Calls of the browser so far.</summary>
    public int BrowserCalls { get; private set; }

    /// <summary>Fields filled in on a page so far, those of a sign-in left out.</summary>
    public int Entered { get; private set; }

    /// <summary>The same, and what was clicked.</summary>
    public int Acted { get; private set; }

    /// <summary>Of <see cref="Acted"/>, in a window as narrow as a phone.</summary>
    public int ActedNarrow { get; private set; }

    private const int Phone = 480;
    private bool _isNarrow;
    private bool _isSigningIn;
    private (int Entered, int Acted, int Narrow) _beforePage;

    /// <summary>Begins to count for the next tester, in a wide window again: its sign-in must not take back what the one before entered.</summary>
    public void BeginTester()
    {
        _isNarrow = false;
        BeginPage();
    }

    private void BeginPage()
    {
        _isSigningIn = false;
        _beforePage = (Entered, Acted, ActedNarrow);
    }

    /// <summary>Counts what a browser call did as a user.</summary>
    /// <param name="width">The window's new width, when the call set one.</param>
    /// <param name="password">Whether it filled in a password: then what was entered on that page so far was a sign-in.</param>
    public void AddAction(string tool, int? width = null, bool password = false)
    {
        _isNarrow = width is { } pixels ? pixels <= Phone : _isNarrow;
        if (tool == "browser_navigate")
        {
            BeginPage();
            return;
        }

        var enters = tool is "browser_type" or "browser_fill_form" or "browser_select_option";
        if (password && enters)
        {
            _isSigningIn = true;
            (Entered, Acted, ActedNarrow) = _beforePage;
        }
        else if (enters || tool is "browser_click" or "browser_press_key" or "browser_drag")
        {
            if (_isSigningIn && !enters)
            {
                BeginPage();
                return;
            }

            Entered += enters ? 1 : 0;
            Acted++;
            ActedNarrow += _isNarrow ? 1 : 0;
        }
    }

    /// <summary>How many outputs there are, to look later at only those that came after.</summary>
    public int Count => _entries.Count;

    /// <summary>Commands that only read since the last one that did anything else.</summary>
    public int ReadsInARow { get; private set; }

    public void AddCommand(string command, IReadOnlyList<string> args, string? output, string? error)
    {
        var line = args.Count == 0 ? command : $"{command} {string.Join(' ', args)}";
        _typed.Add(Normalize(line));
        var kind = CommandKinds.Of(command, args);
        Runs += kind == CommandKind.Runs ? 1 : 0;
        ReadsInARow = kind == CommandKind.Reads ? ReadsInARow + 1 : 0;
        _entries.Add(new Entry(Clip(line), Normalize(Keep($"{error}\n{output}")), IsCommand: true, kind <= CommandKind.Writes));
    }

    /// <summary>The commands so far with what each returned, the latest first.</summary>
    public IEnumerable<(string Line, string Output)> Commands => _entries.Where(e => e.IsCommand).Reverse().Select(e => (e.Source, e.Output));

    /// <summary>Whether the agent's own commands and browser scripts contain <paramref name="text"/>, such as a call in the test it wrote.</summary>
    public bool Typed(string text) => Unescaped(Normalize(text)) is { Length: > 0 } sought && _typed.Exists(t => Unescaped(t).Contains(sought, StringComparison.Ordinal));

    /// <summary>Whether a page in the browser sent a request that writes to <paramref name="address"/>, as the browser's own list of requests tells.</summary>
    public bool Sent(string address) => address.StartsWith('/') && _entries.Exists(e => !e.IsCommand && e.Source.StartsWith("browser_network_request", StringComparison.Ordinal)
        && WritingRequest().Matches(e.Output).Any(m => m.Groups[1].Value.Contains(address, StringComparison.Ordinal)));

    /// <summary>The addresses that pages sent a writing request to, as far as the browser's list of requests was asked for.</summary>
    public IReadOnlyList<string> SentTo => [.. _entries.Where(e => !e.IsCommand && e.Source.StartsWith("browser_network_request", StringComparison.Ordinal))
        .SelectMany(e => WritingRequest().Matches(e.Output)).Select(m => Origin().Replace(m.Groups[1].Value, string.Empty)).Distinct(StringComparer.Ordinal)];

    /// <summary>Whether any call that did more than read files returned <paramref name="text"/>.</summary>
    public bool Returned(string text) => _entries.Exists(e => !e.OnlyReads && e.Output.Contains(text, StringComparison.Ordinal));

    // A "$" in an address is written "\$" inside a quoted shell string.
    private static string Unescaped(string text) => text.Replace("\\", string.Empty, StringComparison.Ordinal);

    [GeneratedRegex(@"\[(?:POST|PUT|PATCH)\]\s+(\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex WritingRequest();

    /// <summary>Records what a browser showed. A page's text may well be in the repository too; that it was on the screen is what counts.</summary>
    /// <param name="script">What the agent ran in the page, if it did: what it sends counts as sent like a test's, and what it says itself is no evidence.</param>
    public void AddBrowserCall(string tool, string summary, string output, string? script = null)
    {
        if (script is not null)
        {
            _typed.Add(Normalize(script));

            // The browser repeats the script below what it returned.
            output = output.Split("### Ran Playwright code")[0];
        }

        Runs++;
        BrowserCalls++;
        ReadsInARow = 0;
        _entries.Add(new Entry(Clip($"{tool} {summary}".TrimEnd()), Normalize(Keep(output)), IsCommand: false, OnlyReads: false, IsScript: script is not null));
    }

    /// <summary>The call that returned <paramref name="quote"/>, or why the quote does not support a finding.</summary>
    public async Task<(QuotedOutput? Found, string? Problem)> FindAsync(string quote, CancellationToken cancellationToken = default, int since = 0)
    {
        var parts = Parts(quote);
        if (parts.Sum(p => p.Sum(l => l.Length)) < MinQuoteLength)
        {
            return (null, "Output must quote what the command or the browser returned, copied exactly, and enough of it to recognize.");
        }

        var texts = parts.Select(p => Bare(string.Concat(p))).ToList();
        var matches = _entries.Skip(since).Where(e => texts.TrueForAll(t => e.Bare.Contains(t, StringComparison.Ordinal))).ToList();
        if (matches.Count == 0)
        {
            if (AcrossBrowserCalls(parts, texts, since) is { } across)
            {
                return (across, null);
            }

            // Every line stands there and in this order, only where something was left out is not marked: then it is marked here.
            foreach (var entry in _entries.Skip(since).Where(e => !e.OnlyReads).Reverse())
            {
                if (WithGapsMarked(parts, entry.Bare) is { } marked)
                {
                    (parts, matches) = (marked, [entry]);
                    break;
                }
            }
        }

        if (matches.Count == 0)
        {
            return (null, "Output was not returned by any call of this run. Copy it exactly from one call's output, without your own words or changes; "
                + "use a line with only ... where you leave something out, and between what different browser calls returned. If that output is no longer in front of you, make the call again and quote it."
                + Missing(parts, since));
        }

        // The latest one: after a correction the same text may come from a better reproduction.
        var match = matches.FindLast(e => !e.OnlyReads);
        if (match is null)
        {
            return (null, "Output comes from a command that only reads files. Reading code shows what it says, not what happens: run the behavior — "
                + "a small test, a script, a request — and quote what that returned.");
        }

        var kept = string.Join("\n...\n", parts.Select(p => string.Join('\n', p)));
        if (!match.IsCommand && !match.IsScript)
        {
            return (new QuotedOutput(match.Source, kept), null);
        }

        foreach (var line in parts.SelectMany(p => p))
        {
            var bare = Bare(line);
            if (!_typed.Exists(t => Bare(t).Contains(bare, StringComparison.Ordinal)) && (match.IsScript || !await IsInRepositoryAsync(line, match.Output, cancellationToken)))
            {
                return (new QuotedOutput(match.Source, kept), null);
            }
        }

        return (null, "Every line of Output is text from the repository or from your own command, so it does not show that anything happened. "
            + "Include the part that only running it could produce: the failed assertion with its values, the status code, the exception.");
    }

    /// <summary>What a user sees go wrong is often spread over calls: the page in one, the request behind it in another.
    /// Each part must then stand in a browser call of its own, and is shown under that call.</summary>
    private QuotedOutput? AcrossBrowserCalls(List<List<string>> parts, List<string> texts, int since)
    {
        var sources = texts.ConvertAll(t => _entries.Skip(since).LastOrDefault(e => !e.IsCommand && e.Bare.Contains(t, StringComparison.Ordinal))?.Source);
        if (sources.Contains(null))
        {
            return null;
        }

        var quote = string.Join('\n', parts[0]);
        for (var i = 1; i < parts.Count; i++)
        {
            quote += (sources[i] == sources[i - 1] ? "\n...\n" : $"\n\n$ {sources[i]}\n") + string.Join('\n', parts[i]);
        }

        return new QuotedOutput(sources[0]!, quote);
    }

    // The quote's parts, split where the output has something between two of its lines; null if a line is missing or out of order.
    private static List<List<string>>? WithGapsMarked(List<List<string>> parts, string output)
    {
        var marked = new List<List<string>>();
        var end = 0;
        foreach (var part in parts)
        {
            for (var i = 0; i < part.Count; i++)
            {
                var line = Bare(part[i]);
                var at = output.IndexOf(line, end, StringComparison.Ordinal);
                if (at < 0)
                {
                    return null;
                }

                if (i == 0 || at != end)
                {
                    marked.Add([]);
                }

                marked[^1].Add(part[i]);
                end = at + line.Length;
            }
        }

        return marked;
    }

    // Told only that the quote is not there, a tester changed what was right and offered the wrong line again, seven times.
    // On a line of its own: it goes to the agent and into no log.
    private string Missing(List<List<string>> parts, int since)
    {
        var lines = parts.SelectMany(p => p).ToList();
        var nearest = _entries.Skip(since).Where(e => !e.OnlyReads).Select(e => (e.Source, Absent: lines.FindAll(l => !e.Bare.Contains(Bare(l), StringComparison.Ordinal))))
            .Reverse().OrderBy(e => e.Absent.Count).FirstOrDefault();
        return nearest.Absent switch
        {
            null => string.Empty,
            [] => $"\nEach line of it was returned by `{nearest.Source}`, but not in this order.",
            var absent when absent.Count == lines.Count => "\nNone of its lines was returned by any call.",
            var absent => $"\n`{nearest.Source}` returned all of it but this: {string.Join(" | ", absent.Take(3))}",
        };
    }

    private async Task<bool> IsInRepositoryAsync(string line, string output, CancellationToken cancellationToken)
    {
        // Quoted with other blanks or escapes than it was printed with, it would not be found as it stands.
        string[] how = output.Contains(line, StringComparison.Ordinal) ? ["-F", "-q", "-e", line]
            : ["-E", "-q", "-e", string.Join(@"[[:space:]\\]*", Bare(line).Take(200).Select(c => char.IsLetterOrDigit(c) ? $"{c}" : $"[{c}]")).Replace("[^]", @"\^", StringComparison.Ordinal)];
        return (await runtime.ExecuteAsync(session, new ExecutionCommand("git", ["grep", .. how, "HEAD"]), cancellationToken)).Success;
    }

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

    // Without blanks, line ends and escapes. JSON that a script in the page returns as text comes back as "{\"id\":1}", and is
    // quoted as {"id": 1}: the same output, which was refused as one that no call returned.
    private static string Bare(string text) => BlankOrEscape().Replace(text, string.Empty);

    private static string Normalize(string text) => Whitespace().Replace(text, " ").Trim();

    private static string Keep(string output) => output.Length <= MaxKeptChars ? output : output[^MaxKeptChars..];

    private static string Clip(string source) => source.Length <= MaxSource ? source : source[..MaxSource] + " …";

    [GeneratedRegex(@"\\[nrt]|\s+|\\")]
    private static partial Regex BlankOrEscape();

    [GeneratedRegex(@"^https?://[^/]+", RegexOptions.CultureInvariant)]
    private static partial Regex Origin();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^Command failed after \d+ms: ")]
    private static partial Regex FailurePrefix();
}
