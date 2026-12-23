namespace Momos.Worker.Inspection;

/// <summary>
/// How one inspection spends its model calls: a survey that gets the project running and names the areas
/// worth testing, a pass per area that writes down what may be wrong there, and a pass per suspicion that
/// tries it. Each pass has its own allowance, so reading cannot use up what trying needs.
/// How much of one conversation is kept is <see cref="Momos.Worker.Agent.AgentLoopLimitsOptions"/>.
/// </summary>
public sealed class InspectionOptions
{
    public const string SectionName = "Momos:Worker:Inspection";

    /// <summary>The most areas the survey may name.</summary>
    public int MaxAreas { get; set; } = 4;

    /// <summary>The most suspicions one area's pass may write down.</summary>
    public int MaxSuspicionsPerArea { get; set; } = 5;

    /// <summary>Tokens the survey may spend.</summary>
    public long MaxSurveyTokens { get; set; } = 600_000;

    /// <summary>Tokens the pass over one area may spend.</summary>
    public long MaxAreaTokens { get; set; } = 400_000;

    /// <summary>Tokens the pass that tries one suspicion may spend. Passes left to finish on their own took up
    /// to 870,000, and half of them more than 400,000.</summary>
    public long MaxCheckTokens { get; set; } = 1_000_000;

    /// <summary>Tokens all passes of one inspection may spend together.</summary>
    public long MaxTotalTokens { get; set; } = 16_000_000;

    /// <summary>Reading calls in a row after which a pass that has to write something down is reminded to.</summary>
    public int ReadsBeforeNudge { get; set; } = 8;

    /// <summary>Wall-clock time the passes may take. Passes after the survey share what is left of it evenly.</summary>
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromMinutes(45);

    public static bool IsValid(InspectionOptions o) =>
        o.MaxAreas > 0 && o.MaxSuspicionsPerArea > 0 && o.MaxSurveyTokens > 0 && o.MaxAreaTokens > 0 && o.MaxCheckTokens > 0
        && o.MaxTotalTokens > 0 && o.ReadsBeforeNudge > 0 && o.MaxDuration > TimeSpan.Zero;
}
