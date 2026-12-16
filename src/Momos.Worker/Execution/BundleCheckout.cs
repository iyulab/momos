using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Momos.Worker.Execution;

/// <summary>
/// Fetches the repository on the Worker's machine and hands it to the sandbox as one git bundle, for a
/// sandbox that cannot reach the repository's host. The repository credential never enters the sandbox.
/// </summary>
/// <remarks>
/// The Worker only fetches: the clone is bare, so nothing of the repository is written out as files and
/// none of its hooks, filters or submodules run here. git is cut off from this account's own
/// configuration and home directory — otherwise a credential the operator never listed could answer for a
/// repository — and may use HTTP(S) alone, so a repository URL cannot name a path on this machine.
/// </remarks>
public sealed class BundleCheckout(
    IExecutionRuntimeProvider runtime,
    ISessionFileUpload files,
    IGitCredentialSource gitCredentials,
    ILogger<BundleCheckout> logger) : IRepositoryCheckout
{
    private const string BundlePath = "/tmp/momos-repository.bundle";

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(15);

    /// <summary>What <c>GIT_ALLOW_PROTOCOL</c> is set to; a test fetches from a directory.</summary>
    internal string AllowedProtocols { get; init; } = "https:http";

    public async Task CheckOutAsync(
        ExecutionSessionHandle session,
        string repositoryUrl,
        string? commitRef,
        CancellationToken cancellationToken = default)
    {
        var credential = await gitCredentials.GetAsync(repositoryUrl, cancellationToken);
        logger.LogInformation(
            "Fetching {RepositoryUrl} for session {SessionId} {CredentialUse}",
            repositoryUrl, session.SessionId, GitCloneCommand.DescribeUse(credential));

        var scratch = Directory.CreateTempSubdirectory("momos-fetch-").FullName;
        try
        {
            var (fetched, fetchError) = await RunGitAsync(
                scratch, GitCloneCommand.CreateBare(repositoryUrl, credential, "repository.git"), cancellationToken);
            if (!fetched)
            {
                throw GitCloneCommand.Failure(repositoryUrl, fetchError, credential);
            }

            var (bundled, bundleError) = await RunGitAsync(
                scratch,
                new ExecutionCommand("git", ["--git-dir=repository.git", "bundle", "create", "--quiet", "repository.bundle", "--all"]),
                cancellationToken);
            if (!bundled)
            {
                throw new RunFailedException($"Failed to check out {repositoryUrl}: {bundleError}", FailureCause.TargetRepository);
            }

            await using var bundle = File.OpenRead(Path.Combine(scratch, "repository.bundle"));
            logger.LogInformation("Uploading {RepositoryUrl} to session {SessionId} ({Bytes} bytes)", repositoryUrl, session.SessionId, bundle.Length);
            await files.UploadAsync(session, BundlePath, bundle, cancellationToken);
        }
        finally
        {
            DeleteScratch(scratch);
        }

        await RunInSandboxAsync(session, repositoryUrl, ["clone", "--", BundlePath, "."], cancellationToken);
        // The checkout names the repository it came from, as a clone of it would.
        await RunInSandboxAsync(session, repositoryUrl, ["remote", "set-url", "origin", repositoryUrl], cancellationToken);
        await CommitCheckout.SwitchToAsync(runtime, session, commitRef, cancellationToken);
    }

    private async Task RunInSandboxAsync(ExecutionSessionHandle session, string repositoryUrl, string[] args, CancellationToken cancellationToken)
    {
        var result = await runtime.ExecuteAsync(session, new ExecutionCommand("git", args), cancellationToken);
        if (!result.Success)
        {
            throw new RunFailedException($"Failed to unpack {repositoryUrl} in the sandbox: {result.Error}", FailureCause.Environment);
        }
    }

    private async Task<(bool Success, string Error)> RunGitAsync(string scratch, ExecutionCommand command, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(command.Name, command.Args)
        {
            WorkingDirectory = scratch,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["HOME"] = start.Environment["USERPROFILE"] = scratch;
        start.Environment.Remove("XDG_CONFIG_HOME");
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(scratch, "no-such-config");
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_ALLOW_PROTOCOL"] = AllowedProtocols;
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_ASKPASS"] = start.Environment["SSH_ASKPASS"] = "";
        foreach (var (name, value) in command.Environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FetchTimeout);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git could not be started");
        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, error);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode == 0, (await error).Trim());
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException($"git did not finish within {FetchTimeout}.");
        }
    }

    private void DeleteScratch(string scratch)
    {
        try
        {
            // git leaves its object files read-only, which Windows refuses to delete.
            foreach (var file in new DirectoryInfo(scratch).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                file.IsReadOnly = false;
            }

            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {Directory}", scratch);
        }
    }
}
