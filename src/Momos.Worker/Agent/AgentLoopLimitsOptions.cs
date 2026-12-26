namespace Momos.Worker.Agent;

/// <summary>
/// Limits on one conversation of an inspection — each pass is one, and what the passes may spend together is
/// <see cref="Momos.Worker.Inspection.InspectionOptions"/>: how much of the shared LLM endpoint one runaway
/// conversation can consume, and how much of its conversation it keeps sending. <see cref="MaxIterationsPerRequest"/> feeds
/// <c>FunctionInvokingChatClient.MaximumIterationsPerRequest</c> (Microsoft.Extensions.AI's
/// own tool-call loop breaker); <see cref="MaxSessionTokens"/> feeds
/// <see cref="UsageLimitingChatClient"/>, since IronHive.Agent's own
/// <c>AgentServicesOptions.UsageLimits</c> registers a <c>UsageLimiter</c> in DI that
/// <c>AgentLoop</c> never actually consults (confirmed by reflection: no such field on the
/// type) — the enforcement point has to live on the momos side of the chat client pipeline.
/// </summary>
public sealed class AgentLoopLimitsOptions
{
    public const string SectionName = "Momos:Worker:AgentLoopLimits";

    /// <summary>
    /// Upper bound on tool-call round trips within one <c>RunAsync</c> call. 40 is
    /// <c>FunctionInvokingChatClient</c>'s own default (confirmed empirically) — made
    /// explicit here rather than left to an implicit framework default that could change
    /// silently on a future Microsoft.Extensions.AI upgrade.
    /// </summary>
    public int MaxIterationsPerRequest { get; set; } = 40;

    /// <summary>
    /// Hard stop on total tokens (input+output) one conversation may consume against
    /// the shared LLM endpoint when it runs in no <see cref="TokenBudget"/>; the passes of an inspection and an
    /// analysis each have one. Provisional: no measured worst-case session size exists yet
    /// (Walking Skeleton hasn't run a pilot long enough to observe one) — 1,000,000 is a
    /// conservative backstop, not a tuned figure; revisit once real session token counts are
    /// observed.
    /// </summary>
    public int MaxSessionTokens { get; set; } = 1_000_000;

    /// <summary>Characters of one command's output the agent gets back; the middle of a longer one is
    /// cut with a note telling it to read a narrower part. Without it a single listing of a large
    /// tree can exceed the model's context window, and the run fails on the next model call.</summary>
    public int MaxCommandOutputChars { get; set; } = 8_000;

    /// <summary>The model's context window in tokens. Needed because a self-hosted model is not in
    /// the agent library's catalog; without it compaction works against a guess.</summary>
    public int MaxContextTokens { get; set; } = 32_000;

    /// <summary>Token room for the most recent tool outputs, which the agent keeps verbatim; older
    /// outputs are replaced by short placeholders before each model call. About a quarter of
    /// <see cref="MaxContextTokens"/> is a good default.</summary>
    public int ProtectedToolTokens { get; set; } = 8_000;

    public static bool IsValid(AgentLoopLimitsOptions o) =>
        o.MaxIterationsPerRequest > 0 && o.MaxSessionTokens > 0 && o.MaxCommandOutputChars > 0 && o.MaxContextTokens > 0 && o.ProtectedToolTokens > 0;
}
