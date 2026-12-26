using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Momos.Worker.Execution;

namespace Momos.Worker.Analysis.Synthesis;

/// <summary>What a cited piece of evidence is. A finding is deliberately absent: only an inspection that reproduced something can supply one.</summary>
public enum ProposedEvidenceKind
{
    Code,
    Commit,
    PullRequest,
    Issue,
    Claim,
}

public sealed record ProposedEvidence(
    [property: Description("Code, Commit, PullRequest, Issue or Claim.")] ProposedEvidenceKind Kind,
    [property: Description("Code: repository-relative file path. An empty string for every other kind.")] string? Path = null,
    [property: Description("Code: a short piece of text copied exactly from the file (from Lines, if given). Always needed for Code, also when Lines is given. An empty string for every other kind.")] string? Symbol = null,
    [property: Description("Code, optional: a line number or range such as 12-20. Does not replace Symbol.")] string? Lines = null,
    [property: Description("Commit: the commit sha.")] string? Sha = null,
    [property: Description("PullRequest/Issue: its https URL, as it appears in the repository or a commit message. Empty for Code.")] string? Url = null,
    [property: Description("Claim: the key of the claim this one builds on.")] string? ClaimKey = null);

public sealed record ProposedFlowStep(
    [property: Description("The component this step runs in, if one applies.")] string? ComponentId,
    [property: Description("The claim that shows this step happens.")] string ClaimKey);

/// <summary>
/// The only way an analysis agent changes the model: each tool checks its proposal at once — the
/// model rules, then the evidence against the analyzed commit — and answers "Recorded as …" or
/// "Rejected: …" so the agent can correct itself. Accepted proposals wait in the pass's stage.
/// Each rejection is logged by tool and reason (the coverage keeps only the counts) — the message
/// itself only where it cannot echo repository text back into the Worker's log.
/// </summary>
public sealed class SynthesisTools(DraftStage stage, EvidenceVerifier verifier, int maxChapters, ILogger? logger = null, int stuckAfter = SynthesisTools.DefaultStuckAfter, string language = "en", EarlierModel? earlier = null)
{
    /// <summary>Rejections in a row, from one tool for one reason, after which the pass is given up.</summary>
    public const int DefaultStuckAfter = 5;

    /// <summary>Appended when Code evidence lacks its locator: the rule alone did not stop an agent
    /// resending the same shape, a filled-in example does more.</summary>
    internal const string CodeEvidenceExample =
        " Example: {\"kind\":\"Code\",\"path\":\"src/Orders/OrderService.cs\",\"symbol\":\"public sealed class OrderService\"} — the symbol is short text you saw in that file.";

    private (string Tool, string Reason, int? Round)? _lastRejection;
    private int _rejectionsInARow;
    private readonly HashSet<string> _sentBack = new(StringComparer.Ordinal);
    private readonly List<MatchCount> _counts = [];

    /// <summary>Called once, when the agent keeps sending proposals that are rejected for the same
    /// reason and the pass should end instead of spending the rest of its time on them.</summary>
    public Action? OnStuck { get; set; }

    /// <summary>Why the pass was given up, or null while it is still going.</summary>
    public string? StuckReason { get; private set; }

    public static JsonSerializerOptions ToolJson { get; } = CreateToolJson();

    [Description("Plan one chapter of the manual. Give a short title (at most 80 characters) and a one-sentence purpose (at most 200 characters). " +
        "guide names the guide chapter it follows (see the list in your instructions), or is empty for a chapter the project needs that the guide lacks.")]
    public string ProposeChapter(string title, string purpose, string? guide = null)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > DraftRules.MaxTitleLength)
        {
            return Reject(RejectionReason.InvalidElement, $"A title is 1 to {DraftRules.MaxTitleLength} characters.");
        }

        if (purpose.Trim().Length > DraftRules.MaxPurposeLength)
        {
            return Reject(RejectionReason.InvalidElement, $"A purpose is at most {DraftRules.MaxPurposeLength} characters.");
        }

        if (stage.SectionCount >= maxChapters)
        {
            return Reject(RejectionReason.ChapterLimit,
                $"The chapter plan is full ({maxChapters} of {maxChapters}); merge this into one of them, propose no more chapters and finish the overview.");
        }

        if (AskToRewrite(string.IsNullOrWhiteSpace(guide) ? title : guide, [title, purpose]) is { } rewrite)
        {
            return rewrite;
        }

        guide = string.IsNullOrWhiteSpace(guide) ? null : guide.Trim();
        // Two chapters under one guide chapter are told to answer the same questions. A deliberate split goes through.
        if (guide is not null && stage.SectionsFor(guide).LastOrDefault() is { } planned && _sentBack.Add($"{nameof(ProposeChapter)} again {guide}"))
        {
            return $"Not recorded yet: \"{planned.Title}\" already follows the guide chapter {guide}, and both would answer the same questions. "
                + "If one chapter can hold it, do not propose this one. If they are different parts, propose it again with a purpose that says what only this one covers.";
        }

        var recorded = Recorded(stage.AddSection(title.Trim(), purpose.Trim(), guide).Path);
        // Told nothing, an agent keeps planning past the limit and spends its budget on rejections.
        return stage.SectionCount >= maxChapters
            ? $"{recorded} The chapter plan is now full ({maxChapters} of {maxChapters}). Do not propose more chapters; finish the overview."
            : recorded;
    }

    [Description("Count something at the analyzed commit, to state how many there are. path is a file: counts its lines that match pattern. " +
        "path is a folder, ending in /: counts the files below it whose path matches pattern. pattern is a regular expression, such as ^\\d+\\.\\s or \\.sql$.")]
    public async Task<string> CountMatches(string path, string pattern, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(pattern))
        {
            return "Not counted: path and pattern are both needed.";
        }

        try
        {
            if (await verifier.CountAsync(path, pattern, cancellationToken) is not { } count)
            {
                return $"Not counted: '{path}' is neither a file nor a folder at the analyzed commit.";
            }

            _counts.Add(count);
            return count.IsFolder
                ? $"{count.Count} file(s) below '{(count.Path.Length == 0 ? "the repository root" : count.Path)}' match."
                : $"{count.Count} line(s) of '{count.Path}' match{(count.Count == 0 ? "" : $", within lines {count.Lines}")}. Make sure that each of them is one of what you count, and nothing else is.";
        }
        catch (ArgumentException ex)
        {
            return $"Not counted: that pattern cannot be used ({ex.Message}).";
        }
    }

    [Description("Propose one claim. topic is a short, stable name for what it is about; when you restate a claim of the earlier version, its key (clm.…) is the topic. " +
        "Fact = read directly from code (cite Code). History = what the commit history shows (cite Commit, PullRequest or Issue). " +
        "Assessment = your interpretation; cite the claims it interprets and use Low confidence.")]
    public async Task<string> ProposeClaim(
        string topic, ClaimTier tier, string statement, ClaimConfidence confidence, ProposedEvidence[] evidence, CancellationToken cancellationToken = default)
    {
        if (StuckReason is not null)
        {
            return PassClosed;
        }

        if (string.IsNullOrWhiteSpace(topic))
        {
            return Reject(RejectionReason.InvalidElement, "A claim needs a topic.");
        }

        var key = earlier?.ClaimKey(topic, statement) ?? ModelIds.SynthesizedClaim(topic);
        if (stage.FindClaim(key) is not null)
        {
            return Reject(RejectionReason.DuplicateTopic, $"Topic '{topic}' is already used by {key}; cite it instead or choose another topic.");
        }

        if (!string.IsNullOrWhiteSpace(statement) && stage.FindClaimByStatement(statement) is { } same)
        {
            return Reject(RejectionReason.DuplicateTopic, $"Another claim already says exactly this ({same.Key}); cite it instead of stating it again.");
        }

        var claim = new ClaimPayload(key, tier, statement.Trim(), [.. evidence.Select(ToPayload)], confidence, ClaimOrigin.Synthesized);
        if (DraftRules.CheckClaim(claim, stage.FindClaim) is { Accepted: false } rule)
        {
            return Reject(rule, shape: EvidenceShape(evidence));
        }

        var verified = new List<EvidencePayload>(claim.Evidence.Count);
        foreach (var e in claim.Evidence)
        {
            var (verdict, normalized) = await verifier.VerifyAsync(e, cancellationToken);
            if (!verdict.Accepted)
            {
                return Reject(verdict, shape: EvidenceShape(evidence));
            }

            verified.Add(normalized);
        }

        if (AskToRewrite(key, [statement]) is { } rewrite)
        {
            return rewrite;
        }

        claim = claim with { Evidence = verified };
        bool IsCounted(string file, int n) => _counts.Exists(c => c.Count == n && c.Covers(file));
        if (claim.Confidence == ClaimConfidence.High && DraftRules.UncountedIn(claim, IsCounted) is { } uncounted && _sentBack.Add($"count {key}"))
        {
            return $"Not recorded yet: the statement says {uncounted}, which is neither in the text you quote nor counted. Count it with CountMatches in a file you cite, or in a folder that file is in, and "
                + "propose the claim again with the right number; or leave the number out.";
        }

        var capped = DraftRules.CapConfidence(claim, stage.FindClaim, IsCounted);
        stage.AddClaim(capped);
        return capped.Confidence == claim.Confidence
            ? Recorded(key)
            : $"Recorded as {key}. Confidence lowered to {capped.Confidence}: it cites a less certain claim, or states a count that CountMatches did not return for a file it cites.";
    }

    [Description("Record a goal or limit of the project as a whole, one that is not in the model yet. A rule that one part keeps is an invariant, and how something was built is a decision; neither is an intent. source is Document when the repository says it, Inferred when you conclude it. " +
        "claimKeys must name at least one claim already recorded — propose the claim that shows the goal first, then cite its key here.")]
    public string ProposeIntent(string topic, string statement, IntentSource source, string[] claimKeys)
    {
        if (source == IntentSource.Developer || !Enum.IsDefined(source))
        {
            return Reject(RejectionReason.Unsupported, "Developer intents come from the developer, not from an analysis; use Document or Inferred.");
        }

        var full = $"The model has its {DraftRules.MaxIntents} intents. Propose no more of them{(stage.Section is null ? " and no claims for them; finish the overview" : "")}.";
        if (stage.IntentCount >= DraftRules.MaxIntents)
        {
            return Reject(RejectionReason.IntentLimit, full);
        }

        var answer = AddElement(ModelIds.IntentPrefix, topic, statement, claimKeys, OutlineBlockKind.Intent,
            id => stage.AddIntent(new IntentPayload(id, statement.Trim(), source, claimKeys)));
        return stage.IntentCount >= DraftRules.MaxIntents ? $"{answer} {full}" : answer;
    }

    [Description("Say what an existing component is responsible for, backed by claims. componentId is one of the component ids you were given.")]
    public string DescribeComponent(string componentId, string responsibility, string[] claimKeys)
    {
        if (!stage.HasComponent(componentId))
        {
            return Reject(RejectionReason.UnresolvedReference, $"Component '{componentId}' is not in the model.");
        }

        if (string.IsNullOrWhiteSpace(responsibility))
        {
            return Reject(RejectionReason.InvalidElement, "The responsibility is empty.");
        }

        if (DraftRules.CheckClaimRefs(claimKeys, stage.FindClaim) is { Accepted: false } refs)
        {
            return Reject(refs);
        }

        if (AskToRewrite(componentId, [responsibility]) is { } rewrite)
        {
            return rewrite;
        }

        stage.DescribeComponent(componentId, responsibility.Trim(), claimKeys);
        return Recorded(componentId);
    }

    [Description("Record a runtime path as ordered steps. Each step cites the claim that shows it and, where it applies, the component it runs in.")]
    public string ProposeFlow(string topic, string name, ProposedFlowStep[] steps, string[] claimKeys)
    {
        if (steps.Length == 0)
        {
            return Reject(RejectionReason.InvalidElement, "A flow needs at least one step.");
        }

        if (steps.FirstOrDefault(s => s.ComponentId is { } c && !stage.HasComponent(c)) is { } badComponent)
        {
            return Reject(RejectionReason.UnresolvedReference, $"Component '{badComponent.ComponentId}' is not in the model.");
        }

        if (steps.FirstOrDefault(s => stage.FindClaim(s.ClaimKey) is null) is { } badClaim)
        {
            return Reject(RejectionReason.UnresolvedReference, $"Claim '{badClaim.ClaimKey}' is not in the model.");
        }

        return AddElement(ModelIds.FlowPrefix, topic, name, claimKeys, OutlineBlockKind.Flow,
            id => stage.AddFlow(new FlowPayload(id, name.Trim(), [.. steps.Select(s => new FlowStepPayload(s.ComponentId, s.ClaimKey))], claimKeys)));
    }

    [Description("Record something that must not break — a contract, a data ownership rule, a security boundary, a concurrency rule. kind is a short label for which.")]
    public string ProposeInvariant(string topic, string statement, string kind, string[] appliesTo, string[] claimKeys)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return Reject(RejectionReason.InvalidElement, "An invariant needs a kind.");
        }

        if (appliesTo.FirstOrDefault(c => !stage.HasComponent(c)) is { } bad)
        {
            return Reject(RejectionReason.UnresolvedReference, $"Component '{bad}' is not in the model.");
        }

        return AddElement(ModelIds.InvariantPrefix, topic, statement, claimKeys, OutlineBlockKind.Invariant,
            id => stage.AddInvariant(new InvariantPayload(id, statement.Trim(), kind.Trim(), appliesTo, claimKeys)));
    }

    [Description("Record a recurring design structure and the components it appears in.")]
    public string ProposePattern(string topic, string name, string[] appliesTo, string[] claimKeys)
    {
        if (appliesTo.FirstOrDefault(c => !stage.HasComponent(c)) is { } bad)
        {
            return Reject(RejectionReason.UnresolvedReference, $"Component '{bad}' is not in the model.");
        }

        return AddElement(ModelIds.PatternPrefix, topic, name, claimKeys, OutlineBlockKind.Pattern,
            id => stage.AddPattern(new PatternPayload(id, name.Trim(), appliesTo, claimKeys)));
    }

    [Description("Record a structural decision. rationale is 'unrecorded' unless a History claim you cite shows the reason; never infer a reason.")]
    public string ProposeDecision(string topic, string summary, string[] alternatives, string rationale, string[] claimKeys)
    {
        if (DraftRules.CheckDecision(rationale.Trim(), claimKeys, stage.FindClaim) is { Accepted: false } rule)
        {
            return Reject(rule);
        }

        return AddElement(ModelIds.DecisionPrefix, topic, summary, claimKeys, OutlineBlockKind.Decision,
            id => stage.AddDecision(new DecisionPayload(id, summary.Trim(), alternatives, rationale.Trim(), claimKeys)));
    }

    [Description("Place a model element in this chapter, in reading order. kind is Claim, Component, Pattern, Decision, Intent, Flow, Invariant or Map; " +
        "reference is its id or key (for Map: '*' for the whole structure, or a component id for it and its neighbours).")]
    public string AddBlock(OutlineBlockKind kind, string reference)
    {
        if (stage.Section is null)
        {
            return Reject(RejectionReason.Unsupported, "Blocks are placed while writing a chapter, not while planning.");
        }

        var block = new OutlineBlockPayload(kind, reference);
        if (DraftRules.CheckBlock(block, stage.HasElement) is { Accepted: false } rule)
        {
            return Reject(rule);
        }

        stage.AddBlock(block);
        return Recorded(reference);
    }

    [Description("Set this chapter's owner summary: 3 to 5 claims, in plain language, that tell a non-programmer what the chapter says.")]
    public string SetOwnerSummary(string[] claimKeys)
    {
        if (stage.Section is null)
        {
            return Reject(RejectionReason.Unsupported, "An owner summary belongs to a chapter.");
        }

        if (DraftRules.CheckClaimRefs(claimKeys, stage.FindClaim) is { Accepted: false } refs)
        {
            return Reject(refs);
        }

        stage.SetOwnerSummary(claimKeys);
        return Recorded(stage.Section.Path);
    }

    public IReadOnlyList<AIFunction> ForOverview() => [Tool(ProposeChapter), Tool(CountMatches), Tool(ProposeClaim), Tool(ProposeIntent)];

    public IReadOnlyList<AIFunction> ForChapter() =>
    [
        Tool(CountMatches), Tool(ProposeClaim), Tool(ProposeIntent), Tool(DescribeComponent), Tool(ProposeFlow), Tool(ProposeInvariant),
        Tool(ProposePattern), Tool(ProposeDecision), Tool(AddBlock), Tool(SetOwnerSummary),
    ];

    private string AddElement(string prefix, string topic, string text, string[] claimKeys, OutlineBlockKind kind, Action<string> add, [CallerMemberName] string tool = "")
    {
        if (string.IsNullOrWhiteSpace(topic) || string.IsNullOrWhiteSpace(text))
        {
            return Reject(RejectionReason.InvalidElement, "A topic and a name or statement are required.", tool);
        }

        var kept = earlier?.ElementId(kind, topic, text);
        var id = kept ?? ModelIds.Element(prefix, topic);
        if (stage.HasElement(kind, id))
        {
            return Reject(RejectionReason.DuplicateTopic, $"Topic '{topic}' is already used by {id}.", tool);
        }

        if (stage.FindElementByText(kind, text) is { } same)
        {
            return Reject(RejectionReason.DuplicateTopic, $"{same} already says exactly this; refer to it instead of stating it again.", tool);
        }

        if (DraftRules.CheckClaimRefs(claimKeys, stage.FindClaim) is { Accepted: false } refs)
        {
            return Reject(refs, tool);
        }

        if (AskToRewrite(id, [text], tool) is { } rewrite)
        {
            return rewrite;
        }

        if (kept is null && earlier?.ElementsLeft(kind, stage.HasElement).ToList() is { Count: > 0 } left && _sentBack.Add($"{tool} earlier"))
        {
            return $"Not recorded yet: the earlier version has these. If this is one of them, propose it with that id as the topic; if it is a new one, propose it again as it is.\n{string.Join('\n', left)}";
        }

        add(id);
        return Recorded(id);
    }

    private static AIFunction Tool(Delegate method) =>
        AIFunctionFactory.Create(method, new AIFunctionFactoryOptions { SerializerOptions = ToolJson, JsonSchemaCreateOptions = ToolSchema });

    // Code evidence always needs a path and a symbol, and a schema cannot say "required when kind is
    // Code" in a way every model follows, so both are required of all evidence and empty where they
    // do not apply. Only the schema says so: a call without them still binds, and is then answered
    // by the rules with what is missing.
    private static readonly AIJsonSchemaCreateOptions ToolSchema = new()
    {
        TransformSchemaNode = (context, node) =>
        {
            if (context.TypeInfo.Type != typeof(ProposedEvidence) || node is not JsonObject evidence || evidence["properties"] is not JsonObject properties)
            {
                return node;
            }

            foreach (var field in new[] { "path", "symbol" })
            {
                var property = properties[field]!.AsObject();
                property["type"] = "string";
                property.Remove("default");
            }

            evidence["required"] = new JsonArray("kind", "path", "symbol");
            return evidence;
        },
    };

    private static EvidencePayload ToPayload(ProposedEvidence e) =>
        new(Enum.Parse<EvidenceKind>(e.Kind.ToString()), e.Path, e.Symbol, e.Lines, e.Sha, e.Url, ClaimKey: e.ClaimKey);

    private string Recorded(string id)
    {
        _lastRejection = null;
        _rejectionsInARow = 0;
        return $"Recorded as {id}.";
    }

    /// <summary>Sends an otherwise acceptable proposal back for words of another language in it, twice: the
    /// next attempt is taken as it comes, since what it says matters more than a stray word.</summary>
    private string? AskToRewrite(string about, string[] texts, [CallerMemberName] string tool = "")
    {
        var found = ForeignScript.In(language, texts);
        var english = ForeignScript.IsEnglish(language, texts);
        if ((found.Count == 0 && !english) || !(_sentBack.Add($"{tool} {about}") || _sentBack.Add($"{tool} {about} again")))
        {
            return null;
        }

        logger?.LogInformation("{Tool} proposal sent back for words that are not Korean", tool);
        if (english)
        {
            return "Not recorded yet: the text is in English, and this manual is written in Korean. Send the same proposal again in Korean, and write every one after it in Korean too. Code identifiers, paths and quoted text stay as they are.";
        }

        return $"Not recorded yet: the text has words that are not Korean ({string.Join(", ", found)}). Send the same proposal again with those words in Korean. A name quoted from the repository belongs in quotation marks.";
    }

    private const string PassClosed =
        "Rejected: this pass is closed because proposals kept being rejected for the same reason. Stop proposing and finish.";

    /// <summary>Which fields of each piece of evidence were filled in — never their values, which may
    /// quote the repository. Tells a missing field from one filled in under the wrong name.</summary>
    private static string EvidenceShape(ProposedEvidence[] evidence) =>
        string.Join("; ", evidence.Select((e, i) =>
            $"[{i}] {e.Kind}: path={Presence(e.Path)} symbol={Presence(e.Symbol)} lines={Presence(e.Lines)} sha={Presence(e.Sha)} url={Presence(e.Url)} claimKey={Presence(e.ClaimKey)}"));

    private static string Presence(string? value) => string.IsNullOrWhiteSpace(value) ? "empty" : "set";

    private string Reject(Verdict verdict, [CallerMemberName] string tool = "", string? shape = null) => Reject(verdict.Reason!, verdict.Message, tool, verdict.Cause, shape);

    private string Reject(string reason, string message, [CallerMemberName] string tool = "", string? cause = null, string? shape = null)
    {
        stage.Draft.Reject(reason);
        if (logger is not null)
        {
            // A message that may quote the repository is not logged; its fixed cause is.
            var echoesRepository = reason is RejectionReason.EvidenceNotFound or RejectionReason.UnresolvedReference or RejectionReason.DuplicateTopic;
            logger.LogInformation("{Tool} proposal rejected — {Reason}: {Detail}{Shape}", tool, reason, echoesRepository ? cause ?? "(detail withheld)" : message,
                shape is null ? "" : $" (fields {shape})");
        }

        // Calls the agent sends together in one round are answered together: a later one in the
        // same round is not a repeat, since the agent had not yet seen the first answer.
        var round = FunctionInvokingChatClient.CurrentContext?.Iteration;
        _rejectionsInARow = _lastRejection is var (lastTool, lastReason, lastRound) && (lastTool, lastReason) == (tool, reason)
            ? (round is not null && round == lastRound ? _rejectionsInARow : _rejectionsInARow + 1)
            : 1;
        _lastRejection = (tool, reason, round);
        if (_rejectionsInARow >= stuckAfter && StuckReason is null)
        {
            StuckReason = $"stopped after {_rejectionsInARow} rejections in a row from {tool} for {reason}";
            logger?.LogWarning("Analysis pass given up — {Reason}", StuckReason);
            OnStuck?.Invoke();
        }

        if (reason == RejectionReason.MissingLocator && message.StartsWith("Evidence", StringComparison.Ordinal) && message.Contains("(Code)", StringComparison.Ordinal))
        {
            message += CodeEvidenceExample;
        }

        // Told only what is wrong, an agent has resent the same proposal many times over.
        return _rejectionsInARow < 2
            ? $"Rejected: {message}"
            : $"Rejected: {message} This is rejection {_rejectionsInARow} in a row for the same reason: change what this message names, or drop the proposal and go on.";
    }

    private static JsonSerializerOptions CreateToolJson()
    {
        var options = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions);
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly();
        return options;
    }
}
