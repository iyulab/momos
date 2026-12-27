using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Momos.Host.Contracts;

namespace Momos.Host.Tests.Endpoints;

public sealed class KnowledgeEndpointsTests : IClassFixture<MomosHostFactory>
{
    private readonly HttpClient _client;
    private readonly MomosHostFactory _factory;

    public KnowledgeEndpointsTests(MomosHostFactory factory)
    {
        _factory = factory;
        _client = factory.CreateAuthorizedClient();
    }

    [Fact]
    public async Task RegisterDocument_ForAnExistingProject_Returns201()
    {
        var project = await _client.PostAsJsonAsync("/projects", new CreateProjectRequest("acme-docs", null, null, "purpose", "vision", "scope"), cancellationToken: TestContext.Current.CancellationToken);
        var created = await project.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var response = await _client.PostAsJsonAsync($"/projects/{created!.Id}/knowledge/documents", new RegisterKnowledgeDocumentRequest("PRD", "The system must support single sign-on."), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<RegisterKnowledgeDocumentResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrEmpty(body!.DocumentId));
        // There is no route to read a single document back, so the response must not point
        // a client at one — a Location it follows would only 404.
        Assert.Null(response.Headers.Location);
    }

    [Theory]
    [InlineData(" ", "content")]
    [InlineData("PRD", " \n")]
    public async Task RegisterDocument_WithoutText_Returns400(string title, string content)
    {
        var project = await _client.PostAsJsonAsync("/projects", new CreateProjectRequest("acme-blank", null, null, "purpose", "vision", "scope"), cancellationToken: TestContext.Current.CancellationToken);
        var created = await project.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var response = await _client.PostAsJsonAsync($"/projects/{created!.Id}/knowledge/documents", new RegisterKnowledgeDocumentRequest(title, content), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RegisterDocument_ForAMissingProject_Returns404()
    {
        var response = await _client.PostAsJsonAsync($"/projects/{Guid.NewGuid()}/knowledge/documents", new RegisterKnowledgeDocumentRequest("PRD", "content"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task WhenTheEmbeddingServiceDoesNotAnswer_TheCallerIsToldToTryLater()
    {
        // Nothing listens on port 1.
        await using var host = _factory.WithWebHostBuilder(b => b
            .UseSetting("Momos:Host:Knowledge:EmbeddingEndpoint", "http://127.0.0.1:1/v1")
            .UseSetting("Momos:Host:Knowledge:EmbeddingApiKey", "key"));
        using var client = host.CreateDefaultClient(new RoleKeyHandler());
        var project = await client.PostAsJsonAsync("/projects", new CreateProjectRequest("acme-outage", null, null, "purpose", "vision", "scope"), cancellationToken: TestContext.Current.CancellationToken);
        var created = await project.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var registered = await client.PostAsJsonAsync($"/projects/{created!.Id}/knowledge/documents", new RegisterKnowledgeDocumentRequest("PRD", "Single sign-on."), cancellationToken: TestContext.Current.CancellationToken);
        var queried = await client.PostAsJsonAsync($"/projects/{created.Id}/knowledge/query", new QueryKnowledgeRequest("sign-on", MaxResults: 5), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, registered.StatusCode);
        Assert.Contains("Try again later", await registered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, queried.StatusCode);
    }

    [Fact]
    public async Task WhenTheEmbeddingServiceStaysSilent_ASearchIsAnsweredInTime()
    {
        // It takes the connection and says nothing.
        using var silent = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        await using var host = _factory.WithWebHostBuilder(b => b
            .UseSetting("Momos:Host:Knowledge:EmbeddingEndpoint", $"http://{silent.LocalEndpoint}/v1")
            .UseSetting("Momos:Host:Knowledge:EmbeddingApiKey", "key")
            .UseSetting("Momos:Host:Knowledge:SearchTimeout", "00:00:01"));
        using var client = host.CreateDefaultClient(new RoleKeyHandler());
        var project = await client.PostAsJsonAsync("/projects", new CreateProjectRequest("acme-silence", null, null, "purpose", "vision", "scope"), cancellationToken: TestContext.Current.CancellationToken);
        var created = await project.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var queried = await client.PostAsJsonAsync($"/projects/{created!.Id}/knowledge/query", new QueryKnowledgeRequest("sign-on", MaxResults: 5), cancellationToken: TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, queried.StatusCode);
    }

    [Fact]
    public async Task Query_AfterRegisteringADocument_ReturnsAMatchingSnippet()
    {
        var project = await _client.PostAsJsonAsync("/projects", new CreateProjectRequest("acme-query", null, null, "purpose", "vision", "scope"), cancellationToken: TestContext.Current.CancellationToken);
        var created = await project.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);
        await _client.PostAsJsonAsync($"/projects/{created!.Id}/knowledge/documents", new RegisterKnowledgeDocumentRequest("PRD", "The system must support single sign-on via SAML."), cancellationToken: TestContext.Current.CancellationToken);

        var response = await _client.PostAsJsonAsync($"/projects/{created.Id}/knowledge/query", new QueryKnowledgeRequest("single sign-on", MaxResults: 5), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<QueryKnowledgeResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(body!.Snippets, s => s.Content.Contains("single sign-on"));
    }

    [Fact]
    public async Task Query_AgainstAProjectWithNoKnowledge_ReturnsEmptyNotAnError()
    {
        var project = await _client.PostAsJsonAsync("/projects", new CreateProjectRequest("acme-empty", null, null, "purpose", "vision", "scope"), cancellationToken: TestContext.Current.CancellationToken);
        var created = await project.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var response = await _client.PostAsJsonAsync($"/projects/{created!.Id}/knowledge/query", new QueryKnowledgeRequest("anything", MaxResults: 5), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<QueryKnowledgeResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(body!.Snippets);
    }
}
