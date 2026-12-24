using System.Net;
using System.Net.Http.Json;
using Momos.Host.Contracts;
using Momos.Host.Domain;

namespace Momos.Host.Tests.Endpoints;

public sealed class AnalysisRequestEndpointsTests(MomosHostFactory factory) : IClassFixture<MomosHostFactory>
{
    private static readonly ClaimNextRequest ClaimNextAsCurrentWorker = new(ProtocolVersion: TestProtocol.Current, WorkerVersion: "0.1.0");
    private readonly HttpClient _client = factory.CreateAuthorizedClient();

    private async Task<Guid> CreateProjectAsync(string? repositoryUrl = "https://example.invalid/acme.git")
    {
        var response = await _client.PostAsJsonAsync("/projects",
            new CreateProjectRequest("acme-analysis", repositoryUrl, null, "purpose", "vision", "scope"));
        return (await response.Content.ReadFromJsonAsync<ProjectResponse>())!.Id;
    }

    [Fact]
    public async Task Create_ForAProjectWithARepository_Returns201WithAnalysisKind()
    {
        var projectId = await CreateProjectAsync();

        var response = await _client.PostAsJsonAsync($"/projects/{projectId}/analysis-requests", new CreateAnalysisRequestRequest(null), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<InspectionRequestResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(InspectionRequestKind.Analysis, body!.Kind);
        Assert.Equal(InspectionRequestStatus.Pending, body.Status);
        Assert.Equal($"/analysis-requests/{body.Id}", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Create_WithoutABody_Returns201()
    {
        // commitRef is the only field and it is optional, so a caller can reasonably send no body.
        var projectId = await CreateProjectAsync();

        var response = await _client.PostAsync($"/projects/{projectId}/analysis-requests", content: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<InspectionRequestResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(body!.CommitRef);
    }

    [Fact]
    public async Task Create_ForAProjectWithoutARepository_Returns400()
    {
        var projectId = await CreateProjectAsync(repositoryUrl: null);

        var response = await _client.PostAsJsonAsync($"/projects/{projectId}/analysis-requests", new CreateAnalysisRequestRequest(null), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_ForAMissingProject_Returns404()
    {
        var response = await _client.PostAsJsonAsync($"/projects/{Guid.NewGuid()}/analysis-requests", new CreateAnalysisRequestRequest(null), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Get_ForAnInspectionKindRequest_Returns404()
    {
        var projectId = await CreateProjectAsync();
        var created = await _client.PostAsJsonAsync($"/projects/{projectId}/inspection-requests", new CreateInspectionRequestRequest(null, null), cancellationToken: TestContext.Current.CancellationToken);
        var inspection = await created.Content.ReadFromJsonAsync<InspectionRequestResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);

        var response = await _client.GetAsync($"/analysis-requests/{inspection!.Id}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(InspectionRequestKind.Inspection, inspection.Kind);
    }

    [Fact]
    public async Task ClaimNext_HandsOutAnAnalysisRequestWithItsKind()
    {
        // Drain whatever other tests in this shared fixture left pending.
        while ((await (await _client.PostAsJsonAsync("/inspection-requests/claim-next", ClaimNextAsCurrentWorker, cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<ClaimNextResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.Request is not null)
        {
        }

        var projectId = await CreateProjectAsync();
        await _client.PostAsJsonAsync($"/projects/{projectId}/analysis-requests", new CreateAnalysisRequestRequest("abc123"), cancellationToken: TestContext.Current.CancellationToken);

        var claim = await (await _client.PostAsJsonAsync("/inspection-requests/claim-next", ClaimNextAsCurrentWorker, cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<ClaimNextResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(InspectionRequestKind.Analysis, claim!.Request!.Kind);
        Assert.Equal("abc123", claim.Request.CommitRef);
    }

    [Fact]
    public async Task SubmitInspectionReport_ForAnAnalysisRequest_Returns409()
    {
        while ((await (await _client.PostAsJsonAsync("/inspection-requests/claim-next", ClaimNextAsCurrentWorker, cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<ClaimNextResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.Request is not null)
        {
        }

        var projectId = await CreateProjectAsync();
        await _client.PostAsJsonAsync($"/projects/{projectId}/analysis-requests", new CreateAnalysisRequestRequest(null), cancellationToken: TestContext.Current.CancellationToken);
        var claim = await (await _client.PostAsJsonAsync("/inspection-requests/claim-next", ClaimNextAsCurrentWorker, cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<ClaimNextResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);

        var response = await _client.PostAsJsonAsync($"/inspection-requests/{claim!.Request!.Id}/report", new SubmitInspectionReportRequest([], []), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task ClaimNext_WithProtocolVersion2_IsNowRefusedWithUpdateRequired()
    {
        var response = await _client.PostAsJsonAsync("/inspection-requests/claim-next", new ClaimNextRequest(ProtocolVersion: 2, WorkerVersion: "0.1.0"), cancellationToken: TestContext.Current.CancellationToken);

        var body = await response.Content.ReadFromJsonAsync<ClaimNextResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(body!.UpdateRequired);
        Assert.Null(body.Request);
    }
}
