using System.Net;
using System.Net.Http.Json;
using Momos.Host.Contracts;

namespace Momos.Host.Tests.Endpoints;

public sealed class ProjectEndpointsTests : IClassFixture<MomosHostFactory>
{
    private readonly HttpClient _client;

    public ProjectEndpointsTests(MomosHostFactory factory) => _client = factory.CreateAuthorizedClient();

    [Fact]
    public async Task PostThenGet_RoundTripsAProject()
    {
        var create = new CreateProjectRequest("acme", "https://example.invalid/acme.git", null, "purpose", "vision", "scope");

        var postResponse = await _client.PostAsJsonAsync("/projects", create, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, postResponse.StatusCode);
        var created = await postResponse.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.Equal("acme", created.Name);

        var getResponse = await _client.GetAsync($"/projects/{created.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var fetched = await getResponse.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(created.Id, fetched!.Id);
    }

    [Fact]
    public async Task Post_WithABlankRepositoryUrl_IsAProjectWithoutARepository()
    {
        var response = await _client.PostAsJsonAsync("/projects", new CreateProjectRequest("acme", "  ", " https://example.invalid/app ", "purpose", "vision", "scope"), cancellationToken: TestContext.Current.CancellationToken);
        var project = await response.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(project!.RepositoryUrl);
        Assert.Equal("https://example.invalid/app", project.DeploymentUrl);

        // A commit needs a repository to be looked up in, and a blank one is none.
        var inspection = await _client.PostAsJsonAsync($"/projects/{project.Id}/inspection-requests", new { commitRef = "main" }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, inspection.StatusCode);
    }

    [Fact]
    public async Task Get_WithUnknownId_Returns404()
    {
        var response = await _client.GetAsync($"/projects/{Guid.NewGuid()}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        // A RFC 7807 body (not an empty one) so clients can parse every error the same way.
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Post_WithMissingName_Returns400()
    {
        var create = new CreateProjectRequest("", null, null, "purpose", "vision", "scope");

        var response = await _client.PostAsJsonAsync("/projects", create, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostThenGet_RoundTripsAProjectWithAppInstall()
    {
        var create = new CreateProjectRequest(
            "acme", null, null, "purpose", "vision", "scope",
            AppInstallerUri: "https://example.invalid/acme-setup.exe",
            AppInstallPlatform: "win-x64",
            AppInstallArgs: "/silent",
            AppInstallLaunchCommand: "acme.exe");

        var postResponse = await _client.PostAsJsonAsync("/projects", create, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, postResponse.StatusCode);
        var created = await postResponse.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.Equal("https://example.invalid/acme-setup.exe", created.AppInstallerUri);
        Assert.Equal("win-x64", created.AppInstallPlatform);
        Assert.Equal("/silent", created.AppInstallArgs);
        Assert.Equal("acme.exe", created.AppInstallLaunchCommand);

        var getResponse = await _client.GetAsync($"/projects/{created.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var fetched = await getResponse.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("win-x64", fetched!.AppInstallPlatform);
    }

    [Fact]
    public async Task Post_WithPartialAppInstallFields_Returns400()
    {
        var create = new CreateProjectRequest(
            "acme", null, null, "purpose", "vision", "scope",
            AppInstallerUri: "https://example.invalid/acme-setup.exe");
        // AppInstallPlatform and AppInstallLaunchCommand deliberately omitted

        var response = await _client.PostAsJsonAsync("/projects", create, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Post_WithWhitespaceOnlyAppInstallFields_Returns201AndNormalizesToNull()
    {
        var create = new CreateProjectRequest(
            "acme", null, null, "purpose", "vision", "scope",
            AppInstallerUri: "   ",
            AppInstallPlatform: "   ",
            AppInstallLaunchCommand: "   ");

        var response = await _client.PostAsJsonAsync("/projects", create, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ProjectResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.Null(created.AppInstallerUri);
        Assert.Null(created.AppInstallPlatform);
        Assert.Null(created.AppInstallLaunchCommand);
    }

    [Fact]
    public async Task AProjectCanNameItsReportLanguage_AndAnUnsupportedOneIsRefused()
    {
        var created = await _client.PostAsJsonAsync("/projects", new { name = "acme", repositoryUrl = "https://example.invalid/acme.git", purpose = "p", vision = "v", scope = "s", reportLanguage = " KO " }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<ProjectResponse>(TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("ko", body!.ReportLanguage);

        var fetched = await _client.GetFromJsonAsync<ProjectResponse>($"/projects/{body.Id}", TestJsonOptions.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("ko", fetched!.ReportLanguage);

        var refused = await _client.PostAsJsonAsync("/projects", new { name = "acme", purpose = "p", vision = "v", scope = "s", reportLanguage = "ja" }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }
}
