using System.Formats.Tar;
using CodeBeaker.Commands.Models;
using CodeBeaker.Core.Interfaces;
using CodeBeaker.Core.Models;
using CodeBeaker.Core.Runtime;
using Microsoft.Extensions.Logging;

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
public sealed class CodeBeakerExecutionRuntimeProvider(
    ISessionManager sessionManager,
    ILogger<CodeBeakerExecutionRuntimeProvider> logger) : IExecutionRuntimeProvider, ISessionFileUpload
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

    /// <summary>Suggested default (2GB) — no pilot data yet to tune it.</summary>
    public const long DefaultMemoryLimitMB = 2048;

    public async Task<ExecutionSessionHandle> CreateSessionAsync(
        ExecutionSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = new SessionConfig
        {
            Language = request.Language,
            MemoryLimitMB = DefaultMemoryLimitMB,
            Security = DefaultSecurityConfig,
            // Left unset, code-beaker's RuntimeSelector defaults to Balanced — a scoring
            // formula that weighs startup time and memory overhead so heavily that a
            // near-zero-overhead runtime (NativeProcessRuntime) wins almost regardless of
            // isolation. Security picks the most isolated *available* runtime instead (e.g.
            // Docker, when its daemon is reachable) and still falls back to whatever is
            // available — including native — when nothing more isolated is, so this never
            // makes a pilot unrunnable on a machine without Docker.
            RuntimePreference = RuntimePreference.Security,
        };

        var session = await sessionManager.CreateSessionAsync(config, cancellationToken);

        if (session.RuntimeType == RuntimeType.NativeProcess)
        {
            // NativeProcessRuntime has no sandboxing of its own — a command run in this
            // session is exactly as isolated as any other process on this machine, so an
            // agent-directed command can affect unrelated processes and data on a shared
            // host. Warning and continuing anyway isn't enough to prevent that, so the
            // fallback is refused rather than merely logged. The session is closed first
            // so an unsandboxed process isn't left running for a caller that never
            // receives its handle.
            logger.LogWarning(
                "Refusing session {SessionId} — no isolated runtime (e.g. Docker) was available for {Language}, only the unsandboxed native runtime",
                session.SessionId, request.Language);
            await sessionManager.CloseSessionAsync(session.SessionId, cancellationToken);
            throw new UnisolatedExecutionRuntimeException(
                $"No isolated runtime (e.g. Docker) was available for {request.Language} — refusing to run unsandboxed on the native runtime.");
        }

        return new ExecutionSessionHandle(session.SessionId);
    }

    public async Task<ExecutionCommandResult> ExecuteAsync(
        ExecutionSessionHandle session,
        ExecutionCommand command,
        CancellationToken cancellationToken = default)
    {
        var shellCommand = new ExecuteShellCommand
        {
            CommandName = command.Name,
            Args = [.. command.Args],
            WorkingDirectory = command.WorkingDirectory,
            Environment = Merge(command.Environment),
        };

        var result = await sessionManager.ExecuteInSessionAsync(session.SessionId, shellCommand, cancellationToken);

        // Null when the command never finished (it timed out, or could not be started). A command that
        // succeeded may still have written to stderr, which the result's own error leaves out.
        var output = result.Result as ShellCommandOutput;
        var error = string.IsNullOrEmpty(output?.Stderr) ? result.Error : output.Stderr;
        return new ExecutionCommandResult(result.Success, output?.Stdout, error, result.DurationMs);
    }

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
