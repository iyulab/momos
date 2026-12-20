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
/// <para>
/// The sandbox gets the inspected commit with its whole history, and the tags in that history — a build
/// may take its version from them, and the analysis counts and cites commits, which a cut history would
/// make wrong without a sign. Other branches stay out: nothing about the inspected commit is read from them.
/// </para>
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
            var (fetched, _, fetchError) = await RunGitAsync(
                scratch, GitCloneCommand.CreateBare(repositoryUrl, credential, "repository.git"), cancellationToken);
            if (!fetched)
            {
                throw GitCloneCommand.Failure(repositoryUrl, fetchError, credential);
            }

            await BundleAsync(scratch, repositoryUrl, commitRef, cancellationToken);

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
    }

    // HEAD of the bare clone decides what the sandbox's clone checks out: the default branch, or — moved
    // off it — the one commit the request names.
    private async Task BundleAsync(string scratch, string repositoryUrl, string? commitRef, CancellationToken cancellationToken)
    {
        async Task<string> GitAsync(string failure, string[] args, string? input = null)
        {
            var (success, output, error) = await RunGitAsync(
                scratch, new ExecutionCommand("git", ["--git-dir=repository.git", .. args]), cancellationToken, input);
            return success ? output.Trim() : throw new RunFailedException($"{failure}: {error}", FailureCause.TargetRepository);
        }

        var failure = $"Failed to check out {repositoryUrl}";
        List<string> refs = ["HEAD"];
        if (string.IsNullOrEmpty(commitRef))
        {
            refs.Add(await GitAsync(failure, ["symbolic-ref", "HEAD"]));
        }
        else
        {
            // --end-of-options: a ref that begins with "-" is a ref that does not exist, not a flag.
            var commit = await GitAsync(
                $"Failed to check out commit {commitRef}", ["rev-parse", "--verify", "--end-of-options", $"{commitRef}^{{commit}}"]);
            await GitAsync(failure, ["update-ref", "--no-deref", "HEAD", commit]);
        }

        var tags = await GitAsync(failure, ["for-each-ref", "--merged=HEAD", "--format=%(refname)", "refs/tags"]);
        refs.AddRange(tags.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        await GitAsync(failure, ["bundle", "create", "--quiet", "repository.bundle", "--stdin"], string.Join('\n', refs) + "\n");
    }

    private async Task RunInSandboxAsync(ExecutionSessionHandle session, string repositoryUrl, string[] args, CancellationToken cancellationToken)
    {
        var result = await runtime.ExecuteAsync(session, new ExecutionCommand("git", args), cancellationToken);
        if (!result.Success)
        {
            throw new RunFailedException($"Failed to unpack {repositoryUrl} in the sandbox: {result.Error}", FailureCause.Environment);
        }
    }

    private async Task<(bool Success, string Output, string Error)> RunGitAsync(
        string scratch, ExecutionCommand command, CancellationToken cancellationToken, string? input = null)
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
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await Task.WhenAll(output, error);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode == 0, await output, (await error).Trim());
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
