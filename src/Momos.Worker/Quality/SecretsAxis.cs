using System.Globalization;
using System.Text.Json;
using Momos.Worker.Execution;

namespace Momos.Worker.Quality;

/// <summary>
/// Text that looks like a credential in the checked-out files, found by gitleaks. The scanner is fetched into
/// the sandbox at a fixed version and run only when its checksum is the one written here. It is told to
/// redact, and of its report only the rule and the place are read: a value never leaves the sandbox.
/// </summary>
/// <remarks>A pattern cannot tell a live credential from an example, and in practice most matches are test
/// data, so a match is something to look at and never a defect by itself. Exceptions the repository declares
/// (<c>.gitleaks.toml</c>, <c>.gitleaksignore</c>, <c>gitleaks:allow</c>) are honoured.</remarks>
public sealed class SecretsAxis(IExecutionRuntimeProvider runtime) : IQualityAxis
{
    private const string Version = "8.30.1";
    private const string Directory = "/tmp/momos-quality";
    private const string ReportFile = $"{Directory}/secrets.json";
    private const int MaxReportBytes = 4_000_000;

    // Both architectures a sandbox runs on; the checksums are those of the release's own list.
    private const string Fetch = $"""
        set -e
        case "$(uname -m)" in
          x86_64) arch=x64; sum=551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb;;
          aarch64) arch=arm64; sum=e4a487ee7ccd7d3a7f7ec08657610aa3606637dab924210b3aee62570fb4b080;;
          *) echo "no scanner for $(uname -m)" >&2; exit 1;;
        esac
        mkdir -p {Directory}
        cd {Directory}
        curl -fsSL --retry 2 --max-time 120 -o scanner.tar.gz "https://github.com/gitleaks/gitleaks/releases/download/v{Version}/gitleaks_{Version}_linux_$arch.tar.gz"
        echo "$sum  scanner.tar.gz" | sha256sum -c - >/dev/null
        tar -xzf scanner.tar.gz gitleaks
        """;

    private static readonly string[] Scan =
    [
        "dir", ".", "--no-banner", "--log-level", "error", "--redact=100", "--timeout", "300",
        "--exit-code", "0", "--report-format", "json", "--report-path", ReportFile,
    ];

    public string Key => "repository.secrets";

    public async Task<AxisOutcome> ExamineAsync(ExecutionSessionHandle session, CancellationToken cancellationToken)
    {
        if (!(await runtime.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", Fetch]), cancellationToken)).Success)
        {
            return AxisOutcome.NotExamined("the scanner could not be fetched into the sandbox");
        }

        if (!(await runtime.ExecuteAsync(session, new ExecutionCommand($"{Directory}/gitleaks", Scan), cancellationToken)).Success)
        {
            return AxisOutcome.NotExamined("the scanner did not finish");
        }

        var report = await runtime.ExecuteAsync(
            session, new ExecutionCommand("head", ["-c", MaxReportBytes.ToString(CultureInfo.InvariantCulture), ReportFile]), cancellationToken);
        if (!report.Success || Parse(report.Output) is not { } matches)
        {
            return AxisOutcome.NotExamined("the scanner's answer could not be read");
        }

        var byRule = matches.GroupBy(m => m.Rule, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        // Count first: "generic-api-key: 2" reads as a secret to the Host, which would redact the count.
        var excerpt = byRule.Count == 0 ? "no matches" : string.Join('\n', byRule.Take(50).Select(g => $"{g.Count()} {g.Key}"));
        return new AxisOutcome(
            matches.Count == 0 ? ExamVerdict.Normal : ExamVerdict.Watch,
            matches.Count,
            null,
            [new ExamEvidencePayload($"gitleaks {string.Join(' ', Scan)}", excerpt)],
            [.. byRule.SelectMany(FollowUp)],
            [new ExamMeasurementPayload("gitleaks-version", Version)]);
    }

    private IEnumerable<FollowUpPayload> FollowUp(IGrouping<string, Match> rule)
    {
        var shown = Locations.Shown(rule.OrderBy(m => m.Path, StringComparer.Ordinal).ThenBy(m => m.StartLine)
            .Select(m => new FollowUpLocationPayload(m.Path, m.StartLine, m.EndLine)));
        if (shown.Count > 0)
        {
            yield return new FollowUpPayload(
                Key, rule.Key, FollowUpSeverity.Major, FollowUpGrade.Observed, rule.Select(m => m.Description).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d)), shown, rule.Count());
        }
    }

    private sealed record Match(string Rule, string? Description, string Path, int? StartLine, int? EndLine);

    /// <summary>Null when the text is not a whole report, which a report cut at the limit is not.</summary>
    private static List<Match>? Parse(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(json ?? "");
            return document.RootElement.ValueKind != JsonValueKind.Array ? null : [.. document.RootElement.EnumerateArray().Select(Read)];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    // The value itself (Secret, Match) is redacted by the scanner and not read here either.
    private static Match Read(JsonElement match)
    {
        var start = match.GetProperty("StartLine").GetInt32();
        var end = match.GetProperty("EndLine").GetInt32();
        var description = match.GetProperty("Description").GetString();
        return new Match(
            RuleName(match.GetProperty("RuleID").GetString()),
            description is { Length: > 500 } ? description[..500] : description,
            match.GetProperty("File").GetString() ?? "",
            start > 0 ? start : null,
            start > 0 && end >= start ? end : null);
    }

    // A repository may bring rules of its own, named as it likes.
    private static string RuleName(string? id)
    {
        var name = new string([.. (id ?? "").Take(100).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-')]);
        return name.Length == 0 ? "unnamed" : name;
    }
}
