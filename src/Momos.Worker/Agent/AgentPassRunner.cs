using IronHive.Agent.Loop;
using Microsoft.Extensions.Logging;

namespace Momos.Worker.Agent;

/// <summary>How a pass ended: <see cref="Failure"/> is null when it finished, otherwise why it did not.
/// <see cref="ModelCallFailed"/> tells a failed model call from a budget that ran out or a pass given up.</summary>
public sealed record PassOutcome(string? Failure, Exception? ModelCallFailed = null);

/// <summary>A token allowance for the pass, a time slice inside the deadline when it has one, and a token
/// that ends a pass that is getting nowhere together with the words for why.</summary>
public sealed record PassLimits(TokenBudget Budget, TimeSpan? Slice = null, CancellationToken GiveUp = default, Func<string>? GiveUpReason = null);

/// <summary>
/// Runs the language-model passes one request is made of, each in its own conversation, inside the
/// request's deadline and token total. A pass that runs out, is given up or whose model call fails
/// ends with the reason instead of an exception: what that costs is the caller's to decide. Only a
/// shutdown of the Worker gets through.
/// </summary>
public sealed class AgentPassRunner(TokenBudget total, CancellationToken deadline, CancellationToken shutdown, TimeProvider time, ILogger logger)
{
    public const string TimeBudgetReached = "time budget reached";
    public const string TokenBudgetReached = "token budget reached";

    /// <summary>What the follow-up gets even when the pass used up its slice: an agent asked for its result with
    /// seconds left does not get to answer, and everything the pass did is lost for want of one more call.</summary>
    public static readonly TimeSpan MinFollowUp = TimeSpan.FromSeconds(90);

    /// <param name="open">Opens the pass's conversation.</param>
    /// <param name="prompt">What the agent is asked to do.</param>
    /// <param name="limits">What the pass may use.</param>
    /// <param name="missing">Asked once the agent says it is done: what it still owes, as one more message
    /// in the same conversation, or null when nothing. It is asked again while the answer changes: an agent that did
    /// part of what it was reminded of gets on with the rest, one that did nothing is let go. The pass has finished either way, so a follow-up that
    /// runs out or fails costs nothing of what was done before it.</param>
    public async Task<PassOutcome> RunAsync(Func<CancellationToken, Task<IAgentLoop>> open, string prompt, PassLimits limits, Func<string?>? missing = null)
    {
        // The deadline's timer may not have fired yet although no time is left.
        if ((deadline.IsCancellationRequested && !shutdown.IsCancellationRequested) || limits.Slice <= TimeSpan.Zero)
        {
            return new PassOutcome(TimeBudgetReached);
        }

        if (total.IsExhausted)
        {
            return new PassOutcome(TokenBudgetReached);
        }

        var started = time.GetTimestamp();
        using var slice = new CancellationTokenSource(limits.Slice ?? Timeout.InfiniteTimeSpan, time);
        using var passDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline, limits.GiveUp, slice.Token);

        try
        {
            using (TokenBudget.Enter(limits.Budget))
            {
                var loop = await open(passDeadline.Token);
                var answer = (await loop.RunAsync(prompt, passDeadline.Token)).Content;
                string? said = null;
                while (missing?.Invoke() is { } reminder && reminder != said)
                {
                    var left = limits.Slice is { } all ? all - time.GetElapsedTime(started) : Timeout.InfiniteTimeSpan;
                    if (said is not null && limits.Slice is not null && left <= TimeSpan.Zero)
                    {
                        break;
                    }

                    said = reminder;
                    using var followUp = new CancellationTokenSource(limits.Slice is null || left > MinFollowUp ? left : MinFollowUp, time);
                    using var followUpDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline, limits.GiveUp, followUp.Token);
                    logger.LogInformation("The pass stopped still owing something; asking for it. It had said: {Answer}", Short(answer));
                    if (await FollowUpAsync(loop, reminder, followUpDeadline.Token) is not { } next)
                    {
                        break;
                    }

                    answer = next;
                }
            }

            return new PassOutcome(null);
        }
        catch (OperationCanceledException) when (limits.GiveUp.IsCancellationRequested && !deadline.IsCancellationRequested && !shutdown.IsCancellationRequested)
        {
            return new PassOutcome(limits.GiveUpReason?.Invoke() ?? "given up");
        }
        catch (OperationCanceledException) when (passDeadline.IsCancellationRequested && !shutdown.IsCancellationRequested)
        {
            return new PassOutcome(TimeBudgetReached);
        }
        catch (UsageLimitExceededException)
        {
            return new PassOutcome(TokenBudgetReached);
        }
        catch (Exception ex) when (!shutdown.IsCancellationRequested)
        {
            // A provider failure or an unexpected answer costs this pass, not the request. An
            // HTTP client's own timeout lands here too — it is not this request's deadline.
            logger.LogWarning(ex, "A pass failed");
            return new PassOutcome($"the model call failed ({ex.GetType().Name})", ex);
        }
    }

    private static string Short(string? answer) =>
        string.IsNullOrWhiteSpace(answer) ? "nothing" : answer.Length <= 400 ? answer : answer[..400] + "…";

    /// <returns>What the agent said, or null when it did not get to finish.</returns>
    private async Task<string?> FollowUpAsync(IAgentLoop loop, string reminder, CancellationToken cancellationToken)
    {
        try
        {
            return (await loop.RunAsync(reminder, cancellationToken)).Content ?? "";
        }
        catch (Exception ex) when (!shutdown.IsCancellationRequested)
        {
            logger.LogInformation("The pass finished, but not what it was reminded of: {Reason}", ex.Message);
            return null;
        }
    }
}
