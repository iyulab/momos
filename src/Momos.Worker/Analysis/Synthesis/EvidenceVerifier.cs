using System.Globalization;
using System.Text.RegularExpressions;
using Momos.Worker.Execution;

namespace Momos.Worker.Analysis.Synthesis;

/// <summary>What was counted: matching lines of a file, or matching files below a folder ("" for the whole repository).</summary>
/// <param name="Lines">First and last matching line of a file.</param>
public sealed record MatchCount(string Path, bool IsFolder, int Count, string Lines)
{
    public bool Covers(string file) => IsFolder ? file.StartsWith(Path, StringComparison.Ordinal) : file == Path;
}

/// <summary>
/// Checks that evidence a language model cites exists at the analyzed commit. Everything is read
/// from git's object database — the agent can run commands that change the checkout, so a file in
/// the worktree proves nothing. No network is involved: a pull request or issue counts only when
/// its URL appears in the repository or in its history.
/// </summary>
public sealed partial class EvidenceVerifier(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session, string baseCommit)
{
    private readonly Dictionary<string, string?> _files = new(StringComparer.Ordinal);

    public async Task<(Verdict Verdict, EvidencePayload Normalized)> VerifyAsync(EvidencePayload evidence, CancellationToken cancellationToken) =>
        evidence.Kind switch
        {
            EvidenceKind.Code => await CodeAsync(evidence, cancellationToken),
            EvidenceKind.Commit => await CommitAsync(evidence, cancellationToken),
            EvidenceKind.PullRequest or EvidenceKind.Issue => (await LinkAsync(evidence.Url!, cancellationToken), evidence),
            _ => (Verdict.Accept, evidence),
        };

    /// <summary>
    /// How many lines of a file, or how many files below a folder, match a pattern at the analyzed commit; null when
    /// there is no such path. Throws <see cref="ArgumentException"/> for a pattern that cannot be used.
    /// </summary>
    public async Task<MatchCount?> CountAsync(string path, string pattern, CancellationToken cancellationToken)
    {
        // The pattern comes from a model and the text from the repository: no pattern may take longer than the text is long.
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
        }
        catch (NotSupportedException ex)
        {
            throw new ArgumentException(ex.Message, nameof(pattern), ex);
        }

        path = path.Trim().TrimEnd('/');
        if (IsOutside(path))
        {
            return null;
        }

        if (path is not ("" or ".") && await FileAsync(path, cancellationToken) is { } content)
        {
            var lines = content.Split('\n');
            var hits = Enumerable.Range(0, lines.Length).Where(i => regex.IsMatch(lines[i].TrimEnd('\r')) && (i < lines.Length - 1 || lines[i].Length > 0)).ToList();
            return new MatchCount(path, IsFolder: false, hits.Count, hits.Count == 0 ? "" : $"{hits[0] + 1}-{hits[^1] + 1}");
        }

        var folder = path is "" or "." ? "" : path + "/";
        var files = await GitAsync(["ls-tree", "-r", "-z", "--name-only", baseCommit, .. folder.Length == 0 ? Array.Empty<string>() : ["--", folder]], cancellationToken);
        var names = (files ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return names.Length == 0 ? null : new MatchCount(folder, IsFolder: true, names.Count(n => regex.IsMatch(n)), "");
    }

    private static bool IsOutside(string path) =>
        path.StartsWith('-') || path.StartsWith('/') || path.Contains('\0', StringComparison.Ordinal) || path.Replace('\\', '/').Split('/').Contains("..");

    private async Task<(Verdict, EvidencePayload)> CodeAsync(EvidencePayload e, CancellationToken cancellationToken)
    {
        var path = e.Path!;
        if (IsOutside(path))
        {
            return (NotFound($"'{path}' is not a path inside the repository.", "path outside the repository"), e);
        }

        var content = await FileAsync(path, cancellationToken);
        if (content is null)
        {
            return (NotFound($"'{path}' does not exist at the analyzed commit.", "no file at the analyzed commit"), e);
        }

        var searched = content;
        string? normalizedLines = null;
        if (!string.IsNullOrWhiteSpace(e.Lines))
        {
            var match = LineRange().Match(e.Lines.Trim());
            if (!match.Success)
            {
                return (NotFound($"Lines '{e.Lines}' is not a line number or a range like 12-20.", "unreadable line range"), e);
            }

            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            {
                return (NotFound($"Lines '{e.Lines}' is not a line number or a range like 12-20.", "unreadable line range"), e);
            }

            var end = start;
            if (match.Groups[2].Success && !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out end))
            {
                return (NotFound($"Lines '{e.Lines}' is not a line number or a range like 12-20.", "unreadable line range"), e);
            }

            var lines = content.Split('\n');
            var count = content.EndsWith('\n') ? lines.Length - 1 : lines.Length;
            if (start < 1 || end < start || end > count)
            {
                var real = LinesOf(content, e.Symbol!);
                var where = real.Count > 0 ? $" '{e.Symbol}' is in line {string.Join(", ", real)}." : "";
                return (NotFound($"Lines {start}-{end} are outside '{path}' ({count} lines).{where}", "line range outside the file"), e);
            }

            searched = string.Join('\n', lines[(start - 1)..end]);
            normalizedLines = start == end ? $"{start}" : $"{start}-{end}";
        }

        if (searched.Contains(e.Symbol!, StringComparison.Ordinal))
        {
            return (Verdict.Accept, e with { Lines = normalizedLines });
        }

        // Wrong lines around a right quote, or a quote that differs only in its spacing: the agent can fix
        // either without reading again, once it is told where the text is.
        var places = LinesOf(content, e.Symbol!);
        if (places.Count > 0)
        {
            return (NotFound($"'{e.Symbol}' does not appear in lines {normalizedLines} of '{path}', but in line {string.Join(", ", places)}: fix Lines.",
                "symbol outside the cited lines"), e);
        }

        return SpacedDifferently(content, e.Symbol!) is { } found
            ? (NotFound($"'{path}' has that text with other spacing, at line {found.Line}. Copy it exactly: '{found.Text}'.", "symbol spaced differently"), e)
            : (NotFound($"'{e.Symbol}' does not appear in '{path}'. Symbol must be text copied exactly from the file.", "symbol not in the file"), e);
    }

    /// <summary>The lines the text starts on, the first few when there are more.</summary>
    private static List<int> LinesOf(string content, string text)
    {
        var lines = new List<int>();
        for (var at = content.IndexOf(text, StringComparison.Ordinal); at >= 0 && lines.Count < 3; at = content.IndexOf(text, at + text.Length, StringComparison.Ordinal))
        {
            var line = LineAt(content, at);
            if (lines.Count == 0 || lines[^1] != line)
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    private static (int Line, string Text)? SpacedDifferently(string content, string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2)
        {
            return null;
        }

        var match = Regex.Match(content, string.Join(@"\s+", words.Select(Regex.Escape)), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return match.Success ? (LineAt(content, match.Index), match.Value) : null;
    }

    private static int LineAt(string content, int index) => content.AsSpan(0, index).Count('\n') + 1;

    private async Task<(Verdict, EvidencePayload)> CommitAsync(EvidencePayload e, CancellationToken cancellationToken)
    {
        if (!ShortSha().IsMatch(e.Sha!))
        {
            return (NotFound($"'{e.Sha}' is not a commit sha.", "not a commit sha"), e);
        }

        var full = (await GitAsync(["rev-parse", "--verify", "--quiet", $"{e.Sha}^{{commit}}"], cancellationToken))?.Trim();
        if (string.IsNullOrEmpty(full))
        {
            return (NotFound($"Commit {e.Sha} is not in the repository.", "commit not in the repository"), e);
        }

        return await GitAsync(["merge-base", "--is-ancestor", full, baseCommit], cancellationToken) is null
            ? (NotFound($"Commit {e.Sha} is not in the analyzed commit's history.", "commit not in the analyzed history"), e)
            : (Verdict.Accept, e with { Sha = full });
    }

    private async Task<Verdict> LinkAsync(string url, CancellationToken cancellationToken)
    {
        if (!url.StartsWith("https://", StringComparison.Ordinal))
        {
            return NotFound("A pull request or issue is cited by its https URL.", "url not https");
        }

        if (await GitAsync(["grep", "-F", "-q", "-e", url, baseCommit], cancellationToken) is not null)
        {
            return Verdict.Accept;
        }

        var log = await GitAsync(["log", "-F", $"--grep={url}", "--format=%H", "-n", "1", baseCommit], cancellationToken);
        return string.IsNullOrWhiteSpace(log)
            ? NotFound($"{url} appears neither in the repository nor in a commit message.", "url in neither the repository nor its history")
            : Verdict.Accept;
    }

    private async Task<string?> FileAsync(string path, CancellationToken cancellationToken)
    {
        if (!_files.TryGetValue(path, out var content))
        {
            // Only a file counts: "git show" on a directory succeeds too, printing the entry names,
            // and a symbol matched against those would be evidence that no file contains.
            var type = await GitAsync(["cat-file", "-t", $"{baseCommit}:{path}"], cancellationToken);
            content = type?.Trim() == "blob" ? await GitAsync(["show", $"{baseCommit}:{path}"], cancellationToken) : null;
            _files[path] = content;
        }

        return content;
    }

    /// <summary>The command's output, or null when git said no — a failed check is an answer, not an error.</summary>
    private async Task<string?> GitAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var result = await runtime.ExecuteAsync(session, new ExecutionCommand("git", args), cancellationToken);
        return result.Success ? result.Output ?? "" : null;
    }

    private static Verdict NotFound(string message, string cause) => Verdict.Reject(RejectionReason.EvidenceNotFound, message, cause);

    [GeneratedRegex(@"^L?(\d+)(?:-L?(\d+))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex LineRange();

    [GeneratedRegex(@"^[0-9a-fA-F]{7,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ShortSha();
}
