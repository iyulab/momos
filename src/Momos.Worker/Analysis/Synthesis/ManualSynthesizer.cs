using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Momos.Worker.Agent;
using Momos.Worker.Execution;

namespace Momos.Worker.Analysis.Synthesis;

public interface IManualSynthesizer
{
    Task<ProjectModelPayload> SynthesizeAsync(ProjectModelPayload skeleton, ExecutionSessionHandle session, ProjectInfo project, string? language, CancellationToken cancellationToken);
}

/// <summary>
/// Runs the language-model passes of an analysis over the deterministic skeleton: one overview
/// pass that plans the chapters, then one pass per chapter, each chapter getting an equal share of
/// the time still left. A pass that runs out of tokens or time, or that is given up because its agent
/// kept sending proposals rejected for the same reason, keeps what it already got verified:
/// an overview keeps the chapters it planned, a chapter becomes a partial chapter. A pass whose
/// model call fails loses its additions — for the overview, the whole plan. Either way the analysis
/// still completes with what the passes wrote, and the coverage says what was partial or lost and
/// why. Only a shutdown of the Worker itself ends the analysis early. Every pass logs when it starts
/// and how it ended — time, tokens, tool calls by tool, rejections — so a pass that proposed
/// nothing can be told apart from one whose proposals failed.
/// </summary>
public sealed class ManualSynthesizer(
    IAnalysisAgentLoopFactory loops,
    IExecutionRuntimeProvider runtime,
    IHostApiClient host,
    IOptions<AnalysisOptions> options,
    IOptions<GpuStackLlmOptions> llm,
    TimeProvider time,
    ILogger<ManualSynthesizer> logger) : IManualSynthesizer
{
    private const string StoppedPrefix = "stopped after ";

    public async Task<ProjectModelPayload> SynthesizeAsync(
        ProjectModelPayload skeleton, ExecutionSessionHandle session, ProjectInfo project, string? language, CancellationToken cancellationToken)
    {
        var started = time.GetUtcNow();
        var o = options.Value;
        var model = string.IsNullOrWhiteSpace(o.Model) ? null : o.Model;
        var generator = new CoverageGeneratorPayload(model ?? llm.Value.Model, AnalysisPrompts.Version);
        var draft = new SynthesisDraft(skeleton);
        var earlier = await EarlierAsync(project.Id, cancellationToken);
        var verifier = new EvidenceVerifier(runtime, session, skeleton.BaseCommit);
        var total = new TokenBudget(o.MaxTotalTokens);
        var gaps = new List<CoverageGapPayload>();
        using var timeout = new CancellationTokenSource(o.MaxDuration, time);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var runner = new AgentPassRunner(total, deadline.Token, cancellationToken, time, logger);

        var overview = draft.Stage(section: null);
        var overviewTools = new SynthesisTools(overview, verifier, o.MaxChapters, logger, language: language ?? "en", earlier: earlier);
        var failure = await RunPassAsync("overview", overviewTools, overviewTools.ForOverview(),
            AnalysisPrompts.Overview(project, skeleton, o.MaxChapters, o.MaxOverviewTokens, earlier), o.MaxOverviewTokens, AnalysisPrompts.OverviewWrapUp);
        // Only planned chapters make a plan worth keeping; a claim the overview verified on its
        // own has no chapter to live in.
        if (failure is null || KeepsPartial(failure, overview.SectionCount > 0))
        {
            overview.Commit();
            if (failure is not null)
            {
                gaps.Add(new CoverageGapPayload("manual-outline", $"partial — {failure}"));
            }

            await WriteChaptersAsync();
        }
        else
        {
            gaps.Add(new CoverageGapPayload("manual-outline", $"The overview pass did not finish ({failure}); no chapters were written."));
        }

        var assembled = ModelAssembler.Assemble(draft, gaps, generator, draft.Sections.Count);
        logger.LogInformation(
            "Analysis passes planned {Planned} chapter(s) and added {Claims} claim(s); {Rejected} proposal(s) rejected, {Tokens} token(s) used",
            draft.Sections.Count, draft.Claims.Count, draft.Rejections.Values.Sum(), total.Used);
        return assembled;

        async Task WriteChaptersAsync()
        {
            var sections = draft.Sections.ToList();
            for (var i = 0; i < sections.Count; i++)
            {
                var section = sections[i];
                var stage = draft.Stage(section);
                // A chapter may use its share of what is left, so an early chapter that never
                // settles cannot starve the ones after it.
                var remaining = o.MaxDuration - (time.GetUtcNow() - started);
                var share = remaining / (sections.Count - i);
                var chapterTools = new SynthesisTools(stage, verifier, o.MaxChapters, logger, language: language ?? "en", earlier: earlier);
                var chapterFailure = await RunPassAsync(section.Path, chapterTools, chapterTools.ForChapter(),
                    AnalysisPrompts.Chapter(section, draft, share, o.MaxChapterTokens, earlier), o.MaxChapterTokens, AnalysisPrompts.ChapterWrapUp, share,
                    () => stage.LacksOwnerSummary ? AnalysisPrompts.SummaryMissing : null);
                if (chapterFailure is null)
                {
                    stage.Commit();
                }
                else if (KeepsPartial(chapterFailure, stage.HasContent))
                {
                    stage.Commit();
                    gaps.Add(new CoverageGapPayload("manual-chapter", $"{section.Path}: partial — {chapterFailure}"));
                }
                else
                {
                    gaps.Add(new CoverageGapPayload("manual-chapter", $"{section.Path}: {chapterFailure}"));
                }
            }
        }

        // Null when the pass finished; otherwise why it did not. Lets only a shutdown through.
        // A slice bounds the pass further, inside the analysis's own deadline.
        async Task<string?> RunPassAsync(string pass, SynthesisTools tools, IReadOnlyList<AIFunction> passTools, string prompt, long tokens, string wrapUp, TimeSpan? slice = null, Func<string?>? missing = null)
        {
            var passStarted = time.GetUtcNow();
            var budget = new TokenBudget(tokens, total);
            var monitor = new PassToolMonitor(o.ReadsBeforeNudge, logger, new(budget, wrapUp, slice is { } passTime ? new(time, passTime) : null));
            var rejectedBefore = draft.Rejections.Values.Sum();
            logger.LogInformation("Analysis pass {Pass} started — {Slice} and {Tokens} token(s) at most",
                pass, slice is { } sl ? $"{sl.TotalSeconds:0}s" : "the remaining time", tokens);
            var outcome = await RunAsync();
            logger.LogInformation(
                "Analysis pass {Pass} {Outcome} after {Seconds:0}s — {Tokens} token(s) charged, {Cached} more came from the cache; tool calls: {Calls}; {Rejected} proposal(s) rejected; {Nudges} reminder(s) to propose; {Refused} read(s) refused to finish",
                pass, outcome ?? "finished", (time.GetUtcNow() - passStarted).TotalSeconds, budget.Used, budget.Cached, monitor.Summary(),
                draft.Rejections.Values.Sum() - rejectedBefore, monitor.Nudges, monitor.RefusedReads);
            return outcome;

            async Task<string?> RunAsync()
            {
                // A pass whose agent keeps resending a proposal that is rejected for the same reason
                // ends here, and the time it would have spent goes to the chapters after it.
                using var stuck = new CancellationTokenSource();
                tools.OnStuck = stuck.Cancel;
                return (await runner.RunAsync(
                    token => loops.CreateAnalysisLoopAsync(session, project.Id, passTools, model, AnalysisPrompts.System(language),
                        new AgentContextOptions(o.MaxCommandOutputChars, o.MaxContextTokens, o.ProtectedToolTokens), monitor, token),
                    prompt,
                    new PassLimits(budget, slice, stuck.Token, () => tools.StuckReason!), missing)).Failure;
            }
        }
    }

    // The earlier version helps to keep ids; it is not worth failing an analysis over.
    private async Task<EarlierModel?> EarlierAsync(Guid projectId, CancellationToken cancellationToken)
    {
        try
        {
            return await host.GetModelAsync(projectId, cancellationToken) is { } model ? new EarlierModel(model) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The project's earlier model could not be read; everything in this one gets a new id");
            return null;
        }
    }

    /// <summary>
    /// Whether a pass that did not finish still commits its stage. Every proposal in a stage already
    /// passed the verifier, so a budget running out says nothing against them; a failed model call
    /// does, and drops the stage whole.
    /// </summary>
    private static bool KeepsPartial(string failure, bool hasWork) =>
        (failure is (AgentPassRunner.TokenBudgetReached or AgentPassRunner.TimeBudgetReached) || failure.StartsWith(StoppedPrefix, StringComparison.Ordinal)) && hasWork;
}
