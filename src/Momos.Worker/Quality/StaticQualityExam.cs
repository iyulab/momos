using Microsoft.Extensions.Logging;
using Momos.Worker.Execution;

namespace Momos.Worker.Quality;

/// <summary>Judges a checked-out repository axis by axis from the output of tools. No language model takes
/// part: the same commit gets the same verdicts.</summary>
public interface IStaticQualityExam
{
    Task<ExamResultsPayload> ExamineAsync(ExecutionSessionHandle session, CancellationToken cancellationToken);
}

/// <summary>One thing the exam judges. An axis it cannot judge says why; it never passes for that.</summary>
public interface IQualityAxis
{
    string Key { get; }

    Task<AxisOutcome> ExamineAsync(ExecutionSessionHandle session, CancellationToken cancellationToken);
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

public sealed class StaticQualityExam(IExecutionRuntimeProvider runtime, IEnumerable<IQualityAxis> axes, ILogger<StaticQualityExam> logger) : IStaticQualityExam
{
    public async Task<ExamResultsPayload> ExamineAsync(ExecutionSessionHandle session, CancellationToken cancellationToken)
    {
        var baseCommit = await CommitCheckout.HeadAsync(runtime, session, cancellationToken);
        var results = new List<ExamResultPayload>();
        var followUps = new List<FollowUpPayload>();
        var measurements = new List<ExamMeasurementPayload>();
        foreach (var axis in axes)
        {
            var outcome = await ExamineAsync(axis, session, cancellationToken);
            logger.LogInformation("{Axis}: {Verdict} ({Count}) {Reason}", axis.Key, outcome.Verdict, outcome.Count, outcome.Reason);
            results.Add(new ExamResultPayload(axis.Key, outcome.Verdict, outcome.Count, outcome.Reason, outcome.Evidence));
            followUps.AddRange(outcome.FollowUps);
            measurements.AddRange(outcome.Measurements);
        }

        // The Host takes a limited number. What is left out is said, not dropped in silence.
        var kept = followUps.OrderBy(f => f.Severity).Take(FollowUpPayload.Max).ToList();
        if (kept.Count < followUps.Count)
        {
            measurements.Add(new ExamMeasurementPayload("follow-ups-left-out", (followUps.Count - kept.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        return new ExamResultsPayload(baseCommit, results, kept, measurements);
    }

    private async Task<AxisOutcome> ExamineAsync(IQualityAxis axis, ExecutionSessionHandle session, CancellationToken cancellationToken)
    {
        try
        {
            return await axis.ExamineAsync(session, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // One axis that breaks costs its own verdict, not the others'.
            logger.LogWarning(ex, "{Axis} failed", axis.Key);
            return AxisOutcome.NotExamined($"the check failed ({ex.GetType().Name})");
        }
    }
}
