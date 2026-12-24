using Microsoft.EntityFrameworkCore;
using Momos.Host.Contracts;
using Momos.Host.Data;

namespace Momos.Host.Domain;

/// <summary>Advances a checkup when the request behind one of its exams ends. Requests that no
/// exam run owns are ignored. Changes are only tracked here; the caller's SaveChangesAsync
/// persists them together with the request's own status change. Call it inside a transaction: the
/// checkup is locked until that ends, so of two exams ending together the later one sees that the
/// other has ended and completes the checkup.</summary>
public static class CheckupProgress
{
    private const int MaxReason = 500;

    /// <summary>A design analysis that had to cut a manual chapter (or the outline or synthesis)
    /// is partial, with the recorded reasons; otherwise it is complete.</summary>
    public static ExamRunStatus DesignAnalysisOutcome(ProjectModel model, out string? reason)
    {
        var cut = (model.Coverage?.NotAnalyzed ?? [])
            .Where(g => g.Area.StartsWith("manual-", StringComparison.Ordinal))
            .Select(g => g.Reason)
            .ToList();
        reason = cut.Count == 0 ? null : Truncate(string.Join("; ", cut));
        return cut.Count == 0 ? ExamRunStatus.Completed : ExamRunStatus.Partial;
    }

    public static async Task OnModelSubmittedAsync(MomosDbContext db, InspectionRequest request, ProjectModel model, TimeProvider time, CancellationToken ct)
    {
        if (await ExamOfAsync(db, request.Id, ct) is not { } exam)
        {
            return;
        }

        exam.Status = DesignAnalysisOutcome(model, out var reason);
        exam.Reason = reason;
        exam.ProjectModelId = model.Id;
        var checkup = await LockedCheckupAsync(db, exam.CheckupId, ct);
        checkup.BaseCommit ??= model.BaseCommit;
        checkup.ModelVersion = model.ModelVersion;
        Advance(checkup, time);
    }

    /// <summary>What axes were not read in full, and why. What stopped several of them is said once.</summary>
    public static string? AxesLeftOpen(IEnumerable<ExamResultDto> results)
    {
        var said = results.Where(r => r.Reason is not null).GroupBy(r => r.Reason).Select(g => $"{string.Join(", ", g.Select(r => r.AxisKey))}: {g.Key}").ToList();
        return said.Count == 0 ? null : Truncate(string.Join("; ", said));
    }

    /// <summary>Records what an exam that judges axes found. An axis it could not examine leaves the exam
    /// partial; when it examined none, it did not run.</summary>
    public static async Task OnExamSubmittedAsync(MomosDbContext db, ExamRun exam, SubmitExamResultsRequest submitted, TimeProvider time, CancellationToken ct)
    {
        var skipped = submitted.Results.Where(r => r.Reason is not null).ToList();
        exam.Status = skipped.Count == 0 ? ExamRunStatus.Completed
            : submitted.Results.Any(r => r.Verdict != ExamVerdict.NotExamined) ? ExamRunStatus.Partial : ExamRunStatus.NotRun;
        exam.Reason = AxesLeftOpen(skipped);
        exam.Measurements = [.. submitted.Measurements];

        // Added to the sets, not to the exam's lists: their keys are already set, and an entity found
        // through a tracked parent with its key set is taken for an existing row.
        db.AddRange(submitted.Results.Select(r => new ExamResult
        {
            ExamRunId = exam.Id,
            AxisKey = r.AxisKey,
            Verdict = r.Verdict,
            Count = r.Count,
            Reason = r.Reason,
            Evidence = [.. r.Evidence],
        }));
        db.AddRange(submitted.FollowUps.Select(f => new FollowUp
        {
            ExamRunId = exam.Id,
            Key = FollowUp.KeyOf(exam.Program, f.AxisKey, f.RuleId),
            AxisKey = f.AxisKey,
            RuleId = f.RuleId,
            Severity = f.Severity,
            Grade = f.Grade,
            Statement = f.Statement,
            Locations = [.. f.Locations],
            LocationCount = f.LocationCount,
        }));

        var checkup = await LockedCheckupAsync(db, exam.CheckupId, ct);
        checkup.BaseCommit ??= submitted.BaseCommit;
        Advance(checkup, time);
    }

    /// <summary>The commit the request must read: the one its checkup already reads, else
    /// <paramref name="commit"/>, which its checkup reads from now on. A request outside a checkup reads
    /// what it checked out.</summary>
    public static async Task<string> SettleCommitAsync(MomosDbContext db, Guid requestId, string commit, CancellationToken ct)
    {
        var checkups = db.Checkups.Where(c => c.Exams.Any(e => e.RequestId == requestId));
        await checkups.Where(c => c.BaseCommit == null).ExecuteUpdateAsync(s => s.SetProperty(c => c.BaseCommit, commit), ct);
        return await checkups.Select(c => c.BaseCommit).SingleOrDefaultAsync(ct) ?? commit;
    }

    public static async Task OnRequestFailedAsync(MomosDbContext db, InspectionRequest request, string? reason, TimeProvider time, CancellationToken ct)
    {
        if (await ExamOfAsync(db, request.Id, ct) is not { } exam)
        {
            return;
        }

        exam.Status = ExamRunStatus.NotRun;
        exam.Reason = Truncate(string.IsNullOrWhiteSpace(reason) ? "The exam's request failed without a reason." : reason);
        Advance(await LockedCheckupAsync(db, exam.CheckupId, ct), time);
    }

    public static Task<ExamRun?> ExamOfAsync(MomosDbContext db, Guid requestId, CancellationToken ct) =>
        db.ExamRuns.SingleOrDefaultAsync(e => e.RequestId == requestId, ct);

    private static async Task<Checkup> LockedCheckupAsync(MomosDbContext db, Guid checkupId, CancellationToken ct)
    {
        await db.LockCheckupAsync(checkupId, ct);
        return await db.Checkups.Include(c => c.Exams).SingleAsync(c => c.Id == checkupId, ct);
    }

    private static void Advance(Checkup checkup, TimeProvider time)
    {
        if (checkup.Status == CheckupStatus.Running && checkup.Exams.All(e => e.Status != ExamRunStatus.Pending))
        {
            checkup.Status = CheckupStatus.Completed;
            checkup.CompletedAt = time.GetUtcNow();
        }
    }

    private static string Truncate(string text)
    {
        if (text.Length <= MaxReason)
        {
            return text;
        }

        // Never end on half of a surrogate pair: a lone surrogate is not valid text for the database.
        var end = char.IsHighSurrogate(text[MaxReason - 1]) ? MaxReason - 1 : MaxReason;
        return text[..end];
    }
}
