using System.Formats.Tar;
using CodeBeaker.Commands.Models;
using CodeBeaker.Core.Interfaces;
using CodeBeaker.Core.Models;

namespace Momos.Worker.Execution;

/// <summary>
/// Adapts code-beaker's <see cref="ISessionManager"/> to <see cref="IExecutionRuntimeProvider"/> —
/// a thin wrapper, not a reimplementation: sandboxing, resource limits, and command
/// execution all stay code-beaker's responsibility.
///
/// Wired directly into <c>Momos.Worker</c>'s own DI container (<c>AddMomosWorker</c>) as a
/// native in-process tool rather than a separate MCP server process, so code-beaker's
/// process-local <c>InMemorySessionStore</c> living in the same process as the sessions it
/// tracks is exactly what this needs.
/// </summary>
public sealed class CodeBeakerExecutionRuntimeProvider(ISessionManager sessionManager) : IExecutionRuntimeProvider, ISessionFileUpload
{
    /// <summary>
    /// The network stays on: installing the target repository's dependencies needs it. File paths are
    /// not held to the workspace: the container is the boundary, and the repository's bundle is put
    /// beside the workspace, not in it.
    /// </summary>
    public static SecurityConfig DefaultSecurityConfig => new()
    {
        SandboxRestrictFilesystem = false,
        SandboxDisableNetwork = false,
    };

    // NuGet asks each certificate issuer whether a package's signature was revoked. Where the sandbox may only reach
    // the package source, every such question waits for its timeout, and a restore of seconds takes minutes of the
    // inspection. Signatures are still verified; only that question is left out.
    private static readonly Dictionary<string, string> SandboxEnvironment = new(StringComparer.Ordinal)
    {
        ["NUGET_CERT_REVOCATION_MODE"] = "offline",
    };

    /// <summary>A server, the development server of its screens and a build at the same time filled 2 GB.</summary>
    public const long DefaultMemoryLimitMB = 4096;

    private static readonly TimeSpan AfterLimit = TimeSpan.FromSeconds(15);

    public async Task<ExecutionSessionHandle> CreateSessionAsync(
        ExecutionSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = new SessionConfig
        {
            Language = request.Language,
            MemoryLimitMB = DefaultMemoryLimitMB,
            Security = DefaultSecurityConfig,
        };

        var session = await sessionManager.CreateSessionAsync(config, cancellationToken);

        return new ExecutionSessionHandle(session.SessionId);
    }

    public async Task<ExecutionCommandResult> ExecuteAsync(
        ExecutionSessionHandle session,
        ExecutionCommand command,
        CancellationToken cancellationToken = default)
    {
        // Ended inside the sandbox: a call given up from outside leaves the process running there.
        var limited = command.Limit is not { } most ? command : command with
        {
            Name = "sh",
            Args = ["-c", $"command -v timeout > /dev/null || exec \"$@\"; exec timeout -k 5 {(int)Math.Ceiling(most.TotalSeconds)} \"$@\"", "sh", command.Name, .. command.Args],
        };
        var shellCommand = new ExecuteShellCommand
        {
            CommandName = limited.Name,
            Args = [.. limited.Args],
            WorkingDirectory = command.WorkingDirectory,
            Environment = Merge(command.Environment),
        };

        // A process it left in the background may hold its output open after it ended itself.
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (command.Limit is { } limit)
        {
            late.CancelAfter(limit + AfterLimit);
        }

        CommandResult result;
        try
        {
            result = await sessionManager.ExecuteInSessionAsync(session.SessionId, shellCommand, late.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ExecutionCommandResult(false, null, Stopped(command.Limit!.Value), (int)(command.Limit.Value + AfterLimit).TotalMilliseconds);
        }

        // Null when the command never finished (it timed out, or could not be started). A command that
        // succeeded may still have written to stderr, which the result's own error leaves out.
        var output = result.Result as ShellCommandOutput;
        var error = string.IsNullOrEmpty(output?.Stderr) ? result.Error : output.Stderr;
        // Whatever it ended with: not every timeout program says by its exit code that it had to act.
        var stopped = command.Limit is { } allowed && result.DurationMs >= allowed.TotalMilliseconds;
        if (stopped)
        {
            error = string.Join('\n', new[] { Stopped(command.Limit!.Value), output?.Stderr }.Where(t => !string.IsNullOrEmpty(t)));
        }

        return new ExecutionCommandResult(result.Success && !stopped, output?.Stdout, error, result.DurationMs);
    }

    private static string Stopped(TimeSpan limit) => $"the command was stopped after {limit.TotalSeconds:0} s, the longest one may run here";

    public async Task UploadAsync(ExecutionSessionHandle session, string path, Stream content, CancellationToken cancellationToken = default)
    {
        // Through a file: the archive's length is asked for before it is sent, and a repository need not fit in memory.
        await using var archive = new FileStream(
            Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 80 * 1024, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        var slash = path.LastIndexOf('/');
        await using (var tar = new TarWriter(archive, leaveOpen: true))
        {
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, path[(slash + 1)..]) { DataStream = content }, cancellationToken);
        }

        archive.Position = 0;
        var result = await sessionManager.ImportArchiveAsync(session.SessionId, archive, slash > 0 ? path[..slash] : "/", cancellationToken);
        if (!result.Success)
        {
            throw new InvalidOperationException($"Failed to write {path} in the sandbox: {result.Error}");
        }
    }

    public Task CloseSessionAsync(ExecutionSessionHandle session, CancellationToken cancellationToken = default) =>
        sessionManager.CloseSessionAsync(session.SessionId, cancellationToken);

    private static Dictionary<string, string> Merge(IReadOnlyDictionary<string, string>? command)
    {
        var merged = new Dictionary<string, string>(SandboxEnvironment, StringComparer.Ordinal);
        foreach (var (name, value) in command ?? new Dictionary<string, string>())
        {
            merged[name] = value;
        }

        return merged;
    }
}
