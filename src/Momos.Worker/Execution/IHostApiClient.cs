namespace Momos.Worker.Execution;

/// <summary>Worker-side client for the subset of the Host API the pull loop needs.</summary>
public interface IHostApiClient
{
    /// <summary>Atomically claims the oldest Pending inspection request, or a result with a null
    /// Request if none is pending or this Worker's protocol version is no longer supported.</summary>
    Task<ClaimNextResult> ClaimNextAsync(CancellationToken cancellationToken);

    Task<ProjectInfo> GetProjectAsync(Guid projectId, CancellationToken cancellationToken);

    /// <summary>The project's latest model, or null when it has none or this Host does not show it to Workers.</summary>
    Task<EarlierModelPayload?> GetModelAsync(Guid projectId, CancellationToken cancellationToken);

    /// <exception cref="ClaimLostException">The request is no longer this Worker's; so for every completion.</exception>
    Task SubmitReportAsync(ClaimedInspectionRequest request, IReadOnlyList<FindingPayload> findings, IReadOnlyList<ToolCallPayload> toolCalls, string? incompleteReason, CancellationToken cancellationToken);

    /// <summary>Completes a claimed analysis request with the project model extracted from it —
    /// the analysis counterpart of <see cref="SubmitReportAsync"/>.</summary>
    Task SubmitModelAsync(ClaimedInspectionRequest request, ProjectModelPayload model, CancellationToken cancellationToken);

    /// <summary>Completes a claimed static quality request.</summary>
    Task SubmitExamResultsAsync(ClaimedInspectionRequest request, ExamResultsPayload results, CancellationToken cancellationToken);

    /// <summary>Tells the Host which commit this Worker checked out for a request, and gets the one to read: another
    /// program of the same checkup may have settled it already.</summary>
    Task<string> SettleCommitAsync(ClaimedInspectionRequest request, string checkedOut, CancellationToken cancellationToken);

    Task SubmitFailureAsync(ClaimedInspectionRequest request, string reason, FailureCause cause, IReadOnlyList<ToolCallPayload> toolCalls, CancellationToken cancellationToken);

    /// <summary>Renews the claim on a request this Worker is still running. False when the request is no
    /// longer this Worker's: it ended, was handed out again, or is unknown to this Host.</summary>
    Task<bool> HeartbeatAsync(ClaimedInspectionRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> QueryKnowledgeAsync(Guid projectId, string query, CancellationToken cancellationToken);
}

/// <summary>Host refused a result because the request is no longer this Worker's to end.</summary>
public sealed class ClaimLostException(string message) : Exception(message);

/// <summary>What this Worker can reach that another may not. Host hands a request to the Worker that is
/// best placed for it.</summary>
/// <param name="Repositories">Repositories, or owners when ending in a slash, it has a credential for.</param>
/// <param name="Origins">Origins it may open in a browser.</param>
public sealed record WorkerCapabilities(IReadOnlyList<string> Repositories, IReadOnlyList<string> Origins);
