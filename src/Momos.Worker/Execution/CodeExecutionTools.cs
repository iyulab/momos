using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Momos.Worker.Execution;

/// <summary>
/// Exposes <see cref="IExecutionRuntimeProvider"/>'s sandboxed command execution as a
/// native in-process agent tool — wrapped with
/// <c>Microsoft.Extensions.AI.AIFunctionFactory.Create</c> at the call site, the same
/// pattern <c>IronHive.Agent</c>'s own built-in tools use for their file/shell
/// capabilities. No MCP transport is involved: the capability is already in-process
/// (code-beaker is a direct project dependency), so nothing needs to cross a process
/// boundary to reach it.
/// <para>
/// <paramref name="maxOutputChars"/>, when set, caps what one command returns to the agent: every
/// returned output stays in the conversation the model is sent again on each turn, so a whole file
/// listing would crowd out the work, or exceed the model's context window outright. The middle is
/// what goes — a test or build run names its failures and totals at the end.
/// </para>
/// <para>
/// <paramref name="outputs"/>, when set, gets every command's whole output, so that what a finding
/// quotes can be checked against it. <paramref name="refuse"/> may answer a command instead of it being run.
/// </para>
/// </summary>
public sealed class CodeExecutionTools(
    IExecutionRuntimeProvider runtimeProvider,
    ExecutionSessionHandle session,
    ToolCallTraceSink trace,
    ILogger<CodeExecutionTools> logger,
    int? maxOutputChars = null,
    RunOutputLedger? outputs = null,
    Func<CommandKind, string, CancellationToken, ValueTask<string?>>? refuse = null)
{
    /// <summary>More characters than the note in a capped output takes.</summary>
    public const int TruncationNoteRoom = 400;

    /// <summary>An agent started a server this way, and its pass waited for the end of it until its time was over.</summary>
    private static readonly TimeSpan MaxRun = TimeSpan.FromMinutes(5);

    // The command runs as a program with an argument list, not as a shell line — said plainly,
    // because an agent otherwise puts a whole line, pipes included, into command and it fails.
    [Description("Run one program inside the sandboxed workspace and return its output. No shell reads the call: put the program in " +
        "command and each argument in args, e.g. command \"git\", args [\"log\", \"--oneline\", \"-40\"]. For pipes, redirection or wildcards, " +
        "run a shell yourself: command \"sh\", args [\"-c\", \"grep -rn Foo src | head -20\"]. It returns when the program ends, and ends it after five minutes: " +
        "what goes on running, such as a server, belongs in the background with its output in a file.")]
    public async Task<string> RunCommand(
        [Description("The program alone, e.g. \"dotnet\", \"ls\" or \"sh\" — never a whole command line.")] string command,
        [Description("The program's arguments, one per element.")] string[]? args = null,
        [Description("Working directory relative to the session workspace root, if not the root itself.")] string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        // A whole line in command is run as the line it is: refusing it only costs another round.
        (command, args) = command.Trim().Any(char.IsWhiteSpace)
            ? ("sh", args is null or [] ? ["-c", command] : ["-c", $"{command} \"$@\"", "sh", .. args])
            : (command.Trim(), args ?? []);
        if (refuse is not null && await refuse(CommandKinds.Of(command, args), string.Join(' ', args), cancellationToken) is { } refusal)
        {
            return refusal;
        }

        var argsJoined = string.Join(' ', args);
        logger.LogInformation(
            "RunCommand: {Command} {Args} (cwd: {WorkingDirectory})",
            command, argsJoined, workingDirectory ?? "(workspace root)");

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await runtimeProvider.ExecuteAsync(
                session,
                new ExecutionCommand(command, args, workingDirectory, Limit: MaxRun),
                cancellationToken);

            // Deliberately no output/error preview here — the inspected target is untrusted
            // and its command output can carry secrets (.env contents, credentials) that must
            // not land in the Worker's own logs, nor in the trace entry below (it is persisted
            // on Host and returned by a public endpoint). The audit trail this log line and
            // trace entry provide is "what ran and whether it succeeded"; "what it showed" is a
            // separate concern that belongs to a finding's Evidence field (ReportFinding), which
            // the agent populates deliberately from output it decided was relevant.
            logger.LogInformation(
                "RunCommand result: {Command} success={Success} ({DurationMs}ms)",
                command, result.Success, result.DurationMs);
            trace.Add(new ToolCallEntry(nameof(RunCommand), $"{command} {argsJoined}".TrimEnd(), result.Success, result.DurationMs));

            outputs?.AddCommand(command, args, result.Output, result.Error);

            return Cap(result.Success
                ? result.Output ?? string.Empty
                : FormatFailure(result));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            trace.Add(new ToolCallEntry(nameof(RunCommand), $"{command} {argsJoined}".TrimEnd(), Success: false, (int)stopwatch.ElapsedMilliseconds));
            throw;
        }
    }

    private string Cap(string output)
    {
        if (maxOutputChars is not { } max || output.Length <= max)
        {
            return output;
        }

        var head = max / 2;
        var tail = max - head;
        return $"{output[..head]}\n[Output truncated: {output.Length} characters in all, the first {head} and the last {tail} shown. Read a narrower part — a line range (command \"sed\", args [\"-n\", \"120,180p\", \"<file>\"]), grep for what you need, or head/tail.]\n{output[^tail..]}";
    }

    /// <summary>
    /// A failed command's stdout is kept alongside its error: tools such as test runners
    /// report their failures on stdout with an empty stderr, leaving only the exit code as the
    /// error — and the output is the evidence the agent has to cite in a finding.
    /// </summary>
    private static string FormatFailure(ExecutionCommandResult result)
    {
        var summary = $"Command failed after {result.DurationMs}ms: {result.Error}";
        return string.IsNullOrEmpty(result.Output)
            ? summary
            : $"{summary}\nstdout:\n{result.Output}";
    }
}
