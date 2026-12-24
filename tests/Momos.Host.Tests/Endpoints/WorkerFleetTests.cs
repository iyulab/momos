using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Time.Testing;
using Momos.Host.Contracts;
using Momos.Host.Domain;

namespace Momos.Host.Tests.Endpoints;

/// <summary>Several Workers on one Host: who gets which request, and whose word on it counts.</summary>
public sealed class WorkerFleetTests : IAsyncLifetime
{
    private const string PrivateRepository = "https://git.example.invalid/acme/shop.git";
    private const string DeployedApp = "https://shop.example.invalid/app";

    private static readonly string[] Owner = ["https://git.example.invalid/acme/"];
    private static readonly string[] Shop = ["https://shop.example.invalid"];

    private readonly FakeTimeProvider _time = new();
    private readonly MomosHostFactory _factory;
    private HttpClient _operator = null!;
    private HttpClient _first = null!;
    private HttpClient _second = null!;

    public WorkerFleetTests()
    {
        _factory = new MomosHostFactory { TimeProvider = _time, WorkerKeys = new() { ["first"] = "key-1", ["second"] = "key-2" } };
    }

    public async ValueTask InitializeAsync()
    {
        await _factory.InitializeAsync();
        _operator = _factory.CreateClientWithKey(RoleKeyHandler.OperatorKey);
        _first = _factory.CreateClientWithKey("key-1");
        _second = _factory.CreateClientWithKey("key-2");
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        _factory.Dispose();
    }

    private async Task<Guid> RequestAsync(string? repositoryUrl = null, string? deploymentUrl = null, bool analysis = false)
    {
        var created = await _operator.PostAsJsonAsync(
            "/projects", new CreateProjectRequest("acme", repositoryUrl, deploymentUrl, "purpose", "vision", "scope"));
        var project = (await created.Content.ReadFromJsonAsync<ProjectResponse>())!;
        var kind = analysis ? "analysis-requests" : "inspection-requests";
        var request = await _operator.PostAsJsonAsync($"/projects/{project.Id}/{kind}", new { });
        _time.Advance(TimeSpan.FromSeconds(1));
        return (await request.Content.ReadFromJsonAsync<InspectionRequestResponse>(TestJsonOptions.Value))!.Id;
    }

    private static async Task<InspectionRequestResponse?> ClaimAsync(
        HttpClient worker, string[]? repositories = null, string[]? origins = null, int? protocol = null)
    {
        var response = await worker.PostAsJsonAsync("/inspection-requests/claim-next", new ClaimNextRequest(protocol ?? TestProtocol.Current, "1.0.0", repositories, origins));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ClaimNextResponse>(TestJsonOptions.Value))!.Request;
    }

    private static Task<HttpResponseMessage> FailAsync(HttpClient worker, InspectionRequestResponse held) =>
        worker.PostAsJsonAsync($"/inspection-requests/{held.Id}/fail?claim={held.Claim}", new { reason = "boom", toolCalls = Array.Empty<object>() });

    private static async Task<HttpStatusCode> BeatAsync(HttpClient worker, InspectionRequestResponse held) =>
        (await worker.PostAsync($"/inspection-requests/{held.Id}/heartbeat?claim={held.Claim}", content: null)).StatusCode;

    private void LetClaimsGoStale() => _time.Advance(_factory.InspectionClaimReclaimTimeout + TimeSpan.FromSeconds(1));

    [Fact]
    public async Task ARequest_SaysWhichWorkerRanIt()
    {
        var id = await RequestAsync();

        var held = (await ClaimAsync(_second))!;
        await FailAsync(_second, held);

        var ended = await _operator.GetFromJsonAsync<InspectionRequestResponse>($"/inspection-requests/{id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(("second", 1, InspectionRequestStatus.Failed), (ended!.Worker, ended.Claim, ended.Status));
    }

    [Fact]
    public async Task AWorkerThatLostItsRequest_CanNeitherRenewNorEndIt()
    {
        var id = await RequestAsync();
        var lost = (await ClaimAsync(_first))!;
        LetClaimsGoStale();
        var held = (await ClaimAsync(_second))!;
        Assert.Equal((id, 2), (held.Id, held.Claim));

        Assert.Equal(HttpStatusCode.Conflict, await BeatAsync(_first, lost));
        Assert.Equal(HttpStatusCode.Conflict, (await FailAsync(_first, lost)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _first.PostAsJsonAsync($"/inspection-requests/{id}/report?claim={lost.Claim}", new { findings = Array.Empty<object>(), toolCalls = Array.Empty<object>() }, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        // The right number is not enough: it is the other Worker's.
        Assert.Equal(HttpStatusCode.Conflict, await BeatAsync(_first, held));

        Assert.Equal(HttpStatusCode.NoContent, await BeatAsync(_second, held));
        Assert.Equal(HttpStatusCode.OK, (await FailAsync(_second, held)).StatusCode);
    }

    [Fact]
    public async Task AnEarlierClaimOfTheSameWorker_DoesNotCountEither()
    {
        await RequestAsync(PrivateRepository, analysis: true);
        var before = (await ClaimAsync(_first))!;
        LetClaimsGoStale();
        var after = (await ClaimAsync(_first))!;

        Assert.Equal(HttpStatusCode.Conflict, (await _first.PostAsJsonAsync($"/analysis-requests/{before.Id}/model?claim={before.Claim}", ModelFixtures.ValidSubmission(), TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await _first.PostAsJsonAsync($"/analysis-requests/{after.Id}/model?claim={after.Claim}", ModelFixtures.ValidSubmission(), TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task ARequest_GoesToTheWorkerThatCanReachItsRepository_AndTheOtherGetsTheNext()
    {
        var needsCredential = await RequestAsync(PrivateRepository);
        var anyone = await RequestAsync("https://git.example.invalid/other/tool");
        Assert.Equal(needsCredential, (await ClaimAsync(_first, Owner))!.Id);
        await RequestAsync(PrivateRepository);

        Assert.Equal(anyone, (await ClaimAsync(_second))!.Id);
        Assert.Null(await ClaimAsync(_second));
        Assert.NotNull(await ClaimAsync(_first, Owner));
    }

    [Fact]
    public async Task WhenTheBetterPlacedWorkerIsGone_TheRequestGoesToWhoIsLeft()
    {
        Assert.Null(await ClaimAsync(_first, Owner));
        var id = await RequestAsync(PrivateRepository);
        Assert.Null(await ClaimAsync(_second));

        LetClaimsGoStale();

        Assert.Equal(id, (await ClaimAsync(_second))!.Id);
    }

    [Fact]
    public async Task ABusyWorker_StaysTheBetterPlacedOneWhileItReports()
    {
        await RequestAsync(PrivateRepository);
        var held = (await ClaimAsync(_first, Owner))!;
        var next = await RequestAsync(PrivateRepository);
        _time.Advance(_factory.InspectionClaimReclaimTimeout - TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.NoContent, await BeatAsync(_first, held));
        _time.Advance(TimeSpan.FromMinutes(2));

        Assert.Null(await ClaimAsync(_second));
        await FailAsync(_first, held);
        Assert.Equal(next, (await ClaimAsync(_first, Owner))!.Id);
    }

    /// <summary>One Worker has the credential, the other the browser: neither may wait for the other for ever.</summary>
    [Fact]
    public async Task WhenEachWorkerHasPartOfWhatIsNeeded_TheRepositoryDecides()
    {
        Assert.Null(await ClaimAsync(_first, Owner));
        Assert.Null(await ClaimAsync(_second, origins: Shop));
        var id = await RequestAsync(PrivateRepository, DeployedApp);

        Assert.Null(await ClaimAsync(_second, origins: Shop));
        Assert.Equal(id, (await ClaimAsync(_first, Owner))!.Id);
    }

    [Fact]
    public async Task ABrowser_MattersForAnInspectionOnly()
    {
        Assert.Null(await ClaimAsync(_first, origins: Shop));
        var analysis = await RequestAsync("https://git.example.invalid/other/tool", DeployedApp, analysis: true);
        await RequestAsync("https://git.example.invalid/other/tool", DeployedApp);

        Assert.Equal(analysis, (await ClaimAsync(_second))!.Id);
        Assert.Null(await ClaimAsync(_second));
        Assert.NotNull(await ClaimAsync(_first, origins: Shop));
    }

    /// <summary>It is refused work, so waiting for it would hold the request up for as long as it keeps asking.</summary>
    [Fact]
    public async Task AWorkerThatMustUpdate_HoldsNothingBack()
    {
        Assert.Null(await ClaimAsync(_first, Owner, protocol: TestProtocol.Current - 1));
        var id = await RequestAsync(PrivateRepository);

        Assert.Equal(id, (await ClaimAsync(_second))!.Id);
    }

    [Fact]
    public async Task TheOperator_SeesEveryWorkerAndWhatItRuns()
    {
        var id = await RequestAsync();
        await ClaimAsync(_first, Owner, Shop);

        var workers = (await _operator.GetFromJsonAsync<List<WorkerResponse>>("/workers", cancellationToken: TestContext.Current.CancellationToken))!;

        Assert.Equal(["first", "second"], workers.Select(w => w.Name));
        Assert.Equal((_time.GetUtcNow(), "1.0.0"), (workers[0].LastSeenAt, workers[0].Version));
        Assert.Equal(Owner, workers[0].Repositories);
        Assert.Equal(Shop, workers[0].Origins);
        Assert.Equal([id], workers[0].RunningRequestIds);
        Assert.Null(workers[1].LastSeenAt);
        Assert.Empty(workers[1].RunningRequestIds);
    }
}
