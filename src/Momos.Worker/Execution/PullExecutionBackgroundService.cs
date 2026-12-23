using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Momos.Worker.Analysis;
using Momos.Worker.Inspection;
using Momos.Worker.Quality;

namespace Momos.Worker.Execution;

/// <summary>
/// Polls Host for the next Pending request — an inspection or a checkup's exam — checks the target
/// repository out into a fresh execution session's workspace, and reports the outcome back.
/// An analysis builds the project model from the checkout — deterministic extraction, then
/// language-model passes that propose only what they can cite — and submits it. An inspection runs the agent in passes
/// (<see cref="IInspector"/>) that may report only what they reproduced; one
/// that reproduces nothing submits zero findings rather than an unsupported one. A project with a
/// deployment URL this Worker may open is also inspected in a browser, through the page's
/// accessibility tree; screen-driven (computer-use) interaction is not enabled here.
/// </summary>
public sealed class PullExecutionBackgroundService(
    IHostApiClient hostApiClient,
    IInspector inspector,
    IExecutionRuntimeProvider executionRuntimeProvider,
    IProjectAnalyzer analyzer,
    IStaticQualityExam staticQuality,
    IRepositoryCheckout repositoryCheckout,
    IWebRuntimeProvider webRuntime,
    IWorkerSelfUpdater selfUpdater,
    IOptions<PullExecutionOptions> options,
    ILogger<PullExecutionBackgroundService> logger) : BackgroundService
{
    private int _consecutiveFailures;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await hostApiClient.ClaimNextAsync(stoppingToken);
                var claimedWork = false;

                if (result.UpdateRequired)
                {
                    // Host no longer accepts this Worker's protocol version, so it withheld work
                    // (Request is always null here) — nothing to finish first, update right away.
                    await selfUpdater.UpdateAsync(result.RecommendedWorkerVersion, stoppingToken);
                }
                else if (result.Request is null)
                {
                    if (result.RecommendedWorkerVersion is not null)
                    {
                        // No work and an update on offer: the least disruptive moment there is.
                        await selfUpdater.UpdateAsync(result.RecommendedWorkerVersion, stoppingToken);
                    }
                }
                else
                {
                    await RunClaimedRequestAsync(result.Request, stoppingToken);
                    claimedWork = true;

                    // Just-finished work is an idle boundary too, so act on the hint this poll
                    // already carried rather than waiting for a poll that finds the queue empty —
                    // a Worker whose queue never drains would otherwise never update at all.
                    if (result.RecommendedWorkerVersion is not null)
                    {
                        await selfUpdater.UpdateAsync(result.RecommendedWorkerVersion, stoppingToken);
                    }
                }

                // Counts consecutive failed iterations, so it resets only once an iteration has run
                // to completion — resetting right after a successful claim would pin the count at 1
                // whenever the failing step is a later one, and the threshold below would never trip.
                _consecutiveFailures = 0;

                // Straight back to claiming after real work: an idle wait only makes sense when the
                // last poll found nothing to do.
                if (!claimedWork)
                {
                    await Task.Delay(options.Value.PollInterval, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // A deliberate shutdown, not a failure — let the while loop's own check end it.
                // Checking the token (not just the exception type) matters: HttpClient.Timeout
                // also throws OperationCanceledException (a TaskCanceledException) when a call
                // hangs, and that one is a transient failure, not a shutdown signal, even though
                // it is indistinguishable from one by type alone.
            }
            catch (Exception ex)
            {
                // A BackgroundService that throws out of ExecuteAsync takes the whole
                // host down — a transient Host-unreachable blip must not do that.
                //
                // This is where a request stays stuck if RunClaimedRequestAsync's own
                // catch (below) can't even report the failure — e.g. Host itself is
                // unreachable. That's not a gap: it left the request Running, and the
                // claim-next reclaim lease (InspectionClaimOptions.ReclaimTimeout) picks
                // it back up once the lease expires, whether that's this worker on its
                // next poll or another one. No separate retry/backoff for this case is
                // needed on top of that.
                //
                // The loop itself never stops retrying — giving up would sacrifice
                // availability for no benefit once Host recovers — but nothing capped
                // how long it kept logging at error level while Host stayed down. Past
                // ConsecutiveFailureLogThreshold, downgrade to a single critical log and
                // go quiet until the next success, so a prolonged outage doesn't drown
                // out other log signal without needing the poll loop to actually stop.
                //
                // A failing self-update lands here for the same reason and gets the same
                // treatment: it retries every poll interval, and a Worker Host has locked
                // out is doing nothing else, so without the threshold it would log an error
                // and hit the release API every few seconds indefinitely.
                _consecutiveFailures++;
                if (_consecutiveFailures < options.Value.ConsecutiveFailureLogThreshold)
                {
                    logger.LogError(ex, "Pull loop iteration failed, will retry next poll");
                }
                else if (_consecutiveFailures == options.Value.ConsecutiveFailureLogThreshold)
                {
                    logger.LogCritical(
                        ex,
                        "Pull loop has failed {ConsecutiveFailures} consecutive times — suppressing further per-iteration error logs until it succeeds again",
                        _consecutiveFailures);
                }

                await Task.Delay(options.Value.PollInterval, stoppingToken);
            }
        }
    }

    // Keeps the claim alive for as long as the request is being worked on, and stops the work when the
    // claim is lost: nothing it could still find would be accepted.
    private async Task RunClaimedRequestAsync(ClaimedInspectionRequest request, CancellationToken cancellationToken)
    {
        using var finished = new CancellationTokenSource();
        using var held = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeats = BeatAsync(request, held, finished.Token);
        try
        {
            await RunClaimedRequestCoreAsync(request, held.Token);
        }
        catch (Exception ex) when (ex is ClaimLostException || (held.IsCancellationRequested && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning("Dropped request {RequestId}: Host no longer counts it as this Worker's ({Reason})", request.Id, ex.Message);
        }
        finally
        {
            await finished.CancelAsync();
            await heartbeats;
        }
    }

    private async Task BeatAsync(ClaimedInspectionRequest request, CancellationTokenSource held, CancellationToken finished)
    {
        var interval = options.Value.HeartbeatInterval;
        if (interval <= TimeSpan.Zero)
        {
            return;
        }

        while (true)
        {
            try
            {
                await Task.Delay(interval, finished);
                if (!await hostApiClient.HeartbeatAsync(request, finished))
                {
                    await held.CancelAsync();
                    return;
                }
            }
            catch (OperationCanceledException) when (finished.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // A missed heartbeat costs nothing by itself; the next one may get through.
                logger.LogWarning(ex, "Heartbeat for request {RequestId} failed, will retry", request.Id);
            }
        }
    }

    private async Task RunClaimedRequestCoreAsync(ClaimedInspectionRequest request, CancellationToken cancellationToken)
    {
        ExecutionSessionHandle? session = null;
        // Declared outside the try so a failure can still report what was attempted before it —
        // assigned right before the inspection starts, so it stays null only for a
        // failure that happened before that.
        ToolCallTraceSink? toolCalls = null;
        try
        {
            var project = await hostApiClient.GetProjectAsync(request.ProjectId, cancellationToken);
            logger.LogInformation(
                "Starting {Kind} for request {RequestId}, project {ProjectName} ({ProjectId}), commitRef={CommitRef}",
                request.Kind, request.Id, project.Name, request.ProjectId, request.CommitRef ?? "(default branch)");

            // Opened here, not by the agent-loop factory — the repo has to be checked out into the session's workspace before the
            // agent's first turn, so the session must exist first (one session per
            // claimed request, whatever its kind).
            //
            // "dotnet" is a stand-in for real repo language detection, which doesn't
            // exist yet — it names the only language the current pilots target. A string
            // an isolated runtime doesn't recognize would fail session creation outright,
            // so this can't stay a generic placeholder the way an always-available
            // native-only runtime could afford.
            try
            {
                session = await executionRuntimeProvider.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), cancellationToken);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or UnisolatedExecutionRuntimeException))
            {
                // Nothing of the target has run yet, so whatever this is, it is the sandbox's.
                throw new RunFailedException($"The sandbox could not be started: {ex.Message}", FailureCause.Environment, ex);
            }

            if (!string.IsNullOrEmpty(project.RepositoryUrl))
            {
                await repositoryCheckout.CheckOutAsync(session, project.RepositoryUrl, request.CommitRef, cancellationToken);
            }
            // No RepositoryUrl declared — an honest "nothing to check out" case, not a
            // failure: momos never assumes a repo it wasn't told about.

            if (request.Kind != InspectionRequestKind.Inspection)
            {
                // The programs of one checkup must read one commit, whichever of them got here first.
                var checkedOut = await CommitCheckout.HeadAsync(executionRuntimeProvider, session, cancellationToken);
                var settled = await hostApiClient.SettleCommitAsync(request, checkedOut, cancellationToken);
                if (settled != checkedOut)
                {
                    await CommitCheckout.SwitchToAsync(executionRuntimeProvider, session, settled, cancellationToken);
                }
            }

            if (request.Kind == InspectionRequestKind.StaticQuality)
            {
                await hostApiClient.SubmitExamResultsAsync(request, await staticQuality.ExamineAsync(session, cancellationToken), cancellationToken);
                return;
            }

            if (request.Kind == InspectionRequestKind.Analysis)
            {
                // Same checkout, different job: an analysis reads the repository to build the
                // project model instead of exercising it. The deterministic extraction runs first;
                // language-model passes then add what they can verify (see ProjectAnalyzer). A failed
                // extraction throws into the catch below and is reported like any failed run, so the
                // request never stays Running.
                var model = await analyzer.AnalyzeAsync(session, project, request.Language, cancellationToken);
                logger.LogInformation(
                    "Analysis for request {RequestId} built {ComponentCount} component(s), {ClaimCount} claim(s) and {ChapterCount} chapter(s) at {BaseCommit}",
                    request.Id, model.Components.Count, model.Claims.Count, model.Outline.Count, model.BaseCommit);
                await hostApiClient.SubmitModelAsync(request, model, cancellationToken);
                return;
            }

            await using var browser = string.IsNullOrEmpty(project.DeploymentUrl)
                ? null
                : await webRuntime.OpenAsync(project.DeploymentUrl, cancellationToken);
            var record = new InspectionRecord(executionRuntimeProvider, session);
            toolCalls = record.ToolCalls;
            if (browser is null && !string.IsNullOrEmpty(project.DeploymentUrl))
            {
                // In the trace, so that a report without findings does not read as if the deployed
                // application had been looked at.
                logger.LogWarning(
                    "Request {RequestId} names a deployment URL this Worker may not open ({Setting}); inspecting the repository only",
                    request.Id, $"{WebRuntimeOptions.SectionName}:Targets");
                toolCalls.Add(new ToolCallEntry("OpenBrowser", "The deployment URL is not among the targets this Worker may open.", Success: false, 0));
            }

            await inspector.InspectAsync(session, project, request.Focus, browser, record, cancellationToken);

            logger.LogInformation(
                "Inspection for request {RequestId} completed with {FindingCount} finding(s)",
                request.Id, record.Findings.Findings.Count);
            var toolCallPayloads = toolCalls.Calls
                .Select(c => new ToolCallPayload(c.Tool, c.Summary, c.Success, c.DurationMs))
                .ToList();
            await hostApiClient.SubmitReportAsync(request, record.Findings.Findings, toolCallPayloads, cancellationToken);
        }
        catch (Exception ex) when (ex is not ClaimLostException && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            // Covers a mid-run Host hiccup (GetProjectAsync/SubmitReportAsync) and an
            // LLM-provider failure alike — both surface here as "the run threw", and
            // both are handled the same way: report it and move on. If SubmitFailureAsync
            // itself also throws (Host is the one that's down), the exception propagates
            // to ExecuteAsync's catch and the request is left Running — the claim-next
            // reclaim lease (InspectionClaimOptions.ReclaimTimeout) picks it back up once
            // it expires, so no separate retry/backoff is needed for that case either.
            //
            // Only a cancellation of our own token is a shutdown. An HttpClient timeout also
            // throws OperationCanceledException; letting it escape would leave the request
            // Running, and the reclaimed retry would time out again with no reason recorded.
            var toolCallPayloads = toolCalls?.Calls
                .Select(c => new ToolCallPayload(c.Tool, c.Summary, c.Success, c.DurationMs))
                .ToList() ?? [];
            if (toolCallPayloads.Count > 0)
            {
                logger.LogError(
                    ex,
                    "{Kind} run failed for request {RequestId} after {ToolCallCount} tool call(s), last: {LastTool} ({LastToolSuccess})",
                    request.Kind, request.Id, toolCallPayloads.Count, toolCallPayloads[^1].Tool, toolCallPayloads[^1].Success ? "succeeded" : "failed");
            }
            else
            {
                logger.LogError(ex, "{Kind} run failed for request {RequestId}", request.Kind, request.Id);
            }
            await hostApiClient.SubmitFailureAsync(request, ex.Message, FailureCauses.Of(ex), toolCallPayloads, cancellationToken);
        }
        finally
        {
            // CancellationToken.None, not `cancellationToken`: this runs during shutdown
            // cancellation too, and the token that triggered the cleanup must not also
            // be able to abort it and leak the session.
            if (session is not null)
            {
                await executionRuntimeProvider.CloseSessionAsync(session, CancellationToken.None);
            }
        }
    }
}
