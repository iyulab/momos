using System.Net.Http;
using Momos.Worker.Execution;

namespace Momos.Worker.Tests.Execution;

/// <summary>Records what <see cref="Momos.Worker.Execution.PullExecutionBackgroundService"/> submits, and signals when an outcome (report, model or failure) lands.</summary>
internal sealed class FakeHostApiClient(
    IReadOnlyList<ClaimedInspectionRequest> claims,
    bool getProjectThrows = false,
    int claimNextThrowsForFirstNCalls = 0,
    int claimNextThrowsCanceledForFirstNCalls = 0,
    string? repositoryUrl = null,
    int updateRequiredForFirstNCalls = 0,
    string? recommendedWorkerVersion = null,
    IReadOnlyList<string>? queryKnowledgeResult = null,
    bool queryKnowledgeThrows = false) : IHostApiClient
{
    private int _claimIndex;
    private int _claimCallCount;
    private readonly TaskCompletionSource _outcomeReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string? DeploymentUrl { get; init; }

    public List<SubmitReportRequest> SubmittedReports { get; } = [];
    public List<(Guid Id, string Reason, FailureCause Cause, IReadOnlyList<ToolCallPayload> ToolCalls)> SubmittedFailures { get; } = [];
    public List<(Guid Id, ProjectModelPayload Model)> SubmittedModels { get; } = [];

    /// <summary>Total <see cref="ClaimNextAsync"/> calls so far, successful or throwing — lets a test condition-wait on the pull loop having reached a given iteration instead of sleeping an arbitrary duration.</summary>
    public int ClaimCallCount => _claimCallCount;

    public Task<ClaimNextResult> ClaimNextAsync(CancellationToken cancellationToken)
    {
        _claimCallCount++;
        if (_claimCallCount <= claimNextThrowsForFirstNCalls)
        {
            throw new HttpRequestException("connection refused");
        }

        if (_claimCallCount <= claimNextThrowsCanceledForFirstNCalls)
        {
            // Simulates an HttpClient.Timeout expiring mid-request: a TaskCanceledException
            // (an OperationCanceledException) unrelated to the loop's own stoppingToken —
            // it must be treated as a transient failure, not as a shutdown signal.
            throw new TaskCanceledException("simulated HttpClient timeout");
        }

        if (_claimCallCount <= updateRequiredForFirstNCalls)
        {
            return Task.FromResult(new ClaimNextResult(Request: null, UpdateRequired: true, recommendedWorkerVersion));
        }

        var request = _claimIndex < claims.Count ? claims[_claimIndex++] : null;
        return Task.FromResult(new ClaimNextResult(request, UpdateRequired: false, recommendedWorkerVersion));
    }

    public Task<ProjectInfo> GetProjectAsync(Guid projectId, CancellationToken cancellationToken) =>
        getProjectThrows
            ? throw new InvalidOperationException("boom")
            : Task.FromResult(new ProjectInfo(projectId, "acme", repositoryUrl, DeploymentUrl, "purpose", "vision", "scope"));

    /// <summary>The model Host already has; null has none.</summary>
    public EarlierModelPayload? EarlierModel { get; init; }

    public bool GetModelThrows { get; init; }

    public Task<EarlierModelPayload?> GetModelAsync(Guid projectId, CancellationToken cancellationToken) =>
        GetModelThrows ? throw new HttpRequestException("simulated Host failure") : Task.FromResult(EarlierModel);

    public Task SubmitReportAsync(ClaimedInspectionRequest request, IReadOnlyList<FindingPayload> findings, IReadOnlyList<ToolCallPayload> toolCalls, string? incompleteReason, CancellationToken cancellationToken)
    {
        SubmittedReports.Add(new SubmitReportRequest(findings, toolCalls, incompleteReason));
        _outcomeReceived.TrySetResult();
        return Task.CompletedTask;
    }

    public Task SubmitModelAsync(ClaimedInspectionRequest request, ProjectModelPayload model, CancellationToken cancellationToken)
    {
        SubmittedModels.Add((request.Id, model));
        _outcomeReceived.TrySetResult();
        return Task.CompletedTask;
    }

    public List<(Guid Id, ExamResultsPayload Results)> SubmittedExamResults { get; } = [];

    public Task SubmitExamResultsAsync(ClaimedInspectionRequest request, ExamResultsPayload results, CancellationToken cancellationToken)
    {
        SubmittedExamResults.Add((request.Id, results));
        _outcomeReceived.TrySetResult();
        return Task.CompletedTask;
    }

    /// <summary>The commit Host answers with; null answers with the one it is told.</summary>
    public string? SettledCommit { get; init; }

    public Task<string> SettleCommitAsync(ClaimedInspectionRequest request, string checkedOut, CancellationToken cancellationToken) =>
        Task.FromResult(SettledCommit ?? checkedOut);

    public Task SubmitFailureAsync(ClaimedInspectionRequest request, string reason, FailureCause cause, IReadOnlyList<ToolCallPayload> toolCalls, CancellationToken cancellationToken)
    {
        SubmittedFailures.Add((request.Id, reason, cause, toolCalls));
        _outcomeReceived.TrySetResult();
        return Task.CompletedTask;
    }

    public Task WaitForOutcomeAsync(TimeSpan timeout) => _outcomeReceived.Task.WaitAsync(timeout);

    /// <summary>The requests this Worker renewed, in order; <see cref="HeartbeatAnswer"/> is what Host says.</summary>
    public List<Guid> Heartbeats { get; } = [];

    public bool HeartbeatAnswer { get; init; } = true;

    public Task<bool> HeartbeatAsync(ClaimedInspectionRequest request, CancellationToken cancellationToken)
    {
        lock (Heartbeats)
        {
            Heartbeats.Add(request.Id);
        }

        return Task.FromResult(HeartbeatAnswer);
    }

    public Task<IReadOnlyList<string>> QueryKnowledgeAsync(Guid projectId, string query, CancellationToken cancellationToken) =>
        queryKnowledgeThrows
            ? throw new HttpRequestException("simulated Host query failure")
            : Task.FromResult(queryKnowledgeResult ?? []);
}
