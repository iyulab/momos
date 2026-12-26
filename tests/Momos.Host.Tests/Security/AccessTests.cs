using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Momos.Host.Contracts;
using Momos.Host.Security;

namespace Momos.Host.Tests.Security;

/// <summary>
/// Who may call what. The matrix below names every route the Host maps, so a route added without
/// deciding its access fails here as well as being refused at run time.
/// </summary>
public sealed partial class AccessTests(MomosHostFactory factory) : IClassFixture<MomosHostFactory>
{
    [Flags]
    private enum Callers
    {
        Operator = 1,
        Worker = 2,
        GrantedClient = 4,
    }

    private const Callers Integration = Callers.Operator | Callers.GrantedClient;

    private static readonly Dictionary<string, Callers> Matrix = new(StringComparer.Ordinal)
    {
        ["POST /projects"] = Callers.Operator,
        ["GET /projects"] = Integration,
        ["GET /projects/{project}"] = Integration | Callers.Worker,
        ["POST /projects/{project}/inspection-requests"] = Integration,
        ["POST /projects/{project}/analysis-requests"] = Integration,
        ["POST /projects/{project}/checkups"] = Integration,
        ["GET /projects/{project}/checkups"] = Integration,
        ["GET /projects/{project}/model"] = Integration | Callers.Worker,
        ["GET /projects/{project}/model/report"] = Integration,
        ["GET /projects/{project}/model/diff"] = Integration,
        ["POST /projects/{project}/model/claims/{claimKey}/corrections"] = Integration,
        ["POST /projects/{project}/knowledge/documents"] = Integration,
        ["POST /projects/{project}/knowledge/query"] = Integration | Callers.Worker,
        ["GET /inspection-requests/{request}"] = Integration,
        ["GET /inspection-requests/{request}/report"] = Integration,
        ["GET /analysis-requests/{request}"] = Integration,
        ["GET /checkups/{checkup}"] = Integration,
        ["GET /checkups/{checkup}/report"] = Integration,
        ["POST /inspection-requests/claim-next"] = Callers.Worker,
        ["POST /inspection-requests/{request}/heartbeat"] = Callers.Worker,
        ["POST /inspection-requests/{request}/commit"] = Callers.Worker,
        ["POST /exam-requests/{request}/results"] = Callers.Worker,
        ["POST /inspection-requests/{request}/report"] = Callers.Worker,
        ["POST /inspection-requests/{request}/fail"] = Callers.Worker,
        ["POST /analysis-requests/{request}/model"] = Callers.Worker,
        ["GET /workers"] = Callers.Operator,
        ["POST /integration-clients"] = Callers.Operator,
        ["GET /integration-clients"] = Callers.Operator,
        ["PUT /integration-clients/{client}/projects"] = Callers.Operator,
        ["POST /integration-clients/{client}/token"] = Callers.Operator,
        ["DELETE /integration-clients/{client}"] = Callers.Operator,
    };

    private static readonly string[] OpenRoutes = ["GET /health"];

    [Fact]
    public void EveryMappedRoute_IsInTheMatrix()
    {
        var mapped = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => !e.RoutePattern.RawText!.Contains("openapi", StringComparison.Ordinal))
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods
                .Select(method => $"{method} /{Parameter().Replace(e.RoutePattern.RawText!.TrimStart('/'), "{}")}"))
            .Order(StringComparer.Ordinal);

        var decided = Matrix.Keys.Concat(OpenRoutes).Select(r => Parameter().Replace(r, "{}")).Order(StringComparer.Ordinal);
        Assert.Equal(decided, mapped);
    }

    [Fact]
    public async Task EveryRoute_LetsInExactlyTheCallersItNames()
    {
        var target = await SeedAsync();
        var granted = factory.CreateClientWithKey((await CreateClientAsync(target.Project)).Token);
        var stranger = factory.CreateClientWithKey((await CreateClientAsync()).Token);
        var callers = new (string Name, HttpClient Http, Func<Callers, bool> Allowed)[]
        {
            ("operator", factory.CreateClientWithKey(RoleKeyHandler.OperatorKey), c => c.HasFlag(Callers.Operator)),
            ("worker", factory.CreateClientWithKey(RoleKeyHandler.WorkerKey), c => c.HasFlag(Callers.Worker)),
            ("granted client", granted, c => c.HasFlag(Callers.GrantedClient)),
        };

        var failures = new List<string>();
        foreach (var (route, allowed) in Matrix)
        {
            // Empty bodies: authorization comes before binding, so a caller let in gets some other
            // answer (often a 400) and a refused one never learns what the body should have been.
            await ExpectAsync(factory.CreateDefaultClient(), "nobody", route, target, HttpStatusCode.Unauthorized, failures);
            await ExpectAsync(factory.CreateClientWithKey("mtk_unknown"), "an unknown token", route, target, HttpStatusCode.Unauthorized, failures);
            foreach (var (name, http, isAllowed) in callers)
            {
                await ExpectAsync(http, name, route, target, isAllowed(allowed) ? null : HttpStatusCode.Forbidden, failures);
            }

            // The project list is open to any client; it just lists nothing for this one.
            await ExpectAsync(stranger, "a client without the project", route, target, route == "GET /projects" ? null : HttpStatusCode.Forbidden, failures);
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task AClient_CannotTellAnotherProjectsResourceFromAMissingOne()
    {
        var target = await SeedAsync();
        var stranger = factory.CreateClientWithKey((await CreateClientAsync()).Token);

        foreach (var (real, missing) in new[]
        {
            ($"/projects/{target.Project}", $"/projects/{Guid.NewGuid()}"),
            ($"/analysis-requests/{target.Request}", $"/analysis-requests/{Guid.NewGuid()}"),
            ($"/checkups/{target.Checkup}", $"/checkups/{Guid.NewGuid()}"),
        })
        {
            var a = await stranger.GetAsync(real, TestContext.Current.CancellationToken);
            var b = await stranger.GetAsync(missing, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, a.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, b.StatusCode);
            Assert.Equal("application/problem+json", a.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task AClient_SeesOnlyItsProjects_AndFollowsItsGrants()
    {
        var first = await SeedAsync();
        var second = await SeedAsync();
        var issued = await CreateClientAsync(first.Project);
        var client = factory.CreateClientWithKey(issued.Token);
        var operatorClient = factory.CreateAuthorizedClient();

        Assert.Equal([first.Project], await ListProjectsAsync(client));

        var set = await operatorClient.PutAsJsonAsync($"/integration-clients/{issued.Client.Id}/projects", new SetIntegrationClientProjectsRequest([first.Project, second.Project]), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal([first.Project, second.Project], await ListProjectsAsync(client));

        await operatorClient.PutAsJsonAsync($"/integration-clients/{issued.Client.Id}/projects", new SetIntegrationClientProjectsRequest([second.Project]), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal([second.Project], await ListProjectsAsync(client));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/checkups/{first.Checkup}", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task AReissuedToken_ReplacesTheOldOne_AndDeletingTheClientEndsBoth()
    {
        var target = await SeedAsync();
        var issued = await CreateClientAsync(target.Project);
        var operatorClient = factory.CreateAuthorizedClient();

        var reissued = await (await operatorClient.PostAsync($"/integration-clients/{issued.Client.Id}/token", null, TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<IssuedIntegrationClientResponse>(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClientWithKey(issued.Token).GetAsync("/projects", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal([target.Project], await ListProjectsAsync(factory.CreateClientWithKey(reissued!.Token)));

        Assert.Equal(HttpStatusCode.NoContent, (await operatorClient.DeleteAsync($"/integration-clients/{issued.Client.Id}", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClientWithKey(reissued.Token).GetAsync("/projects", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task ATokenIsShownOnce_AndStoredOnlyAsAHash()
    {
        var issued = await CreateClientAsync();

        Assert.StartsWith(IntegrationTokens.Prefix, issued.Token);
        Assert.DoesNotContain(issued.Token, await factory.CreateAuthorizedClient().GetStringAsync("/integration-clients", TestContext.Current.CancellationToken));
        await using var db = factory.CreateDbContext();
        var stored = await db.IntegrationClients.SingleAsync(c => c.Id == issued.Client.Id, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(IntegrationTokens.Hash(issued.Token), stored.TokenHash);
    }

    [Fact]
    public async Task CreatingAClient_ForAnUnknownProject_IsRefused()
    {
        var response = await factory.CreateAuthorizedClient().PostAsJsonAsync("/integration-clients", new CreateIntegrationClientRequest("ci", [Guid.NewGuid()]), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task HealthStaysOpen_AndAnUnknownPathIsNotFound()
    {
        var nobody = factory.CreateDefaultClient();

        Assert.Equal(HttpStatusCode.OK, (await nobody.GetAsync("/health", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await nobody.GetAsync("/no-such-path", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData(RoleKeyHandler.WorkerKey)]
    public async Task TheHostRefusesToStart_WithoutAnOperatorKeyOfItsOwn(string key) =>
        Assert.IsType<OptionsValidationException>(await factory.StartupFailureAsync(("Momos:Host:OperatorAuth:ApiKey", key)));

    [Theory]
    [InlineData("Momos:Host:WorkerAuth:Keys:test-worker", "")]
    [InlineData("Momos:Host:WorkerAuth:Keys:another", RoleKeyHandler.WorkerKey)]
    [InlineData("Momos:Host:WorkerAuth:Keys:not a name", "key")]
    public async Task TheHostRefusesToStart_WhenItCouldNotTellItsWorkersApart(string setting, string key) =>
        Assert.Contains("OptionsValidationException: Momos:Host:WorkerAuth:Keys", (await factory.StartupFailureAsync((setting, key))).ToString());

    private sealed record Seeded(Guid Project, Guid Request, Guid Checkup);

    private async Task<Seeded> SeedAsync()
    {
        var http = factory.CreateAuthorizedClient();
        var project = await (await http.PostAsJsonAsync(
                "/projects", new CreateProjectRequest("acme", "https://example.invalid/acme.git", null, "purpose", "vision", "scope")))
            .Content.ReadFromJsonAsync<ProjectResponse>();
        var request = await (await http.PostAsync($"/projects/{project!.Id}/analysis-requests", null))
            .Content.ReadFromJsonAsync<InspectionRequestResponse>(TestJsonOptions.Value);
        var checkup = await (await http.PostAsync($"/projects/{project.Id}/checkups", null))
            .Content.ReadFromJsonAsync<CheckupResponse>(TestJsonOptions.Value);
        return new Seeded(project.Id, request!.Id, checkup!.Id);
    }

    private async Task<IssuedIntegrationClientResponse> CreateClientAsync(params Guid[] projects)
    {
        var response = await factory.CreateAuthorizedClient().PostAsJsonAsync(
            "/integration-clients", new CreateIntegrationClientRequest("ci", projects));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<IssuedIntegrationClientResponse>())!;
    }

    private static async Task<IEnumerable<Guid>> ListProjectsAsync(HttpClient http) =>
        (await http.GetFromJsonAsync<List<ProjectResponse>>("/projects"))!.Select(p => p.Id);

    /// <param name="refusal">The refusal expected, or null when the caller must be let in.</param>
    private static async Task ExpectAsync(
        HttpClient http, string caller, string route, Seeded target, HttpStatusCode? refusal, List<string> failures)
    {
        var parts = route.Split(' ');
        var path = parts[1]
            .Replace("{project}", target.Project.ToString(), StringComparison.Ordinal)
            .Replace("{request}", target.Request.ToString(), StringComparison.Ordinal)
            .Replace("{checkup}", target.Checkup.ToString(), StringComparison.Ordinal)
            .Replace("{client}", Guid.NewGuid().ToString(), StringComparison.Ordinal)
            .Replace("{claimKey}", "clm.none", StringComparison.Ordinal);
        using var message = new HttpRequestMessage(new HttpMethod(parts[0]), path);
        if (parts[0] is "POST" or "PUT")
        {
            message.Content = new StringContent("", Encoding.UTF8, "application/json");
        }

        var status = (await http.SendAsync(message)).StatusCode;
        var asExpected = refusal is { } expected
            ? status == expected
            : status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) && (int)status < 500;
        if (!asExpected)
        {
            failures.Add($"{route} as {caller}: {(int)status}, expected {(refusal is { } e ? ((int)e).ToString() : "to be let in")}");
        }
    }

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex Parameter();
}
