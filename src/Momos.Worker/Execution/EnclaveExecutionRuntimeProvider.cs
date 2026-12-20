using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YEnclave;

namespace Momos.Worker.Execution;

/// <summary>
/// Opens each session as a Y-Enclave lease: one enclave per session, deleted when the session
/// closes. Nothing of the Worker's goes in — no key, no repository credential — so what the
/// inspected code can reach is what the preset lets it reach.
/// </summary>
public sealed class EnclaveExecutionRuntimeProvider(
    IEnclaveControl control,
    IOptions<EnclaveOptions> options,
    TimeProvider time,
    ILogger<EnclaveExecutionRuntimeProvider> logger) : IExecutionRuntimeProvider, ISessionFileUpload
{
    private const string DefaultWorkspace = "/workspace";

    private readonly ConcurrentDictionary<string, IEnclaveSession> _sessions = new(StringComparer.Ordinal);

    /// <summary>
    /// <see cref="ExecutionSessionRequest.Language"/> is not used: the preset names the image.
    /// </summary>
    public async Task<ExecutionSessionHandle> CreateSessionAsync(ExecutionSessionRequest request, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var lease = await control.Enclaves.CreateAsync(
            new EnclaveCreate(settings.Preset!, TimePolicy: new TimePolicy(ExpiresAt: time.GetUtcNow() + settings.Lifetime)),
            cancellationToken);
        try
        {
            lease = await WaitUntilRunningAsync(lease.Id, settings.StartTimeout, cancellationToken);
            if (lease.Isolation.Downgraded)
            {
                throw new UnisolatedExecutionRuntimeException(
                    $"The enclave was given {lease.Isolation.Actual} isolation where its preset asks for {lease.Isolation.Requested} — refusing to run in it.");
            }

            _sessions[lease.Id] = await control.Enclaves.ConnectAsync(lease.Id, cancellationToken: cancellationToken);
            logger.LogInformation("Opened enclave {EnclaveId} from preset {Preset}", lease.Id, settings.Preset);
            return new ExecutionSessionHandle(lease.Id);
        }
        catch
        {
            await DeleteAsync(lease.Id);
            throw;
        }
    }

    public async Task<ExecutionCommandResult> ExecuteAsync(
        ExecutionSessionHandle session, ExecutionCommand command, CancellationToken cancellationToken = default)
    {
        var enclave = Find(session);
        var limit = options.Value.CommandTimeout;
        var result = await enclave.ExecAsync(
            new ExecRequest(
                ProcessCommand.Exec([command.Name, .. command.Args]),
                Cwd: WorkingDirectory(enclave, command.WorkingDirectory),
                Env: command.Environment,
                TimeoutSeconds: (int)Math.Ceiling(limit.TotalSeconds)),
            cancellationToken);

        // Cut output is a failure, not a shorter success: a listing that silently lost its end would
        // be read as the whole.
        var error = result switch
        {
            { TimedOut: true } => $"the command was stopped after {result.DurationMs / 1000} s, the longest one may run here",
            { Truncated: true } => $"the command wrote more than {enclave.Info.Limits.MaxExecOutputBytes} bytes, the most one may return here",
            { ExitCode: 0 } => null,
            { ExitCode: { } code } => $"exit code {code}",
            _ => "the command was killed",
        };
        var stderr = result is { TimedOut: false, Stderr.Length: > 0 } ? result.Stderr : null;
        return new ExecutionCommandResult(
            error is null,
            result.TimedOut ? null : result.Stdout,
            result.TimedOut || result.Truncated ? string.Join('\n', new[] { error, stderr }.OfType<string>()) : stderr ?? error,
            (int)Math.Min(result.DurationMs, int.MaxValue));
    }

    public async Task UploadAsync(ExecutionSessionHandle session, string path, Stream content, CancellationToken cancellationToken = default) =>
        await Find(session).Files.WriteAsync(path, content, cancellationToken: cancellationToken);

    public async Task CloseSessionAsync(ExecutionSessionHandle session, CancellationToken cancellationToken = default)
    {
        if (_sessions.TryRemove(session.SessionId, out var enclave))
        {
            await enclave.DisposeAsync();
            await DeleteAsync(session.SessionId);
        }
    }

    private static string WorkingDirectory(IEnclaveSession enclave, string? relative)
    {
        var workspace = enclave.Info.WorkspaceMount ?? DefaultWorkspace;
        return string.IsNullOrEmpty(relative) ? workspace
            : relative.StartsWith('/') ? relative
            : $"{workspace.TrimEnd('/')}/{relative}";
    }

    private async Task<Enclave> WaitUntilRunningAsync(string enclaveId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await control.Enclaves.WaitForStateAsync(enclaveId, EnclaveState.Running, timeout, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The enclave did not start within {timeout}.");
        }
    }

    private IEnclaveSession Find(ExecutionSessionHandle session) =>
        _sessions.TryGetValue(session.SessionId, out var enclave)
            ? enclave
            : throw new InvalidOperationException($"Unknown session {session.SessionId}.");

    // Never cancelled and never throws: it runs on the way out of a run that already has an outcome,
    // and a lease it could not delete ends at its expiry.
    private async Task DeleteAsync(string enclaveId)
    {
        try
        {
            await control.Enclaves.DeleteAsync(enclaveId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is EnclaveException or HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Enclave {EnclaveId} could not be deleted; it ends when its lease expires", enclaveId);
        }
    }
}
