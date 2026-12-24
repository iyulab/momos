using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>
/// The files of the repository as the tester who prepared the sandbox left them. Each tester after that begins
/// from here: a test left behind that does not compile stops everyone who builds the same project next.
/// </summary>
/// <remarks>An index of its own holds it, so neither the repository's index nor its history shows anything of it.
/// What the repository ignores stays, and with it what was built.</remarks>
public sealed class WorkspaceBaseline
{
    private const string Index = "export GIT_INDEX_FILE=\"$(git rev-parse --absolute-git-dir)/momos-baseline\"";
    private const string Take = $"cd \"$(git rev-parse --show-toplevel)\" && cp \"$(git rev-parse --git-path index)\" \"$(git rev-parse --absolute-git-dir)/momos-baseline\" && {Index} && git add -A";

    // Without that index every file would count as added.
    private const string Restore = $"cd \"$(git rev-parse --show-toplevel)\" && {Index} && [ -s \"$GIT_INDEX_FILE\" ] && git ls-files -o -z --exclude-standard | xargs -0 rm -rf -- && git checkout-index -f -a -q";

    private readonly IExecutionRuntimeProvider _runtime;
    private readonly ExecutionSessionHandle _session;

    private WorkspaceBaseline(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session) => (_runtime, _session) = (runtime, session);

    /// <summary>Remembers the files as they are; null when the workspace is no repository.</summary>
    public static async Task<WorkspaceBaseline?> TakeAsync(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session, CancellationToken cancellationToken) =>
        (await runtime.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", Take]), cancellationToken)).Success ? new(runtime, session) : null;

    /// <summary>Puts every file back and removes the ones that were added.</summary>
    /// <returns>Whether that worked.</returns>
    public async Task<bool> RestoreAsync(CancellationToken cancellationToken) =>
        (await _runtime.ExecuteAsync(_session, new ExecutionCommand("sh", ["-c", Restore]), cancellationToken)).Success;
}
