using System.Text.RegularExpressions;
using Momos.Host.Domain;

namespace Momos.Host.Contracts;

public sealed record ExamResultDto(string AxisKey, ExamVerdict Verdict, int Count, string? Reason, IReadOnlyList<ExamEvidence> Evidence);

public sealed record FollowUpDto(
    string AxisKey, string RuleId, FollowUpSeverity Severity, FollowUpGrade Grade, string? Statement,
    IReadOnlyList<FollowUpLocation> Locations, int LocationCount);

/// <summary>What an exam program that judges axes found: its completion contract, as the project model is
/// the design analysis's.</summary>
public sealed partial record SubmitExamResultsRequest(
    string BaseCommit,
    IReadOnlyList<ExamResultDto> Results,
    IReadOnlyList<FollowUpDto> FollowUps,
    IReadOnlyList<ExamMeasurement> Measurements)
{
    public const int MaxFollowUps = 200;
    public const int MaxLocations = 20;
    public const int MaxText = 2000;

    /// <summary>What is wrong with the submission for this program; empty when nothing is. The Host has no
    /// checkout, so that a location exists is the Worker's to check.</summary>
    public IReadOnlyList<string> Errors(string program)
    {
        var errors = new List<string>();
        if (!CommitId().IsMatch(BaseCommit))
        {
            errors.Add("baseCommit must be a full commit id.");
        }

        var axes = ExamAxis.Of(program);
        if (Results.Count == 0)
        {
            errors.Add("There must be a result for at least one axis.");
        }

        foreach (var axis in axes.Where(a => Results.Count(r => r.AxisKey == a) > 1))
        {
            errors.Add($"There is more than one result for '{axis}'.");
        }

        foreach (var r in Results)
        {
            if (!axes.Contains(r.AxisKey))
            {
                errors.Add($"'{r.AxisKey}' is not an axis of {program}.");
            }

            if (r.Verdict == ExamVerdict.NotExamined ? string.IsNullOrWhiteSpace(r.Reason) : r.Evidence.Count == 0)
            {
                errors.Add($"{r.AxisKey}: {(r.Verdict == ExamVerdict.NotExamined ? "an axis that was not examined needs a reason." : "a verdict needs evidence.")}");
            }

            if (r.Verdict == ExamVerdict.Normal && r.Reason is not null)
            {
                errors.Add($"{r.AxisKey}: an axis with something left unread is not normal.");
            }

            if (r.Verdict is ExamVerdict.Watch or ExamVerdict.Abnormal ? r.Count < 1 : r.Count != 0)
            {
                errors.Add($"{r.AxisKey}: count {r.Count} does not go with the verdict {r.Verdict}.");
            }

            if (TooLong(r.Reason) || r.Evidence.Count > MaxLocations || r.Evidence.Any(e => TooLong(e.Command) || TooLong(e.Excerpt)))
            {
                errors.Add($"{r.AxisKey}: the reason, a command or an excerpt is longer than {MaxText} characters, or there are more than {MaxLocations} excerpts.");
            }
        }

        if (FollowUps.Count > MaxFollowUps)
        {
            errors.Add($"At most {MaxFollowUps} follow-ups are taken.");
        }

        foreach (var duplicate in FollowUps.GroupBy(f => (f.AxisKey, f.RuleId)).Where(g => g.Count() > 1))
        {
            errors.Add($"{duplicate.Key.AxisKey}/{duplicate.Key.RuleId}: one rule is one follow-up, with every place it applies to.");
        }

        foreach (var f in FollowUps)
        {
            var name = $"{f.AxisKey}/{f.RuleId}";
            if (!RuleName().IsMatch(f.RuleId))
            {
                errors.Add($"{f.AxisKey}: a rule id is 1 to 100 letters, digits and . _ - characters.");
            }

            if (!Results.Any(r => r.AxisKey == f.AxisKey && r.Verdict is ExamVerdict.Watch or ExamVerdict.Abnormal))
            {
                errors.Add($"{name}: its axis was not found wanting.");
            }

            if (f.Locations.Count is 0 or > MaxLocations || f.LocationCount < f.Locations.Count)
            {
                errors.Add($"{name}: needs 1 to {MaxLocations} locations, and a count that covers them.");
            }

            if (TooLong(f.Statement) || f.Locations.Any(l => !IsInRepository(l.Path) || TooLong(l.Note) || l.StartLine < 1 || l.EndLine < l.StartLine))
            {
                errors.Add($"{name}: a location must be a path inside the repository with a sound line range, and texts at most {MaxText} characters.");
            }
        }

        if (Measurements.Count > 100 || Measurements.Any(m => string.IsNullOrWhiteSpace(m.Name) || TooLong(m.Name) || TooLong(m.Value)))
        {
            errors.Add($"At most 100 measurements, each with a name, and texts at most {MaxText} characters.");
        }

        return errors;
    }

    /// <summary>The same submission with every axis of the program in it. A Worker older than an axis does not know
    /// it, and the report says so instead of leaving the axis out.</summary>
    public SubmitExamResultsRequest WithEveryAxis(string program) => this with
    {
        Results = [.. Results, .. ExamAxis.Of(program).Where(a => Results.All(r => r.AxisKey != a))
            .Select(a => new ExamResultDto(a, ExamVerdict.NotExamined, 0, "the Worker does not know this axis", []))],
    };

    private static bool TooLong(string? text) => text is { Length: > MaxText };

    private static bool IsInRepository(string path) =>
        path.Length is > 0 and <= MaxText && !path.StartsWith('/') && !path.Contains('\\') && !path.Any(char.IsControl)
        && !path.Split('/').Any(part => part is "" or "." or "..");

    [GeneratedRegex("^(?:[0-9a-f]{40}|[0-9a-f]{64})$")]
    internal static partial Regex CommitId();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RuleName();
}

/// <summary>The commit a Worker has checked out, and in the answer the one the request must read.</summary>
public sealed record RequestCommit(string Commit);
