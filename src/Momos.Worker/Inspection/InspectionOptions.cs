namespace Momos.Worker.Inspection;

/// <summary>
/// How one inspection spends its model calls: a survey that gets the project running and names the areas
/// worth testing, a pass per area that writes down what may be wrong there, and a pass per suspicion that
/// tries it. Each pass has its own allowance, so reading cannot use up what trying needs.
/// Input that the model's server had kept from the call before counts a tenth.
/// How much of one conversation is kept is <see cref="Momos.Worker.Agent.AgentLoopLimitsOptions"/>.
/// </summary>
public sealed class InspectionOptions
{
    public const string SectionName = "Momos:Worker:Inspection";

    /// <summary>The most areas the survey may name.</summary>
    public int MaxAreas { get; set; } = 4;

    /// <summary>The most suspicions one area's pass may write down.</summary>
    public int MaxSuspicionsPerArea { get; set; } = 5;

    /// <summary>The most rules for stored data that are tried because nothing enforces them. More than an area's: they
    /// cover all of its data, and were looked up in the schema before they were taken.</summary>
    public int MaxStoredRulesTried { get; set; } = 10;

    /// <summary>Tokens the survey may spend.</summary>
    public long MaxSurveyTokens { get; set; } = 600_000;

    /// <summary>Tokens for setting up the project's own database, when the operator offers a service for one.</summary>
    public long MaxDatabaseTokens { get; set; } = 1_000_000;

    /// <summary>Tokens for the test that runs the project against that database. More than any other pass gets:
    /// without it every tester after it works out how to start the project and sign in again, and most run out there.</summary>
    public long MaxDatabaseTestTokens { get; set; } = 2_000_000;

    /// <summary>Tokens for getting the project's application to run in the sandbox, where its screens can be used in a browser.</summary>
    public long MaxAppTokens { get; set; } = 2_000_000;

    /// <summary>Tokens for putting into it the records that its users would find there.</summary>
    public long MaxRecordsTokens { get; set; } = 2_000_000;

    /// <summary>Tokens the pass over one area may spend.</summary>
    public long MaxAreaTokens { get; set; } = 400_000;

    /// <summary>The same for an area whose screens are open in a browser: what a page shows is long, and its code is read as well.</summary>
    public long MaxScreenAreaTokens { get; set; } = 800_000;

    /// <summary>Tokens the pass over the stored data may spend. It covers every area at once, so an area's
    /// allowance ends it before it reaches the later records.</summary>
    public long MaxStoredRulesTokens { get; set; } = 1_000_000;

    /// <summary>Tokens the pass that tries one suspicion may spend. Passes left to finish on their own took up
    /// to 870,000, and half of them more than 400,000.</summary>
    public long MaxCheckTokens { get; set; } = 1_000_000;

    /// <summary>Model calls the pass that tries one suspicion may make before it is told to decide. Two runs of
    /// <see cref="Momos.Worker.Agent.AgentLoopLimitsOptions.MaxIterationsPerRequest"/> is what it gets, and more than half of those
    /// that used up both had said nothing by then.</summary>
    public int MaxCheckCalls { get; set; } = 80;

    /// <summary>Tokens all passes of one inspection may spend together.</summary>
    public long MaxTotalTokens { get; set; } = 16_000_000;

    /// <summary>Reading calls in a row after which a pass that has to write something down is reminded to.</summary>
    public int ReadsBeforeNudge { get; set; } = 8;

    /// <summary>Wall-clock time the passes may take. Passes after the survey share what is left of it evenly.</summary>
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromMinutes(90);

    /// <summary>What a model call is expected to take on average; the times above and below are meant for calls like that.
    /// When they take longer, both grow in proportion, up to <see cref="MaxSlowDuration"/>: a model that was three times
    /// slower than usual left a third of the calls, and an inspection that tried a few of its suspicions.</summary>
    public TimeSpan UsualModelCall { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The most that <see cref="MaxDuration"/> grows to for a slow model.</summary>
    public TimeSpan MaxSlowDuration { get; set; } = TimeSpan.FromMinutes(150);

    /// <summary>What a pass that tries a suspicion may take even if its even share is less. One tried on the project's
    /// real database takes three to six minutes; with many suspicions the even share cuts all of them short of a verdict.
    /// Those for which no time is left are then the ones ranked last, and are recorded as not tried.</summary>
    public TimeSpan MinCheckDuration { get; set; } = TimeSpan.FromMinutes(6);

    public static bool IsValid(InspectionOptions o) =>
        o.MaxAreas > 0 && o.MaxSuspicionsPerArea > 0 && o.MaxStoredRulesTried > 0 && o.MaxSurveyTokens > 0 && o.MaxDatabaseTokens > 0 && o.MaxDatabaseTestTokens > 0 && o.MaxAppTokens > 0 && o.MaxRecordsTokens > 0 && o.MaxScreenAreaTokens > 0 && o.MaxAreaTokens > 0 && o.MaxStoredRulesTokens > 0 && o.MaxCheckTokens > 0 && o.MaxCheckCalls > 0
        && o.MaxTotalTokens > 0 && o.ReadsBeforeNudge > 0 && o.MaxDuration > TimeSpan.Zero && o.UsualModelCall > TimeSpan.Zero && o.MaxSlowDuration >= o.MaxDuration && o.MinCheckDuration >= TimeSpan.Zero;
}
