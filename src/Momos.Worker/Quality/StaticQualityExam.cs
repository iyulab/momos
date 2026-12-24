using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Momos.Worker.Execution;

namespace Momos.Worker.Quality;

/// <summary>Judges a checked-out repository axis by axis from the output of tools. No language model takes
/// part: the same commit gets the same verdicts.</summary>
public interface IStaticQualityExam
{
    Task<ExamResultsPayload> ExamineAsync(ExecutionSessionHandle session, CancellationToken cancellationToken);
}

/// <summary>Work that judges one or more axes. An axis it cannot judge says why; it never passes for that.</summary>
public interface IQualityCheck
{
    IReadOnlyList<string> Axes { get; }

    /// <summary>Hands over each axis as soon as it is judged, so that what stops the check later does not take
    /// it back.</summary>
    Task ExamineAsync(ExecutionSessionHandle session, Action<string, AxisOutcome> judged, CancellationToken cancellationToken);
}

/// <summary>A check of a single axis.</summary>
public interface IQualityAxis : IQualityCheck
{
    string Key { get; }

    Task<AxisOutcome> ExamineAsync(ExecutionSessionHandle session, CancellationToken cancellationToken);

    IReadOnlyList<string> IQualityCheck.Axes => [Key];

    async Task IQualityCheck.ExamineAsync(ExecutionSessionHandle session, Action<string, AxisOutcome> judged, CancellationToken cancellationToken) =>
        judged(Key, await ExamineAsync(session, cancellationToken));
}

public sealed class StaticQualityOptions
{
    public const string SectionName = "Momos:Worker:StaticQuality";

    /// <summary>The longest the whole exam may take. The axes not judged by then say so.</summary>
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>The longest the repository's own tests may take, within the whole.</summary>
    public TimeSpan MaxTestDuration { get; set; } = TimeSpan.FromMinutes(10);
}

public sealed record AxisOutcome(
    ExamVerdict Verdict,
    int Count,
    string? Reason,
    IReadOnlyList<ExamEvidencePayload> Evidence,
    IReadOnlyList<FollowUpPayload> FollowUps,
    IReadOnlyList<ExamMeasurementPayload> Measurements)
{
    public static AxisOutcome NotExamined(string reason) => new(ExamVerdict.NotExamined, 0, reason, [], [], []);
}

public sealed class StaticQualityExam(
    IExecutionRuntimeProvider runtime, IEnumerable<IQualityCheck> checks, IOptions<StaticQualityOptions> options, TimeProvider time, ILogger<StaticQualityExam> logger) : IStaticQualityExam
{
    public async Task<ExamResultsPayload> ExamineAsync(ExecutionSessionHandle session, CancellationToken cancellationToken)
    {
        var baseCommit = await CommitCheckout.HeadAsync(runtime, session, cancellationToken);
        using var timeout = new CancellationTokenSource(options.Value.MaxDuration, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var results = new List<ExamResultPayload>();
        var followUps = new List<FollowUpPayload>();
        var measurements = new List<ExamMeasurementPayload>();
        foreach (var check in checks)
        {
            var outcomes = new Dictionary<string, AxisOutcome>();
            var missing = await RunAsync(check, session, (axis, outcome) => outcomes[axis] = outcome, limit.Token, cancellationToken);
            foreach (var axis in check.Axes)
            {
                var outcome = outcomes.GetValueOrDefault(axis) ?? AxisOutcome.NotExamined(missing ?? "the check gave no verdict");
                logger.LogInformation("{Axis}: {Verdict} ({Count}) {Reason}", axis, outcome.Verdict, outcome.Count, outcome.Reason);
                results.Add(new ExamResultPayload(axis, outcome.Verdict, outcome.Count, outcome.Reason, outcome.Evidence));
                followUps.AddRange(outcome.FollowUps);
                measurements.AddRange(outcome.Measurements);
            }
        }

        // The Host takes a limited number. What is left out is said, not dropped in silence.
        var kept = followUps.OrderBy(f => f.Severity).Take(FollowUpPayload.Max).ToList();
        if (kept.Count < followUps.Count)
        {
            measurements.Add(new ExamMeasurementPayload("follow-ups-left-out", (followUps.Count - kept.Count).ToString(CultureInfo.InvariantCulture)));
        }

        return new ExamResultsPayload(baseCommit, results, kept, measurements);
    }

    /// <summary>Why the axes the check did not judge have no verdict; null when it ran to its end.</summary>
    private async Task<string?> RunAsync(IQualityCheck check, ExecutionSessionHandle session, Action<string, AxisOutcome> judged, CancellationToken limit, CancellationToken cancellationToken)
    {
        const string OutOfTime = "the time limit of the exam was reached";
        if (limit.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return OutOfTime;
        }

        try
        {
            await check.ExamineAsync(session, judged, limit);
            return null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // A check that breaks costs its own verdicts, not the others'.
            logger.LogWarning(ex, "{Axes} failed", string.Join(", ", check.Axes));
            return limit.IsCancellationRequested ? OutOfTime : $"the check failed ({ex.GetType().Name})";
        }
    }
}
