using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Momos.Worker.Execution;

public sealed class HostApiClient(HttpClient httpClient, WorkerCapabilities capabilities) : IHostApiClient
{
    // Mirrors the Host's ConfigureHttpJsonOptions (Momos.Host/Program.cs) — separate
    // deployable, so this converter is a local copy rather than a shared reference
    // (same reasoning as the duplicated enums in HostApiContracts.cs).
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<ClaimNextResult> ClaimNextAsync(CancellationToken cancellationToken)
    {
        var response = await httpClient.PostAsJsonAsync(
            "/inspection-requests/claim-next",
            new ClaimNextRequest(
                WorkerVersionInfo.ProtocolVersion, WorkerVersionInfo.Version, capabilities.Repositories, capabilities.Origins),
            JsonOptions,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ClaimNextResult>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("Host returned an empty body for claim-next.");
    }

    public async Task<ProjectInfo> GetProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = await httpClient.GetFromJsonAsync<ProjectInfo>($"/projects/{projectId}", JsonOptions, cancellationToken);
        return project ?? throw new InvalidOperationException($"Host returned an empty body for project {projectId}.");
    }

    public async Task<EarlierModelPayload?> GetModelAsync(Guid projectId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"/projects/{projectId}/model", cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<EarlierModelPayload>(JsonOptions, cancellationToken);
    }

    public async Task SubmitReportAsync(ClaimedInspectionRequest request, IReadOnlyList<FindingPayload> findings, IReadOnlyList<ToolCallPayload> toolCalls, string? incompleteReason, CancellationToken cancellationToken)
    {
        var response = await httpClient.PostAsJsonAsync(
            $"/inspection-requests/{request.Id}/report?claim={request.Claim}", new SubmitReportRequest(findings, toolCalls, incompleteReason), JsonOptions, cancellationToken);
        await EnsureAcceptedAsync(response, cancellationToken);
    }

    public async Task SubmitModelAsync(ClaimedInspectionRequest request, ProjectModelPayload model, CancellationToken cancellationToken)
    {
        var response = await httpClient.PostAsJsonAsync(
            $"/analysis-requests/{request.Id}/model?claim={request.Claim}", model, JsonOptions, cancellationToken);
        await EnsureAcceptedAsync(response, cancellationToken);
    }

    public async Task SubmitExamResultsAsync(ClaimedInspectionRequest request, ExamResultsPayload results, CancellationToken cancellationToken)
    {
        var response = await httpClient.PostAsJsonAsync(
            $"/exam-requests/{request.Id}/results?claim={request.Claim}", results, JsonOptions, cancellationToken);
        await EnsureAcceptedAsync(response, cancellationToken);
    }

    public async Task<string> SettleCommitAsync(ClaimedInspectionRequest request, string checkedOut, CancellationToken cancellationToken)
    {
        var response = await httpClient.PostAsJsonAsync(
            $"/inspection-requests/{request.Id}/commit?claim={request.Claim}", new RequestCommit(checkedOut), JsonOptions, cancellationToken);
        await EnsureAcceptedAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<RequestCommit>(JsonOptions, cancellationToken))?.Commit
            ?? throw new InvalidOperationException("Host returned an empty body for the request's commit.");
    }

    public async Task SubmitFailureAsync(ClaimedInspectionRequest request, string reason, FailureCause cause, IReadOnlyList<ToolCallPayload> toolCalls, CancellationToken cancellationToken)
    {
        var response = await httpClient.PostAsJsonAsync(
            $"/inspection-requests/{request.Id}/fail?claim={request.Claim}", new SubmitFailureRequest(reason, toolCalls, cause), JsonOptions, cancellationToken);
        await EnsureAcceptedAsync(response, cancellationToken);
    }

    public async Task<bool> HeartbeatAsync(ClaimedInspectionRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/inspection-requests/{request.Id}/heartbeat?claim={request.Claim}", content: null, cancellationToken);
        if (response.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }

        response.EnsureSuccessStatusCode();
        return true;
    }

    private static async Task EnsureAcceptedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            throw new ClaimLostException(await response.Content.ReadAsStringAsync(cancellationToken));
        }

        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<string>> QueryKnowledgeAsync(Guid projectId, string query, CancellationToken cancellationToken)
    {
        var response = await httpClient.PostAsJsonAsync(
            $"/projects/{projectId}/knowledge/query", new QueryKnowledgeRequest(query), JsonOptions, cancellationToken);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<QueryKnowledgeResponse>(JsonOptions, cancellationToken);
        return result?.Snippets.Select(s => s.Content).ToList() ?? [];
    }
}
