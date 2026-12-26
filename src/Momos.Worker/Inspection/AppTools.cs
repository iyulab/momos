using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.AI;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>
/// Runs the project's application in the sandbox for the testers who use its screens. The Worker starts and ends it, so
/// each of them begins with the same data, and it does not hold on to the database while others reset it.
/// </summary>
public sealed class AppTools(
    IExecutionRuntimeProvider runtime, ExecutionSessionHandle session, IWebRuntimeSession browser, RunOutputLedger outputs, ToolCallTraceSink trace, TimeProvider time)
{
    // In a session of its own, so that everything it starts can be ended together. A process group is written "-123" without
    // "--" before it: not every sh takes that.
    // That the command ended is written down: nobody may collect ended processes in the sandbox, and they then still look alive.
    private const string Start = "rm -f /tmp/momos-app.ended; setsid sh -c 'sh -c \"$1\"; echo > /tmp/momos-app.ended' sh \"$1\" > /tmp/momos-app.log 2>&1 < /dev/null & echo $! > /tmp/momos-app.pid";
    private const string EndStarted = "p=$(cat /tmp/momos-app.pid 2>/dev/null) && [ -n \"$p\" ] && { kill -TERM -\"$p\"; sleep 2; kill -KILL -\"$p\"; } 2>/dev/null; rm -f /tmp/momos-app.pid; true";

    // And whatever else listens in the sandbox: a server that a tester tried out by hand holds the port, or answers the
    // screens in place of the one just started. Services run elsewhere, so all of these are testers' own.
    private const string EndListeners =
        """
        for s in TERM KILL; do
          ended=
          for i in $(cat /proc/net/tcp /proc/net/tcp6 2>/dev/null | awk '$4 == "0A" { print $10 }' | sort -u); do
            for p in /proc/[0-9]*; do
              ls -l "$p/fd" 2>/dev/null | grep -qF "socket:[$i]" && kill -$s "${p#/proc/}" 2>/dev/null && ended=1
            done
          done
          [ -z "$ended" ] || sleep 1
        done; true
        """;
    private const string Listeners =
        """
        for i in $(cat /proc/net/tcp /proc/net/tcp6 2>/dev/null | awk '$4 == "0A" { print $10 }' | sort -u); do
          for p in /proc/[0-9]*; do
            ls -l "$p/fd" 2>/dev/null | grep -qF "socket:[$i]" && tr '\0' ' ' < "$p/cmdline" && echo
          done
        done | sort -u | cut -c 1-200
        """;
    private const string Alive = "[ ! -e /tmp/momos-app.ended ]";
    private const string Said = "tail -c 3000 /tmp/momos-app.log";

    /// <summary>How long it may take until its page opens.</summary>
    private static readonly TimeSpan MaxStart = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);

    private (string Command, Uri Address, int Since)? _started;
    private string? _answer;
    private readonly List<string> _refusals = [];

    /// <summary>The application as it was proved to start; null until then.</summary>
    public RunningApp? App { get; private set; }

    /// <summary>Why it was not taken, each time: the first line only, for what follows is the project's own output.</summary>
    public IReadOnlyList<string> Refusals => _refusals;

    /// <summary>Why there is none, in the tester's own words.</summary>
    public string? Without { get; private set; }

    /// <summary>What the pass that sets it up still owes; null when nothing.</summary>
    public string? Owed() => App is null && Without is null ? HandOver.Owed(InspectionPrompts.AppWrapUp, outputs, _answer) : null;

    public IReadOnlyList<AIFunction> ForSetup() => [AIFunctionFactory.Create(StartApp), AIFunctionFactory.Create(RecordApp), AIFunctionFactory.Create(GiveUpApp)];

    public IReadOnlyList<AIFunction> ForUse() => [AIFunctionFactory.Create(RestartApp)];

    [Description("Start the project's application in the sandbox and wait until its page opens. What this started before is ended first.")]
    public async Task<string> StartApp(
        [Description("One shell line, run from the workspace root, that starts all the application needs and goes on running as long as it is up. What you started by hand is ended first. " +
            "Several processes: start all but the last with &. Do not detach them, and build beforehand, not in here.")] string command,
        [Description("The page to open first, such as http://localhost:5173/.")] string address,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command) || !Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttp || !url.IsLoopback)
        {
            return "Rejected: Command must not be empty, and Address must begin with http://localhost: and a port. The browser opens nothing else.";
        }

        await EndAsync(cancellationToken);
        if (await PageAsync(url, cancellationToken) is not null)
        {
            return _answer = $"Rejected: something else already answers at {url} and could not be ended. Use another port.";
        }

        var (page, problem) = await StartAsync(nameof(StartApp), command.Trim(), url, cancellationToken);
        if (page is null)
        {
            return _answer = problem!;
        }

        _started = (command.Trim(), url, outputs.Count);
        return $"It runs. What it prints goes to /tmp/momos-app.log: look there first when a page or a request fails. The browser shows:\n{page}";
    }

    [Description("Hand the running application over to the testers after you. It is ended and started once more before it is taken.")]
    public async Task<string> RecordApp(
        [Description("How to sign in — where, with which name and password — and which records are there to work with.")] string notes,
        [Description("A line that the browser showed you inside the application, copied exactly: on a page behind the sign-in if there is one, something only that page shows.")] string shown,
        CancellationToken cancellationToken = default)
    {
        if (_started is not { } started)
        {
            return "Rejected: call StartApp first.";
        }

        if (string.IsNullOrWhiteSpace(notes))
        {
            return "Rejected: Notes must not be empty. The testers after you see nothing else of what you did.";
        }

        // Whoever cannot get in tries nothing: that the first page opens says little when it asks for a name.
        var (found, problem) = await outputs.FindAsync(shown ?? string.Empty, cancellationToken, started.Since);
        if (found is null || !found.Source.StartsWith("browser_", StringComparison.Ordinal))
        {
            return Refuse($"Rejected: Shown must come from the browser, after StartApp. {problem ?? "This is what a command returned."} "
                + "Open the application with the browser_* tools, sign in, and copy a whole line of the page you get to, or several.");
        }

        // The screens were handed on once without the server behind them: a tester had started that by hand, and it still ran.
        await ShellAsync(EndStarted, null, cancellationToken);
        if ((await ShellAsync(Listeners, null, cancellationToken)).Output?.Trim() is { Length: > 0 } others)
        {
            return Refuse($"Rejected: this still listens after everything StartApp started was ended:\n{others}\nYou started it yourself or the command detached it; the testers after you will not have it. "
                + "Let the command start all that the application needs, call StartApp with it, and sign in again.");
        }

        (var page, problem) = await StartAsync(nameof(RecordApp), started.Command, started.Address, cancellationToken);
        if (page is null)
        {
            return Refuse($"Rejected: it did not start a second time.\n{problem}");
        }

        // Taken at the first sight of its inside: testers who first wanted it full of records ran out of tokens and left nothing.
        var again = App is not null;
        App = new RunningApp(started.Command, started.Address.ToString(), notes.Trim());
        return again ? "It starts again. Recorded. Finish now."
            : "It starts again. Recorded: the testers after you have it. If the screens named to you are empty, you may let the command put a few records in and record it once more; otherwise finish now.";
    }

    private string Refuse(string why)
    {
        _refusals.Add(why.Split('\n')[0]);
        return _answer = why;
    }

    [Description("Stop here: the project has no screens that open in a browser, or you cannot get them to run in this sandbox.")]
    public string GiveUpApp([Description("Why, and what you tried.")] string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "Rejected: Reason must not be empty.";
        }

        Without = reason.Trim();
        return "Noted. Finish now.";
    }

    [Description("Start the application again as it was at the beginning of your task. Only when it no longer answers, or when you need its first data back.")]
    public async Task<string> RestartApp(CancellationToken cancellationToken = default) =>
        await RestartAsync(cancellationToken) ? "It runs again." : "It did not start. Go on with what you have, or drop the suspicion with cannotBeRun.";

    /// <summary>Starts it anew; false when it does not open.</summary>
    public async Task<bool> RestartAsync(CancellationToken cancellationToken)
    {
        await EndAsync(cancellationToken);
        return App is { } app && (await StartAsync(nameof(RestartApp), app.Command, new Uri(app.Address), cancellationToken)).Page is not null;
    }

    public async Task EndAsync(CancellationToken cancellationToken)
    {
        await ShellAsync(EndStarted, null, cancellationToken);
        await ShellAsync(EndListeners, null, cancellationToken);
    }

    private async Task<(string? Page, string? Problem)> StartAsync(string tool, string command, Uri address, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var began = time.GetTimestamp();
        await ShellAsync(Start, command, cancellationToken);
        string? page;
        string? problem = null;
        while ((page = await PageAsync(address, cancellationToken)) is null)
        {
            var over = time.GetElapsedTime(began) >= MaxStart;
            if (over || !(await ShellAsync(Alive, null, cancellationToken)).Success)
            {
                problem = $"{(over ? $"{address} did not open within {MaxStart.TotalMinutes:0} minutes" : "The command ended")}. It printed:\n{(await ShellAsync(Said, null, cancellationToken)).Output}";
                await EndAsync(cancellationToken);
                break;
            }

            await Task.Delay(Pause, time, cancellationToken);
        }

        // Without the command: it may carry a password of the test database.
        trace.Add(new ToolCallEntry(tool, address.GetLeftPart(UriPartial.Path), page is not null, (int)watch.ElapsedMilliseconds));
        return (page, problem);
    }

    /// <summary>What the browser shows at <paramref name="address"/>; null when nothing answers there.</summary>
    private async Task<string?> PageAsync(Uri address, CancellationToken cancellationToken)
    {
        try
        {
            var opened = await CallAsync("browser_navigate", new() { ["url"] = address.ToString() }, cancellationToken);
            return opened.Contains("### Error", StringComparison.Ordinal) ? null : await CallAsync("browser_snapshot", [], cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<string> CallAsync(string tool, Dictionary<string, object?> arguments, CancellationToken cancellationToken) =>
        TracedBrowserTool.Text(await browser.Tools.Single(t => t.Name == tool).InvokeAsync(new AIFunctionArguments(arguments), cancellationToken));

    private Task<ExecutionCommandResult> ShellAsync(string script, string? argument, CancellationToken cancellationToken) =>
        runtime.ExecuteAsync(session, new ExecutionCommand("sh", argument is null ? ["-c", script] : ["-c", script, "sh", argument]), cancellationToken);
}
