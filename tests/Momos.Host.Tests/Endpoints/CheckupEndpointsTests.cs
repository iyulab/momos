using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Momos.Host.Contracts;
using Momos.Host.Domain;

namespace Momos.Host.Tests.Endpoints;

public sealed class CheckupEndpointsTests(MomosHostFactory factory) : IClassFixture<MomosHostFactory>
{
    private async Task<Guid> ProjectAsync(HttpClient client, string? reportLanguage = null)
    {
        var r = await client.PostAsJsonAsync("/projects", new { name = "acme", repositoryUrl = "https://example.invalid/acme.git", purpose = "p", vision = "v", scope = "s", reportLanguage });
        return (await r.Content.ReadFromJsonAsync<ProjectResponse>(TestJsonOptions.Value))!.Id;
    }

    [Fact]
    public async Task ACheckup_QueuesOneRequestPerProgram_AtTheNamedCommit()
    {
        var client = factory.CreateAuthorizedClient();
        var projectId = await ProjectAsync(client, reportLanguage: "ko");

        var created = await client.PostAsJsonAsync($"/projects/{projectId}/checkups", new { commitRef = "abc1234" }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var checkup = (await created.Content.ReadFromJsonAsync<CheckupResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal("ko", checkup.Language);
        Assert.Equal(CheckupStatus.Running, checkup.Status);
        Assert.Equal([ExamProgram.DesignAnalysis, ExamProgram.StaticQuality], checkup.Exams.Select(e => e.Program));
        Assert.All(checkup.Exams, e => Assert.Equal(ExamRunStatus.Pending, e.Status));

        await using var db = factory.CreateDbContext();
        var analysis = await db.InspectionRequests.SingleAsync(r => r.Id == checkup.Exams[0].RequestId, cancellationToken: TestContext.Current.CancellationToken);
        var quality = await db.InspectionRequests.SingleAsync(r => r.Id == checkup.Exams[1].RequestId, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal((InspectionRequestKind.Analysis, "abc1234", "ko"), (analysis.Kind, analysis.CommitRef, analysis.Language));
        Assert.Equal((InspectionRequestKind.StaticQuality, "abc1234"), (quality.Kind, quality.CommitRef));
    }

    [Fact]
    public async Task TheRequestLanguage_OverridesTheProject_AndTheHostDefaultFillsIn()
    {
        var client = factory.CreateAuthorizedClient();
        var named = await ProjectAsync(client, reportLanguage: "ko");
        var unnamed = await ProjectAsync(client);

        var overridden = await (await client.PostAsJsonAsync($"/projects/{named}/checkups", new { language = "en" }, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CheckupResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        var defaulted = await (await client.PostAsJsonAsync($"/projects/{unnamed}/checkups", new { }, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CheckupResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("en", overridden!.Language);
        Assert.Equal("en", defaulted!.Language); // the test Host keeps the code default
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("korean")]
    public async Task AnUnsupportedLanguage_IsRefused(string language)
    {
        var client = factory.CreateAuthorizedClient();
        var projectId = await ProjectAsync(client);

        var r = await client.PostAsJsonAsync($"/projects/{projectId}/checkups", new { language }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task ACheckupNeedsARepository_AndAnExistingProject()
    {
        var client = factory.CreateAuthorizedClient();
        var noRepo = (await (await client.PostAsJsonAsync("/projects", new { name = "x", purpose = "p", vision = "v", scope = "s" }, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<ProjectResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.Id;

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/projects/{noRepo}/checkups", new { }, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/projects/{Guid.NewGuid()}/checkups", new { }, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task CheckupsAreReadBackOneByOne_AndListedNewestFirst()
    {
        var client = factory.CreateAuthorizedClient();
        var projectId = await ProjectAsync(client);
        var first = (await (await client.PostAsJsonAsync($"/projects/{projectId}/checkups", new { }, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CheckupResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!;
        var second = (await (await client.PostAsJsonAsync($"/projects/{projectId}/checkups", new { }, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CheckupResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!;

        Assert.Equal(first.Id, (await client.GetFromJsonAsync<CheckupResponse>($"/checkups/{first.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/checkups/{Guid.NewGuid()}", TestContext.Current.CancellationToken)).StatusCode);
        var list = await client.GetFromJsonAsync<List<CheckupResponse>>($"/projects/{projectId}/checkups", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal([second.Id, first.Id], list!.Select(c => c.Id));
    }

    private async Task<(HttpClient Client, HttpClient Worker, CheckupResponse Checkup)> StartCheckupAsync()
    {
        var client = factory.CreateAuthorizedClient();
        var worker = factory.CreateAuthorizedClient();
        var claimNext = new ClaimNextRequest(ProtocolVersion: TestProtocol.Current, WorkerVersion: "0.1.0");
        while ((await (await worker.PostAsJsonAsync("/inspection-requests/claim-next", claimNext))
            .Content.ReadFromJsonAsync<ClaimNextResponse>(TestJsonOptions.Value))!.Request is not null)
        {
        }

        var projectId = await ProjectAsync(client);
        var checkup = (await (await client.PostAsJsonAsync($"/projects/{projectId}/checkups", new { })).Content.ReadFromJsonAsync<CheckupResponse>(TestJsonOptions.Value))!;
        var claimed = new List<Guid>();
        for (var i = 0; i < checkup.Exams.Count; i++)
        {
            claimed.Add((await (await worker.PostAsJsonAsync("/inspection-requests/claim-next", claimNext))
                .Content.ReadFromJsonAsync<ClaimNextResponse>(TestJsonOptions.Value))!.Request!.Id);
        }

        Assert.Equal(checkup.Exams.Select(e => e.RequestId).Order(), claimed.Order());
        return (client, worker, checkup);
    }

    private static readonly string Commit = new('a', 40);

    private static SubmitExamResultsRequest Results(string? commit = null, params ExamResultDto[] results) => new(
        commit ?? Commit,
        [
            .. results,
            .. ExamAxis.Of(ExamProgram.StaticQuality).Where(a => results.All(r => r.AxisKey != a))
                .Select(a => new ExamResultDto(a, ExamVerdict.Normal, 0, null, [new("a tool", "nothing found")])),
        ],
        [], []);

    private static Task<HttpResponseMessage> SubmitQualityAsync(HttpClient worker, CheckupResponse checkup, SubmitExamResultsRequest? results = null) =>
        worker.PostAsJsonAsync($"/exam-requests/{checkup.Exams[1].RequestId}/results", results ?? Results(), TestJsonOptions.Value);

    [Fact]
    public async Task AnExamAWorkerHasClaimed_IsShownAsRunning()
    {
        var (client, _, checkup) = await StartCheckupAsync();
        var waiting = (await (await client.PostAsJsonAsync($"/projects/{checkup.ProjectId}/checkups", new { }, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CheckupResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!;

        var one = await client.GetFromJsonAsync<CheckupResponse>($"/checkups/{checkup.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        var list = await client.GetFromJsonAsync<List<CheckupResponse>>($"/projects/{checkup.ProjectId}/checkups", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(one!.Exams, e => Assert.Equal(ExamRunStatus.Running, e.Status));
        Assert.All(list!.Single(c => c.Id == checkup.Id).Exams, e => Assert.Equal(ExamRunStatus.Running, e.Status));
        Assert.All(list!.Single(c => c.Id == waiting.Id).Exams, e => Assert.Equal(ExamRunStatus.Pending, e.Status));
    }

    [Fact]
    public async Task SubmittingTheLastExam_EndsTheCheckup()
    {
        var (client, worker, checkup) = await StartCheckupAsync();
        Assert.Equal(HttpStatusCode.Created, (await SubmitQualityAsync(worker, checkup)).StatusCode);
        Assert.Equal(CheckupStatus.Running, (await client.GetFromJsonAsync<CheckupResponse>($"/checkups/{checkup.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.Status);

        var submitted = await worker.PostAsJsonAsync($"/analysis-requests/{checkup.Exams[0].RequestId}/model", ModelFixtures.ValidSubmission(), TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);

        var after = await client.GetFromJsonAsync<CheckupResponse>($"/checkups/{checkup.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CheckupStatus.Completed, after!.Status);
        Assert.NotNull(after.CompletedAt);
        Assert.NotNull(after.ModelVersion);
        Assert.NotNull(after.BaseCommit);
        Assert.Contains(after.Exams[0].Status, new[] { ExamRunStatus.Completed, ExamRunStatus.Partial });
        Assert.Equal(after.ModelVersion, after.Exams[0].ModelVersion);

        // A second submission for the same request is refused and changes nothing.
        var again = await worker.PostAsJsonAsync($"/analysis-requests/{checkup.Exams[0].RequestId}/model", ModelFixtures.ValidSubmission(), TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(after.CompletedAt, (await client.GetFromJsonAsync<CheckupResponse>($"/checkups/{checkup.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.CompletedAt);
    }

    [Fact]
    public async Task AFailedDesignAnalysis_EndsTheCheckupWithTheExamNotRun_AndItsReason()
    {
        var (client, worker, checkup) = await StartCheckupAsync();

        var failed = await worker.PostAsJsonAsync($"/inspection-requests/{checkup.Exams[0].RequestId}/fail", new { reason = "clone failed", toolCalls = Array.Empty<object>() }, TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        await SubmitQualityAsync(worker, checkup);

        var after = await client.GetFromJsonAsync<CheckupResponse>($"/checkups/{checkup.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CheckupStatus.Completed, after!.Status);
        Assert.Equal(ExamRunStatus.NotRun, after.Exams[0].Status);
        Assert.Equal("clone failed", after.Exams[0].Reason);
    }

    [Fact]
    public async Task AnAnalysisOutsideACheckup_StillCompletesAsBefore()
    {
        // Regression guard: the progress hook must ignore requests no exam run owns.
        var client = factory.CreateAuthorizedClient();
        var (_, requestId) = await ProjectModelEndpointsTests.StartAnalysisAsync(client);

        var submitted = await ProjectModelEndpointsTests.SubmitAsync(client, requestId, ModelFixtures.ValidSubmission());

        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.ExamRuns.AnyAsync(e => e.RequestId == requestId, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheReport_WaitsForTheCheckupToEnd_ThenStartsAtItsIndex()
    {
        var (client, worker, checkup) = await StartCheckupAsync();

        var running = await client.GetAsync($"/checkups/{checkup.Id}/report", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, running.StatusCode);
        Assert.Contains("The checkup is still running.", await running.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        await SubmitQualityAsync(worker, checkup);

        await worker.PostAsJsonAsync($"/analysis-requests/{checkup.Exams[0].RequestId}/model", ModelFixtures.ValidSubmission(), TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        var report = await client.GetFromJsonAsync<CheckupReportResponse>($"/checkups/{checkup.Id}/report", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(checkup.Id, report!.CheckupId);
        Assert.Equal("en", report.Language);
        Assert.Equal("index.md", report.Documents[0].Path);
        Assert.Contains(report.Documents, d => d.Path.StartsWith("evidence/claims/", StringComparison.Ordinal));
        var ownVersion = (await client.GetFromJsonAsync<CheckupResponse>($"/checkups/{checkup.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.ModelVersion!.Value;

        // A later analysis of the same project makes a newer model; the checkup still reports its own.
        var (_, laterRequest) = await ProjectModelEndpointsTests.StartAnalysisAsync(worker, checkup.ProjectId);
        Assert.Equal(HttpStatusCode.Created, (await ProjectModelEndpointsTests.SubmitAsync(worker, laterRequest, ModelFixtures.ValidSubmission())).StatusCode);
        var latest = (await client.GetFromJsonAsync<ProjectModelResponse>($"/projects/{checkup.ProjectId}/model", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.ModelVersion;
        Assert.True(latest > ownVersion);
        var again = await client.GetFromJsonAsync<CheckupReportResponse>($"/checkups/{checkup.Id}/report", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains($"| Project model version | {ownVersion} |", again!.Documents.Single(d => d.Path == "exams/design-analysis.md").Content);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/checkups/{Guid.NewGuid()}/report", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task ACheckupWhoseAnalysisNeverRan_StillHasAReport_ThatSaysWhy()
    {
        var (client, worker, checkup) = await StartCheckupAsync();
        await worker.PostAsJsonAsync($"/inspection-requests/{checkup.Exams[0].RequestId}/fail", new { reason = "clone failed", toolCalls = Array.Empty<object>() }, TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        await SubmitQualityAsync(worker, checkup);

        var report = await client.GetFromJsonAsync<CheckupReportResponse>($"/checkups/{checkup.Id}/report", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("clone failed", report!.Documents.Single(d => d.Path == "manual/index.md").Content);
    }

    [Fact]
    public async Task ExamResults_AreInTheReport_EvenWhenTheOtherProgramFailed()
    {
        var (client, worker, checkup) = await StartCheckupAsync();
        var submitted = Results(null,
            new(ExamAxis.LargeFiles, ExamVerdict.Watch, 1, null, [new("git ls-tree -r", "9 files")]),
            new(ExamAxis.Secrets, ExamVerdict.NotExamined, 0, "the scanner did not finish", [])) with
        {
            FollowUps = [new(ExamAxis.LargeFiles, "file-over-50-mb", FollowUpSeverity.Minor, FollowUpGrade.Observed, null, [new("data/large.bin", Note: "60.0 MB")], 1)],
            Measurements = [new("tracked-files", "9")],
        };

        Assert.Equal(HttpStatusCode.Created, (await SubmitQualityAsync(worker, checkup, submitted)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SubmitQualityAsync(worker, checkup, submitted)).StatusCode);
        await worker.PostAsJsonAsync($"/inspection-requests/{checkup.Exams[0].RequestId}/fail", new { reason = "clone failed", toolCalls = Array.Empty<object>() }, TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);

        var after = (await client.GetFromJsonAsync<CheckupResponse>($"/checkups/{checkup.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal((ExamRunStatus.Partial, "repository.secrets: the scanner did not finish"), (after.Exams[1].Status, after.Exams[1].Reason));
        Assert.Equal(Commit, after.BaseCommit);
        var report = (await client.GetFromJsonAsync<CheckupReportResponse>($"/checkups/{checkup.Id}/report", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.Documents;
        Assert.Contains("1 file over 50 MB", report.Single(d => d.Path == "results.md").Content);
        Assert.Contains("data/large.bin", report.Single(d => d.Path == $"followups/{FollowUp.KeyOf(ExamProgram.StaticQuality, ExamAxis.LargeFiles, "file-over-50-mb")}.md").Content);
        Assert.Contains("9 files", report.Single(d => d.Path == "exams/static-quality.md").Content);
    }

    [Fact]
    public async Task AnExamThatExaminedNothing_DidNotRun()
    {
        var (client, worker, checkup) = await StartCheckupAsync();

        await SubmitQualityAsync(worker, checkup, Results(null, [.. ExamAxis.Of(ExamProgram.StaticQuality).Select(a => new ExamResultDto(a, ExamVerdict.NotExamined, 0, "no", []))]));

        Assert.Equal(ExamRunStatus.NotRun, (await client.GetFromJsonAsync<CheckupResponse>($"/checkups/{checkup.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.Exams[1].Status);
    }

    [Fact]
    public async Task TheFirstProgramToCheckOut_SettlesTheCommitForTheOther()
    {
        var (client, worker, checkup) = await StartCheckupAsync();
        async Task<string> SettleAsync(int exam, char commit) => (await (await worker.PostAsJsonAsync(
            $"/inspection-requests/{checkup.Exams[exam].RequestId}/commit", new RequestCommit(new string(commit, 40)), TestJsonOptions.Value))
            .Content.ReadFromJsonAsync<RequestCommit>(TestJsonOptions.Value))!.Commit;

        Assert.Equal(new string('b', 40), await SettleAsync(1, 'b'));
        Assert.Equal(new string('b', 40), await SettleAsync(0, 'c'));

        Assert.Equal(HttpStatusCode.BadRequest, (await SubmitQualityAsync(worker, checkup, Results(new string('c', 40)))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SubmitQualityAsync(worker, checkup, Results(new string('b', 40)))).StatusCode);
        Assert.Equal(new string('b', 40), (await client.GetFromJsonAsync<CheckupResponse>($"/checkups/{checkup.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken))!.BaseCommit);
    }

    [Fact]
    public async Task AnAnalysisRequest_DoesNotCompleteWithExamResults()
    {
        var (_, worker, checkup) = await StartCheckupAsync();

        var answer = await worker.PostAsJsonAsync($"/exam-requests/{checkup.Exams[0].RequestId}/results", Results(), TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
    }
}
