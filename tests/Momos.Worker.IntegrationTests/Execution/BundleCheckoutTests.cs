using Microsoft.Extensions.Logging;
using Momos.Worker.Execution;

namespace Momos.Worker.IntegrationTests.Execution;

/// <summary>Real git on both sides: the Worker fetches a repository from a directory, and a session that is
/// never told that directory unpacks the bundle.</summary>
public sealed class BundleCheckoutTests : IAsyncLifetime
{
    private sealed class Credentials(GitCredential? credential = null) : IGitCredentialSource
    {
        public Task<GitCredential?> GetAsync(string repositoryUrl, CancellationToken cancellationToken = default) => Task.FromResult(credential);
    }

    /// <summary>What the session was told to run.</summary>
    private sealed class Sandbox(LocalProcessExecutionRuntimeProvider inner) : IExecutionRuntimeProvider
    {
        public List<ExecutionCommand> Commands { get; } = [];

        public Task<ExecutionSessionHandle> CreateSessionAsync(ExecutionSessionRequest request, CancellationToken cancellationToken = default) =>
            inner.CreateSessionAsync(request, cancellationToken);

        public Task<ExecutionCommandResult> ExecuteAsync(ExecutionSessionHandle session, ExecutionCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return inner.ExecuteAsync(session, command, cancellationToken);
        }

        public Task CloseSessionAsync(ExecutionSessionHandle session, CancellationToken cancellationToken = default) =>
            inner.CloseSessionAsync(session, cancellationToken);
    }

    private sealed class RecordingLogger : ILogger<BundleCheckout>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private readonly RecordingLogger _log = new();
    private readonly string _directory = Directory.CreateTempSubdirectory("momos-bundle-").FullName;
    private readonly LocalProcessExecutionRuntimeProvider _processes = new();
    private Sandbox _sandbox = null!;
    private ExecutionSessionHandle _session = null!;

    private string Repository => Path.Combine(_directory, "source");

    public async ValueTask InitializeAsync()
    {
        _sandbox = new Sandbox(_processes);
        _session = await _sandbox.CreateSessionAsync(new ExecutionSessionRequest("dotnet"));
        Directory.CreateDirectory(Repository);
        await SourceGit("init", "-q", "-b", "main");
        await CommitAsync("first");
        await CommitAsync("second");
        await SourceGit("branch", "side", "HEAD~1");
    }

    public ValueTask DisposeAsync()
    {
        _processes.Dispose();
        foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.IsReadOnly = false;
        }

        Directory.Delete(_directory, recursive: true);
        return ValueTask.CompletedTask;
    }

    private async Task CommitAsync(string text)
    {
        await File.WriteAllTextAsync(Path.Combine(Repository, "file.txt"), text);
        await SourceGit("add", ".");
        await SourceGit("commit", "-q", "-m", text);
    }

    private async Task<string> SourceGit(params string[] args)
    {
        var result = await LocalProcessExecutionRuntimeProvider.RunAsync(Repository, new ExecutionCommand("git", args));
        Assert.True(result.Success, result.Error);
        return result.Output!.Trim();
    }

    private async Task<string> SessionGit(params string[] args) =>
        (await _processes.ExecuteAsync(_session, new ExecutionCommand("git", args))).Output!.Trim();

    private BundleCheckout Checkout(string allowedProtocols = "file", GitCredential? credential = null) =>
        new(_sandbox, _processes, new Credentials(credential), _log) { AllowedProtocols = allowedProtocols };

    [Fact]
    public async Task TheCheckout_IsWhatACloneWouldLeave()
    {
        await Checkout().CheckOutAsync(_session, Repository, null, TestContext.Current.CancellationToken);

        Assert.Equal(await SourceGit("rev-parse", "main"), await SessionGit("rev-parse", "HEAD"));
        Assert.Equal("main", await SessionGit("branch", "--show-current"));
        Assert.Equal(Repository, await SessionGit("remote", "get-url", "origin"));
        Assert.Equal("", await SessionGit("status", "--porcelain"));
    }

    [Fact]
    public async Task OnlyTheInspectedHistoryIsHandedOver_WithItsTags()
    {
        await SourceGit("tag", "v1", "main~1");
        await SourceGit("checkout", "-q", "side");
        await CommitAsync("unfinished");
        await SourceGit("tag", "draft");
        var unfinished = await SourceGit("rev-parse", "side");
        await SourceGit("checkout", "-q", "main");

        await Checkout().CheckOutAsync(_session, Repository, null, TestContext.Current.CancellationToken);
        var atCommit = await _sandbox.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), TestContext.Current.CancellationToken);
        await Checkout().CheckOutAsync(atCommit, Repository, "v1", TestContext.Current.CancellationToken);

        Assert.Equal("v1", await SessionGit("tag", "--list"));
        Assert.Equal("2", await SessionGit("rev-list", "--count", "--all"));
        Assert.False((await _processes.ExecuteAsync(_session, new ExecutionCommand("git", ["cat-file", "-e", unfinished]), TestContext.Current.CancellationToken)).Success);
        Assert.Equal("1", (await _processes.ExecuteAsync(atCommit, new ExecutionCommand("git", ["rev-list", "--count", "--all"]), TestContext.Current.CancellationToken)).Output!.Trim());
    }

    [Fact]
    public async Task ACommit_IsCheckedOut_AndOneThatDoesNotExistIsTheRepositorysFailure()
    {
        var first = await SourceGit("rev-parse", "main~1");
        await Checkout().CheckOutAsync(_session, Repository, first, TestContext.Current.CancellationToken);
        Assert.Equal(first, await SessionGit("rev-parse", "HEAD"));

        var other = await _sandbox.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), TestContext.Current.CancellationToken);
        var missing = await Assert.ThrowsAsync<RunFailedException>(() => Checkout().CheckOutAsync(other, Repository, "no-such-ref", TestContext.Current.CancellationToken));
        Assert.Equal(FailureCause.TargetRepository, missing.Cause);
        var flag = await Assert.ThrowsAsync<RunFailedException>(() => Checkout().CheckOutAsync(other, Repository, "--all", TestContext.Current.CancellationToken));
        Assert.Equal(FailureCause.TargetRepository, flag.Cause);
    }

    [Fact]
    public async Task TheCredential_NeverEntersTheSandbox()
    {
        await Checkout(credential: new GitCredential("example.com", "worker", "s3cret")).CheckOutAsync(_session, Repository, null, TestContext.Current.CancellationToken);

        Assert.All(_sandbox.Commands, c => Assert.Null(c.Environment));
        Assert.DoesNotContain(_sandbox.Commands, c => c.Args.Any(a => a.Contains("s3cret", StringComparison.Ordinal)));
        Assert.Contains(_log.Messages, m => m.Contains("with the Worker's credential for example.com", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Messages, m => m.Contains("s3cret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARepositoryUrl_CannotNameAPathOnTheWorkersMachine()
    {
        var url = new Uri(Repository).AbsoluteUri;

        var refused = await Assert.ThrowsAsync<RunFailedException>(() => Checkout(allowedProtocols: "https:http").CheckOutAsync(_session, url, null, TestContext.Current.CancellationToken));

        Assert.Contains("not allowed", refused.Message);
        Assert.Empty(_sandbox.Commands);
    }
}
