using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>
/// Runs the project's application in the sandbox for the testers who use its screens. The Worker starts and ends it, so
/// each of them begins with the same data, and it does not hold on to the database while others reset it.
/// </summary>
/// <param name="database">The project's database, if it was set up; made ready before every start. Left to the command that starts
/// the application, that was forgotten: the records then stood in the way of themselves, and were refused at every start but the first.</param>
public sealed partial class AppTools(
    IExecutionRuntimeProvider runtime, ExecutionSessionHandle session, IWebRuntimeSession browser, RunOutputLedger outputs, ToolCallTraceSink trace, TimeProvider time,
    AppDatabase? database = null)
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

    // How much it has printed, and the time that all processes of the sandbox have worked, in hundredths of a second.
    private const string Activity = "wc -c < /tmp/momos-app.log; cat /proc/[0-9]*/stat 2>/dev/null | sed 's/.*) //' | awk '{ t += $12 + $13 } END { print t }'";
    private const long IdleWork = 100;
    private const string Said = "tail -c 3000 /tmp/momos-app.log";
    private const int MaxPrinted = 3_000;
    private const int MaxReadsInARow = 12;

    // Of a tester who puts records in, since the last table that got its first ones. One request or query between them began the
    // count of reads in a row anew, and a whole pass went into reading: two million tokens, and not one record.
    private const int MaxReadsWithoutRecords = 20;
    private const int ReadsForATry = 4;
    private const int MaxTablesListed = 10;
    private const int MaxNeedsListed = 16_000;

    // Also inside of web components, whose fields a plain query does not find.
    private const string AsksForPassword =
        """
        () => {
          const all = root => [...root.querySelectorAll('*')].flatMap(e => e.shadowRoot ? [e, ...all(e.shadowRoot)] : [e]);
          const fields = all(document).filter(e => e.tagName === 'INPUT' && e.type === 'password' && e.getClientRects().length > 0);
          return 'open page ' + location.hostname + ' with ' + fields.length;
        }
        """;

    [GeneratedRegex(@"open page (?<host>[^\s']+) with (?<fields>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex OpenPage();

    // The code that ran follows in the same answer, but not as a string of its own after the heading.
    [GeneratedRegex(@"### Result\s+(?<text>""\d+ \S+ \S+ (?:[^""\\]|\\.)*"")", RegexOptions.CultureInvariant)]
    private static partial Regex Returned();

    /// <summary>How long it may take until its page opens.</summary>
    private static readonly TimeSpan MaxStart = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);

    /// <summary>How long it may print nothing and do nothing before its page is no longer waited for. A server that ended next to
    /// one that stayed up was waited for to the end three times, nine of the twelve minutes that the pass had.</summary>
    internal TimeSpan MaxIdle { get; init; } = TimeSpan.FromSeconds(45);

    private (string Command, Uri Address)? _started;
    private string? _answer;
    private IReadOnlyList<string> _listed = [];
    private HashSet<string> _answered = [];
    private bool _askedForTheRest;
    private readonly HashSet<string> _tablesAsked = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _kindsStored = [];
    private bool _toldWhatIsLeftOut;
    private IReadOnlyDictionary<string, long>? _rowsBefore;
    private string? _beginnings;
    private int _readsLeft = MaxReadsWithoutRecords;
    private int _tablesFilled;
    private int? _runsWhenRefused;
    private bool _finished;
    private readonly List<string> _refusals = [];

    /// <summary>The application as it was proved to start; null until then.</summary>
    public RunningApp? App { get; private set; }

    /// <summary>Why it was not taken, each time: the first line only, for what follows is the project's own output.</summary>
    public IReadOnlyList<string> Refusals => _refusals;

    /// <summary>Why there is none, in the tester's own words.</summary>
    public string? Without { get; private set; }

    /// <summary>What the pass that sets it up still owes; null when nothing.</summary>
    public string? Owed() => App is null && Without is null ? HandOver.Owed(InspectionPrompts.AppWrapUp, outputs, _answer) : null;

    /// <summary>Why the records did not go in at the last start; null when they did or there are none.</summary>
    public string? NotPutIn { get; private set; }

    /// <summary>What could not be put in, in the tester's own words.</summary>
    public string? WithoutRecords { get; private set; }

    /// <summary>The same for the pass that puts records into it.</summary>
    public string? OwedRecords() => App is null || _finished ? null
        : FillsDatabase ? $"{InspectionPrompts.KeptRecordsWrapUp}\n{Lines(Enumerable.Range(1, _listed.Count))}\nYou have run {outputs.Runs} command(s) so far.{(_answer is null ? "" : $" The last answer was:\n{Clip(_answer)}")}"
        : HandOver.Owed($"{InspectionPrompts.RecordsWrapUp}\n{Lines(Enumerable.Range(1, _listed.Count))}", outputs, _answer);

    /// <summary>What the database asks of the records that the list names, with the command that writes them; null when it names none.</summary>
    public string? NeedsOfListed { get; private set; }

    /// <summary>How often it was started, and its database made what every tester begins with.</summary>
    public int Starts { get; private set; }

    /// <summary>Whether a tester is putting records into a database that is kept as it leaves it, and so writes no script.</summary>
    public bool FillsDatabase => _rowsBefore is not null;

    /// <param name="listed">What the pass was told that testers will do, line by line.</param>
    public async Task<IReadOnlyList<AIFunction>> ForRecordsAsync(IReadOnlyList<string> listed, CancellationToken cancellationToken)
    {
        _listed = listed;
        _rowsBefore = database is null ? null : await database.RowsAsync(cancellationToken);
        (_readsLeft, _tablesFilled, _runsWhenRefused) = (MaxReadsWithoutRecords, 0, null);
        NeedsOfListed = await NeedsOfListedAsync(cancellationToken);
        return FillsDatabase ? [AIFunctionFactory.Create(WhatRecordsNeed), AIFunctionFactory.Create(FinishRecords), AIFunctionFactory.Create(RestartApp)] : [AIFunctionFactory.Create(RecordRecords), AIFunctionFactory.Create(FinishRecords), AIFunctionFactory.Create(RestartApp)];
    }

    // Left to ask for it, one never did: it guessed the fields of requests instead, sixty of them, until its two million tokens were gone,
    // and the record that the first suspicion was about was not there. The lines name their records first and best at the end.
    private async Task<string?> NeedsOfListedAsync(CancellationToken cancellationToken)
    {
        if (_rowsBefore is null)
        {
            return null;
        }

        var words = _listed.Reverse().SelectMany(l => Words().Matches(l).Select(m => m.Value)).ToHashSet(StringComparer.Ordinal);
        for (var tables = _rowsBefore.Keys.Select(BareName).Where(words.Contains).Distinct(StringComparer.Ordinal).Take(MaxTablesListed).ToList();
            tables.Count > 0; tables = tables[..(tables.Count / 2)])
        {
            if (await database!.NeedsAsync(tables, cancellationToken) is { Length: <= MaxNeedsListed } needs)
            {
                _tablesAsked.UnionWith(tables);
                return needs;
            }
        }

        return null;
    }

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

        // The records would be gone at every start after the one that put them in, and every tester would find the application empty.
        if (database?.IsReplacedBy(command) is true)
        {
            return Refuse("Rejected: this command builds the database anew. StartApp makes it clean before every start by itself, and later brings back the records that testers need. Leave that part out.");
        }

        await EndAsync(cancellationToken);
        if (await PageAsync(url, cancellationToken) is not null)
        {
            return _answer = $"Rejected: something else already answers at {url} and could not be ended. Use another port.";
        }

        var (page, problem) = await StartAsync(nameof(StartApp), command.Trim(), url, cancellationToken);
        if (page is null)
        {
            return Refuse(problem!);
        }

        _started = (command.Trim(), url);
        return $"It runs. What it prints goes to /tmp/momos-app.log: look there first when a page or a request fails. The browser shows:\n{page}";
    }

    [Description("Hand the running application over to the testers after you, with the browser open on a page behind its sign-in. It is ended and started once more before it is taken.")]
    public async Task<string> RecordApp(
        [Description("How to sign in: where, with which name and password. If nobody signs in, say so.")] string notes,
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

        // Whoever cannot get in tries nothing. The Worker looks for itself: asked to quote a line of a page behind the
        // sign-in, testers who were inside were turned away up to eighteen times for not copying it exactly.
        if (await StandsBeforeSignInAsync(cancellationToken) is { } outside)
        {
            return Refuse($"Rejected: {outside} Sign in with the browser_* tools, stay on the page you get to, and call this again.");
        }

        // The screens were handed on once without the server behind them: a tester had started that by hand, and it still ran.
        await ShellAsync(EndStarted, null, cancellationToken);
        if ((await ShellAsync(Listeners, null, cancellationToken)).Output?.Trim() is { Length: > 0 } others)
        {
            return Refuse($"Rejected: this still listens after everything StartApp started was ended:\n{others}\nYou started it yourself or the command detached it; the testers after you will not have it. "
                + "Let the command start all that the application needs, call StartApp with it, and sign in again.");
        }

        var (page, problem) = await StartAsync(nameof(RecordApp), started.Command, started.Address, cancellationToken);
        if (page is null)
        {
            return Refuse($"Rejected: it did not start a second time.\n{problem}");
        }

        App = new RunningApp(started.Command, started.Address.ToString(), notes.Trim());
        _answer = null;
        return "It starts again. Recorded: the testers after you have it. Finish now.";
    }

    /// <summary>Why the page that is open does not show that somebody got inside; null when it does.</summary>
    private async Task<string?> StandsBeforeSignInAsync(CancellationToken cancellationToken)
    {
        try
        {
            var seen = OpenPage().Match(await CallAsync("browser_evaluate", new() { ["function"] = AsksForPassword }, cancellationToken));
            return !seen.Success || !IsLoopback(seen.Groups["host"].Value) ? "the browser has no page of the application open."
                : seen.Groups["fields"].Value != "0" ? "the page that is open in the browser asks for a password."
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "the browser has no page of the application open.";
        }
    }

    private static bool IsLoopback(string host) => host is "localhost" or "127.0.0.1" or "[::1]" || host.EndsWith(".localhost", StringComparison.Ordinal);

    /// <summary>Ends the pass that put records in: keeps the database as it is now, for every start after. Also when that pass ran out.</summary>
    public async Task KeepRecordsAsync(CancellationToken cancellationToken)
    {
        if (_rowsBefore is not { } before || App is not { } app)
        {
            return;
        }

        _rowsBefore = null;
        await EndAsync(cancellationToken);
        var (rows, problem) = await database!.KeepAsync(cancellationToken);
        var added = rows?.Where(r => r.Value > before.GetValueOrDefault(r.Key)).Select(r => $"{r.Key} {r.Value}").ToList() ?? [];
        if (added.Count == 0)
        {
            database.Forget();
            WithoutRecords = problem is null ? "nothing was put into the database" : $"the database could not be kept: {problem}";
            return;
        }

        App = app with
        {
            Records = new AppRecords(null, null, $"Rows by table: {string.Join(", ", added)}. Look them up on the screens or in the database. "
                + "A tester entered them, some past the application: that a value of theirs is odd is no defect of the project."
                + (_beginnings is null ? " The tester who entered them did not get to say what they are." : $"\nWhat testers begin with:\n{_beginnings}")),
        };
        if (!await RestartAsync(cancellationToken))
        {
            database.Forget();
            App = app;
            WithoutRecords = "the application did not start with them in the database";
        }
        else if (await database.RowsAsync(cancellationToken) is { } left && rows!.Where(r => r.Value > before.GetValueOrDefault(r.Key) && left.GetValueOrDefault(r.Key) < r.Value).Select(r => r.Key).ToList() is { Count: > 0 } gone)
        {
            // Told of records that are not there, every tester looks for them first.
            database.Forget();
            App = app;
            WithoutRecords = $"they were gone after the next start of the application: {string.Join(", ", gone)}";
        }

        await EndAsync(cancellationToken);
    }

    [Description("Hand over the script that puts records into the application. The application is started anew and the script is run in its first page before it is taken. " +
        "Call it as soon as part of the records go in, and again when there are more.")]
    public async Task<string> RecordRecords(
        [Description("A JavaScript function as browser_evaluate takes it, async () => { ... }, that begins at the application's first page: it signs in with fetch, sends the application's own requests, " +
            "throws when one is refused, and returns the records with the ids, numbers and links the testers need, as they are read back.")] string script,
        [Description("Which records there are and what can be done with them, which of them were written to the database directly, and what you could not put in.")] string notes,
        [Description("One shell line that is run before the script, only for what no request creates. Leave out if there is none.")] string? command = null,
        CancellationToken cancellationToken = default)
    {
        if (App is not { } app)
        {
            return "Rejected: there is no application.";
        }

        if (string.IsNullOrWhiteSpace(script) || string.IsNullOrWhiteSpace(notes))
        {
            return "Rejected: Script and Notes must not be empty.";
        }

        await EndAsync(cancellationToken);
        if ((await StartAsync(nameof(RecordRecords), app.Command, new Uri(app.Address), cancellationToken)) is { Page: null } failed)
        {
            return Refuse($"Rejected: the application did not start.\n{failed.Problem}");
        }

        var records = new AppRecords(script.Trim(), string.IsNullOrWhiteSpace(command) ? null : command.Trim(), notes.Trim());
        var (put, said, answered, sent) = await PutAsync(records.Script!, records.Command, cancellationToken);
        if (!put)
        {
            return Refuse($"Rejected right after a new start: {said}\nWhat the application printed is in /tmp/momos-app.log.");
        }

        // Each script takes the place of the one before: one for the last lines of the list left out what the first had put in.
        if (_kindsStored.Except(sent.Accepted.Keys).ToList() is { Count: > 0 } leftOut && !_toldWhatIsLeftOut)
        {
            _toldWhatIsLeftOut = true;
            return Refuse($"Not taken: the script you recorded before also stored something with {string.Join(", ", leftOut)}, and this one does not. "
                + $"Only one script is kept, so let it put in everything. The one before stays until then.\n{sent.Told()}");
        }

        _kindsStored = [.. sent.Accepted.Keys];

        App = app with { Records = records with { Notes = $"{records.Notes}\nRead back, they are:\n{said}" } };
        _answered = [.. answered];
        _answer = null;
        return $"Recorded: they are put in after every start.\n{sent.Told()}\nWhat cannot be begun with these, add, and record it all once more. Then call FinishRecords. This is what the testers will do:\n{Lines(Enumerable.Range(1, _listed.Count))}";
    }

    /// <summary>Puts them into the application, which has just been started and shows its first page.</summary>
    private async Task<(bool Put, string Said, string[] Answered, Sent Sent)> PutAsync(string script, string? before, CancellationToken cancellationToken)
    {
        if (before is { } command && await ShellAsync(command, null, cancellationToken) is { Success: false } failed)
        {
            return (false, $"Command failed. It printed:\n{Clip($"{failed.Output}\n{failed.Error}".Trim())}", [], Sent.Nothing);
        }

        string answer;
        try
        {
            answer = await CallAsync("browser_evaluate", new() { ["function"] = Counting(script) }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"the script failed: {Clip(ex.Message)}", [], Sent.Nothing);
        }

        if (Returned().Match(answer) is not { Success: true } returned)
        {
            return (false, $"the script failed:\n{Clip(answer.Split("### Ran Playwright code")[0].Trim())}", [], Sent.Nothing);
        }

        var said = JsonSerializer.Deserialize<string>(returned.Groups["text"].Value)!;
        var parts = said.Split(' ', 4);
        var (stored, answered, back) = (parts[0], parts[1] == "-" ? [] : parts[1].Split(','), parts[3]);
        var sent = JsonSerializer.Deserialize<Sent>(Uri.UnescapeDataString(parts[2]), JsonSerializerOptions.Web)!;
        return stored == "0" && before is null ? (false, $"the script sent no request that stores something and was accepted. Signing in is none.\n{sent.Told()}", [], sent)
            : back is "" or "undefined" or "null" or "[]" or "{}" ? (false, $"the script returned nothing. Let it read the records back and return them.\n{sent.Told()}", [], sent)
            : answered.Length == 0 ? (false, $"what the script returned has no id or number that stood in an answer of the application. Let it read the records back with fetch and return their ids.\n{sent.Told()}", [], sent)
            : (true, Clip(back), answered, sent);
    }

    /// <summary>The requests of a script that store something: how many of each kind were accepted, and which were refused, with the answer.</summary>
    private sealed record Sent(Dictionary<string, int> Accepted, string[] Refused)
    {
        public static readonly Sent Nothing = new([], []);

        public string Told() =>
            $"Accepted: {(Accepted.Count == 0 ? "none" : string.Join(", ", Accepted.Select(a => $"{a.Value} x {a.Key}")))}."
            + (Refused.Length == 0 ? "" : $"\nRefused:\n{string.Join('\n', Refused)}");
    }

    // Counts what the application accepted, and tells which ids and numbers of what the script returned came from the application.
    // A script that had only signed in was taken for one that put the records in: its list of them was its own.
    // What was refused is told with its answer: scripts pass over it in silence, and nobody then knew what was missing.
    private static string Counting(string script) =>
        $$"""
        async () => {
          let stored = 0;
          const heard = [];
          const accepted = {};
          const refused = [];
          const send = window.fetch;
          const signsIn = /(^|[\/._-])(log-?in|sign-?in|auth(enticate|entication)?|token)([\/?._-]|$)/i;
          window.fetch = async (...args) => {
            const answer = await send(...args);
            const path = new URL(answer.url || args[0]?.url || args[0], location.href).pathname;
            const method = (args[1]?.method ?? args[0]?.method ?? 'GET').toUpperCase();
            const stores = !['GET', 'HEAD'].includes(method);
            if (!answer.ok && stores && refused.length < 10) {
              const why = await answer.clone().text().catch(() => '');
              refused.push(`${method} ${path} ${answer.status} ${why.replace(/\s+/g, ' ').slice(0, 300)}`);
            }
            if (!answer.ok || signsIn.test(path)) return answer;
            if (stores) {
              stored++;
              const kind = `${method} ${path.replace(/\([^)]*\)/g, '').split('/').map(s => /\d/.test(s) ? '*' : s).join('/')}`;
              accepted[kind] = (accepted[kind] ?? 0) + 1;
            }
            heard.push(answer.clone().text().catch(() => ''));
            return answer;
          };
          try {
            const back = await ({{script}})();
            const text = String(typeof back === 'string' ? back : JSON.stringify(back));
            const ids = s => s.match(/[\w-]*\d[\w-]*/g) ?? [];
            const late = new Promise(done => setTimeout(() => done(''), 5000));
            const answers = new Set((await Promise.all(heard.map(h => Promise.race([h, late])))).flatMap(ids));
            return stored + ' ' + ([...new Set(ids(text))].filter(i => answers.has(i)).join(',') || '-') + ' ' + encodeURIComponent(JSON.stringify({ accepted, refused })) + ' ' + text;
          } catch (e) {
            throw new Error([e?.message ?? e, ...(refused.length ? ['Refused:', ...refused] : [])].join('\n'));
          } finally {
            window.fetch = send;
          }
        }
        """;

    [Description("Ask the database what records need: for each table, the fields a row must have, what it refers to and what the database holds it to. " +
        "The rows that must exist before it come first, so the answer is the order to put them in.")]
    public async Task<string> WhatRecordsNeed(
        [Description("The tables of the records you want to put in, by name.")] string[] tables, CancellationToken cancellationToken = default)
    {
        var asked = (tables ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        if (asked.Count == 0)
        {
            return "Rejected: Tables must name at least one table.";
        }

        _tablesAsked.UnionWith(asked.Select(BareName));
        var watch = Stopwatch.StartNew();
        var needs = await database!.NeedsAsync(asked, cancellationToken);
        trace.Add(new ToolCallEntry(nameof(WhatRecordsNeed), string.Join(", ", asked), true, (int)watch.ElapsedMilliseconds));
        return needs;
    }

    [Description("Finish: say with which record each line of your list begins, or that you cannot get records in.")]
    public async Task<string> FinishRecords(
        [Description("One entry for each line of the list, in its order: the record it is about, its kind and the id or number that a request or a query of yours returned, " +
            "or \"none: \" and why it cannot be put in.")] string[] beginnings, CancellationToken cancellationToken = default)
    {
        var given = (beginnings ?? []).Count(b => !string.IsNullOrWhiteSpace(b));
        if (given < _listed.Count)
        {
            return _answer = $"Rejected: {_listed.Count - given} of these {_listed.Count} lines have no entry:\n{Lines(Enumerable.Range(1, _listed.Count))}";
        }

        // Whoever had put in customers and products alone said that every line had its record.
        var unknown = beginnings!.Select((b, i) => (Text: b.Trim(), Line: i + 1)).Where(b => !IsNone(b.Text) && !Marks().Matches(b.Text).Any(m => FillsDatabase ? outputs.Returned(m.Value) : _answered.Contains(m.Value)))
            .Select(b => b.Line).ToList();
        if (unknown.Count > 0)
        {
            return _answer = FillsDatabase
                ? $"Rejected: no request or query of yours returned the id or number you give for line {string.Join(", ", unknown)}. Look the record up and give the one it has.\n{Lines(unknown)}"
                : $"Rejected: what you give for line {string.Join(", ", unknown)} was not read back from the application by the script. Give the id or number of a record that it returned, or let it return that record too and call RecordRecords again.\n{Lines(unknown)}";
        }

        // Said once: with a customer and a product in place the first one stopped, and nobody could begin with an order.
        var without = beginnings!.Select((b, i) => (Text: b.Trim(), Line: i + 1)).Where(b => IsNone(b.Text)).ToList();
        if (without.Count > 0 && !_askedForTheRest)
        {
            _askedForTheRest = true;
            return _answer = $"Not yet: line {string.Join(", ", without.Select(b => b.Line))} cannot be begun. Try once more to put in what is missing, into the database directly if no request does it, "
                + $"{(FillsDatabase ? "and then call this again" : "call RecordRecords with everything, and then this again")}.\n{Lines(without.Select(b => b.Line))}{await StillEmptyAsync(cancellationToken)}";
        }

        WithoutRecords = without.Count == 0 ? "every line has its record" : string.Join("; ", without.Select(b => $"{b.Line} {b.Text}"));
        _finished = true;
        _beginnings = string.Join('\n', beginnings!.Select(b => $"- {b.Trim()}"));
        if (App is { Records: { } records } app)
        {
            App = app with { Records = records with { Notes = $"{records.Notes}\nWhat testers begin with:\n{_beginnings}" } };
        }

        return "Noted. Finish now.";
    }

    /// <summary>The tables a tester asked about and put nothing into, and what the database holds a row of them to.</summary>
    /// <remarks>One said of eleven kinds of record that they cannot be stored since there is no product. None had to refer to one.</remarks>
    private async Task<string> StillEmptyAsync(CancellationToken cancellationToken)
    {
        if (!FillsDatabase || _tablesAsked.Count == 0 || await database!.RowsAsync(cancellationToken) is not { } rows)
        {
            return "";
        }

        var empty = rows.Where(r => r.Value == 0 && _tablesAsked.Contains(BareName(r.Key))).Select(r => r.Key).ToList();
        return empty.Count == 0 ? ""
            : $"\nThese tables have no row yet: {string.Join(", ", empty)}. This is all that the database asks of one, and what it must refer to you can put in first:\n{await database.NeedsAsync(empty, cancellationToken)}";
    }

    private static string BareName(string table) => table.Split('.')[^1].Trim('[', ']', '"', '`', ' ');

    // Told of "the list" alone, late in its work, the first tester searched the repository for a file of that name.
    private string Lines(IEnumerable<int> which) =>
        string.Join('\n', which.Where(n => n <= _listed.Count).Select(n => $"{n}. {_listed[n - 1]}"));

    private static bool IsNone(string entry) => entry.StartsWith("none", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\w+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    // An id, a number or a code: a word with a digit in it.
    [GeneratedRegex(@"[\w-]*\d[\w-]*", RegexOptions.CultureInvariant)]
    private static partial Regex Marks();

    private static string Clip(string text) =>
        text.Length <= MaxPrinted ? text : $"{text[..(MaxPrinted / 2)]}\n...\n{text[^(MaxPrinted / 2)..]}";

    /// <summary>Why <paramref name="line"/> is not run while somebody uses the application; null when it may be.</summary>
    /// <remarks>Testers who wanted to look something up gave their SELECT to the program that builds the schema, and then reported that there are no tables or no records.</remarks>
    public string? RefuseReplacing(CommandKind kind, string line) => kind != CommandKind.Reads && database?.IsReplacedBy(line) is true
        ? $"Not run: this drops the database that the application is using and builds it anew, with all records gone. {database.QueryCommand} To begin again with the records as they were, call RestartApp."
        : null;

    /// <summary>Holds a tester who reads the whole project first to what counts: what is missing is said by trying.</summary>
    public string? RefuseCommand(CommandKind kind, string line = "") =>
        // The program that builds the schema takes SQL files, and a tester ran its few INSERTs with it: every call left an empty database.
        kind != CommandKind.Reads && FillsDatabase && database!.IsReplacedBy(line)
            ? "Not run: this drops the database that the application is using and builds it anew, with all that you put in gone. Its schema is there already. "
                + "Give your SQL, or the path of a file with it, to the command that writes to the database."
        : kind != CommandKind.Reads || outputs.ReadsInARow < MaxReadsInARow ? null
        : App is null ? $"Not run: {MaxReadsInARow} commands in a row only read files. Install, build, or call StartApp with what you know now; its answer tells you what is missing."
        : $"Not run: {MaxReadsInARow} commands in a row only read files. Send the application a request with what you know now; its answer tells you what is missing.";

    /// <summary>The same, and who puts records in is also held to getting some in: whether any went in, the database says itself.</summary>
    public async ValueTask<string?> RefuseCommandAsync(CommandKind kind, string line, CancellationToken cancellationToken)
    {
        if (RefuseCommand(kind, line) is { } refusal)
        {
            return refusal;
        }

        if (kind != CommandKind.Reads || !FillsDatabase || _finished || _readsLeft-- > 0)
        {
            return null;
        }

        // A table that has its first ones: signing in writes a row too, each time, but always to the same tables.
        var filled = (await database!.RowsAsync(cancellationToken))?.Count(r => r.Value > _rowsBefore!.GetValueOrDefault(r.Key)) ?? _tablesFilled;
        if (filled > _tablesFilled)
        {
            (_readsLeft, _tablesFilled, _runsWhenRefused) = (MaxReadsWithoutRecords - 1, filled, null);
            return null;
        }

        // Whoever has tried something since may look up what the answer to it raised.
        var tried = outputs.Runs > _runsWhenRefused;
        (_readsLeft, _runsWhenRefused) = (tried ? ReadsForATry - 1 : 0, outputs.Runs);
        if (tried)
        {
            return null;
        }

        return (filled == 0 ? "Not run: you have read enough, and the database has no record of yours yet. " : "Not run: you have read enough since the last new kind of record went in. ")
            + $"Call {nameof(WhatRecordsNeed)} with the tables you need, then put in the first record of its answer now, by a request or into the database. If it is refused, the refusal says what is wrong with it.";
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
        await RestartAsync(cancellationToken) ? NotPutIn is { } why ? $"It runs again, but the records did not go in: {why}" : "It runs again." : "It did not start. Go on with what you have, or drop the suspicion with cannotBeRun.";

    /// <summary>Starts it anew; false when it does not open.</summary>
    public async Task<bool> RestartAsync(CancellationToken cancellationToken)
    {
        await EndAsync(cancellationToken);
        if (App is not { } app || (await StartAsync(nameof(RestartApp), app.Command, new Uri(app.Address), cancellationToken)).Page is null)
        {
            return false;
        }

        if (app.Records is { Script: { } script } records)
        {
            var watch = Stopwatch.StartNew();
            var (put, said, _, _) = await PutAsync(script, records.Command, cancellationToken);
            NotPutIn = put ? null : said;
            trace.Add(new ToolCallEntry("PutRecords", app.Address, put, (int)watch.ElapsedMilliseconds));
        }

        return true;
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

        // Whoever is putting records in keeps what is there already.
        if (database is not null && !FillsDatabase)
        {
            var why = await database.ResetAsync(cancellationToken);
            NotPutIn = why is null || !database.IsKept ? null : $"the database could not be put back: {Clip(why)}";
            trace.Add(new ToolCallEntry(database.IsKept ? "PutRecords" : "ResetDatabase", address.GetLeftPart(UriPartial.Path), why is null, (int)watch.ElapsedMilliseconds));
            watch.Restart();
        }

        Starts++;
        await ShellAsync(Start, command, cancellationToken);
        string? page;
        string? problem = null;
        (long Printed, long Worked)? last = null;
        var active = began;
        while ((page = await PageAsync(address, cancellationToken)) is null)
        {
            var over = time.GetElapsedTime(began) >= MaxStart;
            var ended = !over && !(await ShellAsync(Alive, null, cancellationToken)).Success;
            var now = over || ended ? null : await ActivityAsync(cancellationToken);
            if (now is null || last is null || now.Value.Printed != last.Value.Printed || Math.Abs(now.Value.Worked - last.Value.Worked) > IdleWork)
            {
                (last, active) = (now, time.GetTimestamp());
            }

            if (over || ended || time.GetElapsedTime(active) >= MaxIdle)
            {
                var why = over ? $"{address} did not open within {MaxStart.TotalMinutes:0} minutes" : ended ? "The command ended"
                    : $"{address} did not open, and what was started has printed nothing and done nothing for {MaxIdle.TotalSeconds:0} seconds";
                var listening = ended ? null : (await ShellAsync(Listeners, null, cancellationToken)).Output?.Trim();
                problem = $"{why}.{(ended ? "" : string.IsNullOrEmpty(listening) ? " Nothing listens on any port." : $" Only this listens, on whatever port:\n{listening}\n")} It printed:\n{(await ShellAsync(Said, null, cancellationToken)).Output}";
                await EndAsync(cancellationToken);
                break;
            }

            await Task.Delay(Pause, time, cancellationToken);
        }

        // Without the command: it may carry a password of the test database.
        trace.Add(new ToolCallEntry(tool, address.GetLeftPart(UriPartial.Path), page is not null, (int)watch.ElapsedMilliseconds));
        return (page, problem);
    }

    private async Task<(long Printed, long Worked)?> ActivityAsync(CancellationToken cancellationToken) =>
        (await ShellAsync(Activity, null, cancellationToken)).Output?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [var printed, var worked]
            && long.TryParse(printed, CultureInfo.InvariantCulture, out var p) && long.TryParse(worked, CultureInfo.InvariantCulture, out var w)
            ? (p, w) : null;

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
