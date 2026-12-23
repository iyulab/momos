namespace Momos.Host.Domain;

public enum InspectionRequestStatus
{
    Pending,
    Running,
    Completed,
    Failed,
}

/// <summary>
/// Who can do something about a failed request, as far as Momos knows it — a fact about the failure,
/// never a guess from its text: what is not known stays <see cref="Unclassified"/>.
/// </summary>
public enum FailureCause
{
    Unclassified,

    /// <summary>The Worker's machine or something it depends on: the sandbox runtime, the network,
    /// the model endpoint, a Worker that stopped. The same request may succeed later.</summary>
    Environment,

    /// <summary>Something the Worker is not allowed to do: run without isolation, or read a
    /// repository with credentials its operator has not given it.</summary>
    SandboxPolicy,

    /// <summary>What the request points at: a commit, tag or branch the repository does not have.</summary>
    TargetRepository,
}

/// <summary>
/// What a claimed request asks a Worker to do. All kinds share one queue — claim-next's
/// compare-and-swap, reclaim lease, worker auth and protocol gate don't depend on the kind —
/// but each kind has its own completion contract (an inspection report, a project model, or exam results).
/// </summary>
public enum InspectionRequestKind
{
    Inspection,
    Analysis,

    /// <summary>The static quality exam of a checkup.</summary>
    StaticQuality,
}

/// <summary>
/// A single, lightweight trigger for one inspection run against a <see cref="Project"/>.
/// </summary>
public sealed class InspectionRequest
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid ProjectId { get; set; }
    public InspectionRequestKind Kind { get; init; } = InspectionRequestKind.Inspection;
    public string? Focus { get; set; }

    /// <summary>
    /// Git ref (commit SHA, tag, branch) to check out after cloning <see cref="Project.RepositoryUrl"/>,
    /// instead of whatever the clone's default branch resolves to. Lives on the request, not the
    /// project — pinning is a per-run concern (e.g. re-running an inspection against the exact
    /// commit a known defect was reproduced at), while <see cref="Project"/> is a stable declaration
    /// that changes rarely.
    /// </summary>
    public string? CommitRef { get; set; }

    /// <summary>The language the language model writes in. When empty, English — for requests that
    /// are not part of a checkup and for requests submitted before the field existed.</summary>
    public string? Language { get; init; }

    public DateTimeOffset SubmittedAt { get; init; } = DateTimeOffset.UtcNow;
    public InspectionRequestStatus Status { get; set; } = InspectionRequestStatus.Pending;
    public string? FailureReason { get; set; }

    /// <summary>Null unless the request failed, and on requests that failed before causes were recorded.</summary>
    public FailureCause? FailureCause { get; set; }

    /// <summary>
    /// When claim-next last transitioned this request to <see cref="InspectionRequestStatus.Running"/>,
    /// or when the Worker last renewed that claim with a heartbeat. Null until first claimed. Used to
    /// reclaim a request whose worker went away mid-run (see claim-next's ReclaimTimeout) — not a
    /// general last-activity timestamp.
    /// </summary>
    public DateTimeOffset? ClaimedAt { get; set; }

    /// <summary>How many times claim-next has handed this request to a Worker. A request whose
    /// Worker keeps stopping would otherwise be reclaimed for ever; past
    /// <c>InspectionClaimOptions.MaxClaims</c> it is failed instead.</summary>
    public int ClaimCount { get; set; }

    /// <summary>The Worker that holds or last held the request, by the name of its key. Together with
    /// <see cref="ClaimCount"/> it says whose results count. Null until first claimed, and on requests
    /// claimed before it was recorded.</summary>
    public string? ClaimedBy { get; set; }

    /// <summary>Every tool call the agent loop made while running this request, regardless of
    /// whether the run ended in an <see cref="InspectionReport"/> or a failure.</summary>
    public ICollection<ToolCall> ToolCalls { get; init; } = new List<ToolCall>();
}
