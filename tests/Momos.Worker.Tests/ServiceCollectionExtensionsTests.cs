using CodeBeaker.Commands.Models;
using CodeBeaker.Core.Interfaces;
using CodeBeaker.Core.Models;
using CodeBeaker.Runtimes;
using CodeBeaker.Runtimes.Docker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Momos.Worker.Analysis;
using Momos.Worker.Execution;

namespace Momos.Worker.Tests;

/// <summary>
/// Covers the real DI graph <c>AddMomosWorker</c> wires for code-beaker's execution
/// stack — the other tests in this project exercise the port/adapter logic against fakes
/// (<see cref="Execution.FakeExecutionRuntimeProvider"/>, <c>FakeSessionManager</c>);
/// this one proves the actual registrations (<c>SessionManager</c>, <c>NativeProcessRuntime</c>,
/// <c>InMemorySessionStore</c>) resolve and run a real OS process end to end.
///
/// Goes through <see cref="ISessionManager"/> directly, not
/// <see cref="Momos.Worker.Execution.IExecutionRuntimeProvider"/> — the provider treats an
/// unsandboxed runtime as unusable and refuses a session that lands on
/// <c>NativeProcessRuntime</c> (the only runtime <c>AddMomosWorker</c> registers), so
/// exercising that native path end to end now has to bypass the provider's isolation
/// policy. That policy is covered separately by
/// <c>CodeBeakerExecutionRuntimeProviderTests</c>'s fakes-based tests.
/// </summary>
public class ServiceCollectionExtensionsTests
{
    [Fact]
    public async Task AddMomosWorker_ResolvesARealSessionManager_ThatRunsANativeCommand()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddMomosWorker(configuration);
        await using var provider = services.BuildServiceProvider();

        var sessionManager = provider.GetRequiredService<ISessionManager>();
        var session = await sessionManager.CreateSessionAsync(new SessionConfig { Language = "native" }, TestContext.Current.CancellationToken);
        try
        {
            var result = await sessionManager.ExecuteInSessionAsync(session.SessionId, new ExecuteShellCommand { CommandName = "dotnet", Args = ["--version"] }, TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);
        }
        finally
        {
            await sessionManager.CloseSessionAsync(session.SessionId, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task WithoutAnEnclave_SessionsOpenOnThisMachine()
    {
        await using var provider = Build([]);

        Assert.IsType<CodeBeakerExecutionRuntimeProvider>(provider.GetRequiredService<IExecutionRuntimeProvider>());
        Assert.IsType<SandboxCloneCheckout>(provider.GetRequiredService<IRepositoryCheckout>());
    }

    [Fact]
    public async Task WithAnEnclave_EverySessionIsLeased()
    {
        await using var provider = Build(EnclaveSettings());

        Assert.IsType<EnclaveExecutionRuntimeProvider>(provider.GetRequiredService<IExecutionRuntimeProvider>());
        Assert.IsType<BundleCheckout>(provider.GetRequiredService<IRepositoryCheckout>());
    }

    [Theory]
    [InlineData("BaseUrl", "enclave.example.com")]
    [InlineData("BaseUrl", "https://user:secret@enclave.example.com/v0/")]
    [InlineData("ApiKey", "")]
    [InlineData("Preset", "")]
    [InlineData("Lifetime", "00:00:00")]
    [InlineData("StartTimeout", "00:00:00")]
    [InlineData("CommandTimeout", "00:00:00")]
    public async Task AnEnclaveThatIsNotFullyConfigured_IsRefused(string name, string value)
    {
        var settings = EnclaveSettings();
        settings[$"{EnclaveOptions.SectionName}:{name}"] = value;
        await using var provider = Build(settings);

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<EnclaveOptions>>().Value);
    }

    [Fact]
    public async Task LocalSandboxes_RunOnTheImagesPublishedWithCodeBeaker_UnlessConfigured()
    {
        await using var provider = Build([]);
        await using var mirrored = Build(new()
        {
            ["Momos:Worker:Docker:ImageRegistry"] = "registry.example.com/mirror",
            ["Momos:Worker:Docker:ImageTag"] = "v1",
        });
        await using var local = Build(new()
        {
            ["Momos:Worker:Docker:ImageRegistry"] = "",
            ["Momos:Worker:Docker:ImageTag"] = "latest",
        });

        Assert.StartsWith("ghcr.io/iyulab/codebeaker-dotnet:v", DotnetImage(provider), StringComparison.Ordinal);
        Assert.Equal("registry.example.com/mirror/codebeaker-dotnet:v1", DotnetImage(mirrored));
        Assert.Equal("codebeaker-dotnet:latest", DotnetImage(local));
    }

    [Fact]
    public async Task AnImageTagThatIsEmpty_IsRefused()
    {
        await using var provider = Build(new() { ["Momos:Worker:Docker:ImageTag"] = "" });

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<DockerRuntimeOptions>>().Value);
    }

    [Fact]
    public async Task Services_AreOfferedOnlyWhenConfigured()
    {
        await using var none = Build([]);
        await using var some = Build(new()
        {
            ["Momos:Worker:Docker:Services:postgres:Image"] = "postgres:17-alpine",
            ["Momos:Worker:Docker:Services:postgres:ReadyCommand:0"] = "pg_isready",
            ["Momos:Worker:Docker:Services:postgres:Environment:POSTGRES_PASSWORD"] = "x",
        });

        Assert.Null(none.GetService<ISessionServices>());
        Assert.Equal(["postgres"], some.GetRequiredService<ISessionServices>().Offered);
        var postgres = some.GetRequiredService<IOptions<DockerRuntimeOptions>>().Value.Services["postgres"];
        Assert.Equal(["pg_isready"], postgres.ReadyCommand);
        Assert.Equal("x", postgres.Environment["POSTGRES_PASSWORD"]);
    }

    [Theory]
    [InlineData("postgres", "")]
    [InlineData("post_gres", "postgres:17-alpine")]
    public async Task AServiceWithoutAnImageOrAHostName_IsRefused(string name, string image)
    {
        await using var provider = Build(new() { [$"Momos:Worker:Docker:Services:{name}:Image"] = image });

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<DockerRuntimeOptions>>().Value);
    }

    private static string DotnetImage(IServiceProvider provider)
    {
        Assert.True(LanguageCatalog.TryResolve("dotnet", out var dotnet));
        return provider.GetRequiredService<IOptions<DockerRuntimeOptions>>().Value.ImageFor(dotnet);
    }

    private static Dictionary<string, string?> EnclaveSettings() => new()
    {
        [$"{EnclaveOptions.SectionName}:BaseUrl"] = "https://enclave.example.com/v0",
        [$"{EnclaveOptions.SectionName}:ApiKey"] = "key",
        [$"{EnclaveOptions.SectionName}:Preset"] = "checkup",
    };

    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMomosWorker(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Same real DI graph, but exercising the exact command
    /// <see cref="Momos.Worker.Execution.PullExecutionBackgroundService"/> issues to check
    /// out a target repo — against a local git repo (no network) so the test stays fast
    /// and deterministic while still spawning a real <c>git</c> process.
    /// </summary>
    [Fact]
    public async Task AddMomosWorker_ClonesARealLocalGitRepositoryIntoTheSessionWorkspace()
    {
        var sourceRepo = Directory.CreateTempSubdirectory("momos-clone-source-");
        try
        {
            await RunGitAsync(sourceRepo.FullName, "init");
            await RunGitAsync(sourceRepo.FullName, "commit", "--allow-empty", "-m", "seed");

            var services = new ServiceCollection();
            services.AddMomosWorker(new ConfigurationBuilder().Build());
            await using var provider = services.BuildServiceProvider();
            var sessionManager = provider.GetRequiredService<ISessionManager>();

            var session = await sessionManager.CreateSessionAsync(new SessionConfig { Language = "native" }, TestContext.Current.CancellationToken);
            try
            {
                var result = await sessionManager.ExecuteInSessionAsync(session.SessionId, new ExecuteShellCommand { CommandName = "git", Args = ["clone", "--", sourceRepo.FullName, "."] }, TestContext.Current.CancellationToken);

                Assert.True(result.Success, result.Error);
            }
            finally
            {
                await sessionManager.CloseSessionAsync(session.SessionId, TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            // git leaves read-only files under .git/objects on Windows —
            // DirectoryInfo.Delete(recursive: true) throws on those otherwise.
            foreach (var file in sourceRepo.GetFiles("*", SearchOption.AllDirectories))
            {
                file.Attributes = FileAttributes.Normal;
            }

            sourceRepo.Delete(recursive: true);
        }
    }

    /// <summary>
    /// <see cref="Momos.Worker.SelfUpdate.WorkerSelfUpdater"/> carries instance state
    /// (a last-suppressed-notice cache) that is only correct if exactly one instance
    /// backs the process — resolving a second one would let the same warning repeat
    /// forever instead of once. The registration must reflect that, not rely on
    /// <see cref="PullExecutionBackgroundService"/> happening to be the only consumer.
    /// </summary>
    [Fact]
    public void AddMomosWorker_ResolvesTheSameWorkerSelfUpdaterInstanceEveryTime()
    {
        var services = new ServiceCollection();
        services.AddMomosWorker(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredService<IWorkerSelfUpdater>();
        var second = provider.GetRequiredService<IWorkerSelfUpdater>();

        Assert.Same(first, second);
    }

    [Fact]
    public void AddMomosWorker_WithACredentialedRepositoryThatIsNotAnHttpsUrl_FailsValidation()
    {
        var services = new ServiceCollection();
        services.AddMomosWorker(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{GitCredentialOptions.SectionName}:CredentialedRepositories:0"] = "http://github.com/acme/",
            })
            .Build());
        using var provider = services.BuildServiceProvider();

        var failure = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitCredentialOptions>>().Value);
        Assert.Contains("CredentialedRepositories", failure.Message);
    }

    [Fact]
    public void AddMomosWorker_WithANonPositiveAnalysisLimit_FailsValidation()
    {
        var services = new ServiceCollection();
        services.AddMomosWorker(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{AnalysisOptions.SectionName}:MaxDuration"] = "00:00:00",
            })
            .Build());
        using var provider = services.BuildServiceProvider();

        var failure = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AnalysisOptions>>().Value);
        Assert.Contains(AnalysisOptions.SectionName, failure.Message);
    }

    [Fact]
    public void AddMomosWorker_BindsCredentialedRepositoriesFromConfiguration_AndDefaultsToNone()
    {
        var empty = new ServiceCollection();
        empty.AddMomosWorker(new ConfigurationBuilder().Build());
        using var emptyProvider = empty.BuildServiceProvider();
        var listed = new ServiceCollection();
        listed.AddMomosWorker(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{GitCredentialOptions.SectionName}:CredentialedRepositories:0"] = "https://github.com/acme/",
            })
            .Build());
        using var listedProvider = listed.BuildServiceProvider();

        Assert.Empty(emptyProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitCredentialOptions>>().Value.CredentialedRepositories);
        Assert.Equal(["https://github.com/acme/"],
            listedProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitCredentialOptions>>().Value.CredentialedRepositories);
    }

    /// <summary>
    /// Runs <c>git</c> hermetically: the machine's global and system config are cut off
    /// and the commit identity is supplied through the environment. Without this the
    /// seed commit depends on whatever <c>user.name</c>/<c>user.email</c> the machine
    /// happens to have — present on a developer box, absent on a CI runner, where
    /// <c>git commit</c> fails with "Committer identity unknown" (exit 128).
    /// <c>--author</c> alone does not cover it: it sets the author, not the committer.
    /// Cutting off the config also keeps other ambient settings (<c>commit.gpgsign</c>,
    /// hooks paths, <c>init.defaultBranch</c>) from leaking into the fixture.
    /// </summary>
    private static async Task RunGitAsync(string workingDirectory, params string[] args)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("git", args)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // A path that never exists: git treats a missing config file as empty.
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(workingDirectory, ".no-global-gitconfig");
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_AUTHOR_NAME"] = "test";
        startInfo.Environment["GIT_AUTHOR_EMAIL"] = "test@example.invalid";
        startInfo.Environment["GIT_COMMITTER_NAME"] = "test";
        startInfo.Environment["GIT_COMMITTER_EMAIL"] = "test@example.invalid";

        var process = System.Diagnostics.Process.Start(startInfo)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }
}
