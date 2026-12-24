using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Momos.Host.Contracts;
using Momos.Host.Domain;

namespace Momos.Host.Tests.Endpoints;

/// <summary>
/// A request can end twice at the same moment: one Worker's lease ran out, the request was handed
/// to a second, and both finish. Exactly one of them may win. Each race is repeated because a
/// single round can happen to run in sequence.
/// </summary>
public sealed class ConcurrentCompletionTests(MomosHostFactory factory) : IClassFixture<MomosHostFactory>
{
    private const int Rounds = 10;
    private const int Racers = 4;

    private readonly HttpClient _client = factory.CreateAuthorizedClient();

    private async Task<Guid> CreateProjectAsync()
    {
        var response = await _client.PostAsJsonAsync("/projects",
            new CreateProjectRequest("acme-race", "https://example.invalid/acme.git", null, "purpose", "vision", "scope"));
        return (await response.Content.ReadFromJsonAsync<ProjectResponse>())!.Id;
    }

    // Put in place directly: claim-next hands out the oldest request of any project, which is
    // not what these tests are about.
    private async Task<Guid> RunningRequestAsync(Guid projectId, InspectionRequestKind kind)
    {
        await using var db = factory.CreateDbContext();
        var request = new InspectionRequest
        {
            ProjectId = projectId,
            Kind = kind,
            Status = InspectionRequestStatus.Running,
            ClaimedAt = DateTimeOffset.UtcNow,
            ClaimCount = 1,
            ClaimedBy = RoleKeyHandler.WorkerName,
        };
        db.InspectionRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private Task<HttpResponseMessage> SubmitModelAsync(Guid requestId) =>
        _client.PostAsJsonAsync($"/analysis-requests/{requestId}/model", ModelFixtures.ValidSubmission(), TestJsonOptions.Value);

    private Task<HttpResponseMessage> FailAsync(Guid requestId) =>
        _client.PostAsJsonAsync($"/inspection-requests/{requestId}/fail", new { reason = "lost", toolCalls = Array.Empty<object>() }, TestJsonOptions.Value);

    [Fact]
    public async Task TheSameAnalysisSubmittedTwiceAtOnce_IsRecordedOnce()
    {
        var projectId = await CreateProjectAsync();
        for (var round = 1; round <= Rounds; round++)
        {
            var requestId = await RunningRequestAsync(projectId, InspectionRequestKind.Analysis);

            var answers = await Task.WhenAll(Enumerable.Range(0, Racers).Select(_ => SubmitModelAsync(requestId)));

            Assert.Equal(
                [HttpStatusCode.Created, .. Enumerable.Repeat(HttpStatusCode.Conflict, Racers - 1)],
                answers.Select(a => a.StatusCode).Order());
            await using var db = factory.CreateDbContext();
            Assert.Equal(round, await db.ProjectModels.CountAsync(m => m.ProjectId == projectId, cancellationToken: TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task TwoAnalysesOfOneProjectSubmittedAtOnce_GetConsecutiveVersions()
    {
        var projectId = await CreateProjectAsync();
        for (var round = 0; round < Rounds; round++)
        {
            var requests = new List<Guid>();
            for (var i = 0; i < Racers; i++)
            {
                requests.Add(await RunningRequestAsync(projectId, InspectionRequestKind.Analysis));
            }

            var answers = await Task.WhenAll(requests.Select(SubmitModelAsync));

            Assert.All(answers, a => Assert.Equal(HttpStatusCode.Created, a.StatusCode));
        }

        await using var db = factory.CreateDbContext();
        Assert.Equal(
            Enumerable.Range(1, Rounds * Racers),
            await db.ProjectModels.Where(m => m.ProjectId == projectId).Select(m => m.ModelVersion).Order().ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AModelAndAFailureAtOnce_EndTheRequestOneWay()
    {
        var projectId = await CreateProjectAsync();
        for (var round = 0; round < Rounds; round++)
        {
            var requestId = await RunningRequestAsync(projectId, InspectionRequestKind.Analysis);

            var answers = await Task.WhenAll(SubmitModelAsync(requestId), FailAsync(requestId));

            Assert.Single(answers, a => a.IsSuccessStatusCode);
            Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Conflict);
            await using var db = factory.CreateDbContext();
            var status = (await db.InspectionRequests.SingleAsync(r => r.Id == requestId, cancellationToken: TestContext.Current.CancellationToken)).Status;
            Assert.Equal(answers[0].IsSuccessStatusCode ? InspectionRequestStatus.Completed : InspectionRequestStatus.Failed, status);
            Assert.Equal(answers[0].IsSuccessStatusCode, await db.ProjectModels.AnyAsync(m => m.AnalysisRequestId == requestId, cancellationToken: TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task TheSameInspectionReportedTwiceAtOnce_IsRecordedOnce()
    {
        var projectId = await CreateProjectAsync();
        for (var round = 0; round < Rounds; round++)
        {
            var requestId = await RunningRequestAsync(projectId, InspectionRequestKind.Inspection);
            Task<HttpResponseMessage> Report() => _client.PostAsJsonAsync($"/inspection-requests/{requestId}/report",
                new { findings = Array.Empty<object>(), toolCalls = new[] { new { tool = "RunCommand", summary = "ls", success = true, durationMs = 1 } } }, TestJsonOptions.Value);

            var answers = await Task.WhenAll(Enumerable.Range(0, Racers).Select(_ => Report()));

            Assert.Equal(
                [HttpStatusCode.Created, .. Enumerable.Repeat(HttpStatusCode.Conflict, Racers - 1)],
                answers.Select(a => a.StatusCode).Order());
            await using var db = factory.CreateDbContext();
            Assert.Equal(1, await db.ToolCalls.CountAsync(t => t.InspectionRequestId == requestId, cancellationToken: TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task TheLastTwoExamsOfACheckupEndingAtOnce_CompleteIt()
    {
        var projectId = await CreateProjectAsync();
        for (var round = 0; round < Rounds; round++)
        {
            var requests = new[]
            {
                await RunningRequestAsync(projectId, InspectionRequestKind.Analysis),
                await RunningRequestAsync(projectId, InspectionRequestKind.Inspection),
            };
            var checkup = new Checkup { ProjectId = projectId, Language = "en" };
            checkup.Exams.Add(new ExamRun { Program = ExamProgram.DesignAnalysis, RequestId = requests[0] });
            checkup.Exams.Add(new ExamRun { Program = ExamProgram.StaticQuality, RequestId = requests[1] });
            await using (var db = factory.CreateDbContext())
            {
                db.Checkups.Add(checkup);
                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }

            var answers = await Task.WhenAll(requests.Select(FailAsync));

            Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
            await using var after = factory.CreateDbContext();
            Assert.Equal(CheckupStatus.Completed, (await after.Checkups.SingleAsync(c => c.Id == checkup.Id, cancellationToken: TestContext.Current.CancellationToken)).Status);
        }
    }
}
