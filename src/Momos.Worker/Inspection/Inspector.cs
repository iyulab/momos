using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Momos.Worker.Agent;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

public interface IInspector
{
    /// <summary>Inspects the project checked out in <paramref name="session"/>; what it finds and does is in <paramref name="record"/>.</summary>
    Task InspectAsync(
        ExecutionSessionHandle session, ProjectInfo project, string? focus, IWebRuntimeSession? browser, InspectionRecord record, CancellationToken cancellationToken);
}

/// <summary>
/// Runs an inspection as separate conversations: a survey, then a pass over the stored data and one per area
/// that only write down what may be wrong, then a pass per suspicion that has to try it. One long conversation reads until its
/// budget is gone; here what the reading found is written down, and each try starts with its own allowance.
/// <para>
/// A suspicion nobody settled, and a pass that ended early, are entries in the trace: a report without
/// findings must not read as if everything had been tried. A failed survey, or failed model calls in a
/// run that found nothing, fail the inspection instead.
/// </para>
/// </summary>
public sealed class Inspector(
    IInspectionAgentLoopFactory loops,
    IExecutionRuntimeProvider runtime,
    IOptions<InspectionOptions> options,
    TimeProvider time,
    ILogger<Inspector> logger,
    ISessionServices? sessionServices = null,
    ISandboxBrowser? sandboxBrowser = null) : IInspector
{
    private const int MaxTitle = 200;
    private const int WindowWidth = 1280;
    private const int WindowHeight = 720;

    private const string CheckPass = "check: ";

    /// <summary>How many model calls it takes to tell a slow model from a slow call.</summary>
    private const int MinTimedCalls = 20;

    public async Task InspectAsync(
        ExecutionSessionHandle session, ProjectInfo project, string? focus, IWebRuntimeSession? browser, InspectionRecord record, CancellationToken cancellationToken)
    {
        var o = options.Value;
        var started = time.GetUtcNow();
        var total = new TokenBudget(o.MaxTotalTokens);
        using var timeout = new CancellationTokenSource(o.MaxDuration, time);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var runner = new AgentPassRunner(total, deadline.Token, cancellationToken, time, logger);
        var browserText = browser is null ? null : InspectionPrompts.Browser(project.DeploymentUrl!, browser.SecretNames);
        Exception? failure = null;
        var (unanswered, settled) = (0, 0);
        var cut = new List<string>();

        var hasSources = !string.IsNullOrEmpty(project.RepositoryUrl);
        var sources = new SourceExcerpts(runtime, session);
        var screens = hasSources && (browser is not null || sandboxBrowser is not null) && await sources.HasScreensAsync(cancellationToken) ? o.MaxAreas / 2 : 0;
        var survey = new SurveyTools(o.MaxAreas, sources, screens);
        var services = sessionServices is null || !hasSources ? null : new ServiceTools(sessionServices, session, record.ToolCalls);
        var startService = services?.All() ?? [];
        var surveyed = await RunAsync("survey", hasSources ? survey.All() : survey.ForUse(), InspectionPrompts.Survey(project, focus, o.MaxAreas, services?.Offered ?? [], browserText, screens),
            o.MaxSurveyTokens, InspectionPrompts.SurveyWrapUp, o.ReadsBeforeNudge * 2, slice: o.MaxDuration / 3, missing: survey.Owed);
        if (surveyed.ModelCallFailed is { } surveyFailure && survey.Areas.Count == 0)
        {
            ExceptionDispatchInfo.Throw(surveyFailure);
        }

        // On its own, not as part of the survey: a survey with this among its tasks left it for last and gave it up.
        PreparedDatabase? database = null;
        DatabaseTools? databaseTools = null;
        string? withoutDatabase = null;
        IReadOnlyList<string> loaders = [];
        if (services is not null)
        {
            var tools = new DatabaseTools(runtime, session, sources, services, record.ToolCalls, record.Outputs);
            loaders = await SchemaLoader.PlaceAsync(runtime, session, logger, cancellationToken);
            record.RefuseCommand = (kind, line, _) => new(tools.RefuseCommand(kind, line));
            await RunAsync("database", [.. tools.ForDatabase(), .. startService], InspectionPrompts.Database(project, services.Offered, Setup(), loaders),
                o.MaxDatabaseTokens, InspectionPrompts.DatabaseWrapUp, readsBeforeNudge: int.MaxValue, slice: Left() / 6,
                missing: tools.OwedDatabase);
            await tools.TakeWhatAppliedAsync(cancellationToken);
            record.RefuseCommand = null;
            databaseTools = tools;
            database = tools.Prepared;
            withoutDatabase = tools.LeftWithoutDatabase;
        }

        IReadOnlyList<InspectionArea> areas = survey.Areas.Count > 0
            ? survey.Areas
            : [new InspectionArea("The project as a whole", "not named — find what its users do first", project.Purpose)];

        // Its screens can only be judged by using them, so the application is started here when nobody runs it elsewhere.
        await using var beside = browser is null && sandboxBrowser is not null && areas.Any(a => a.OnScreen) ? await sandboxBrowser.OpenAsync(session, cancellationToken) : null;
        var appDatabase = beside is null || database is null ? null : new AppDatabase(runtime, session, database, loaders);
        var app = beside is null ? null : new AppTools(runtime, session, beside, record.Outputs, record.ToolCalls, time, appDatabase);
        // Whoever has to start it again has to sign in again too, or it cannot be handed over.
        static bool InBrowser(string tool) => tool.StartsWith("browser_", StringComparison.Ordinal);
        if (app is not null)
        {
            record.RefuseCommand = (kind, line, _) => new(app.RefuseCommand(kind, line));
            await RunAsync("application", [.. app.ForSetup(), .. startService], InspectionPrompts.App(project, areas, Setup()),
                o.MaxAppTokens, InspectionPrompts.AppWrapUp, readsBeforeNudge: int.MaxValue, slice: Left() / 6, missing: app.Owed, web: beside!.Tools, neededToFinish: InBrowser);
            record.RefuseCommand = null;
            await app.EndAsync(cancellationToken);
            logger.LogInformation("Application for the testers: {Address}; {Reason}", app.App?.Address ?? "none", app.Without ?? "not given up");
        }

        // Only for want of the application: testers send their requests to that one just as well, and this took five to eleven
        // minutes of runs that ended with ten suspicions not tried.
        if (databaseTools is not null && database is not null && app?.App is null)
        {
            record.RefuseCommand = (kind, line, _) => new(databaseTools.RefuseCommand(kind, line));
            await RunAsync("database test", databaseTools.ForTest(), InspectionPrompts.DatabaseTest(project, Setup()),
                o.MaxDatabaseTestTokens, InspectionPrompts.DatabaseTestWrapUp, readsBeforeNudge: int.MaxValue, slice: Left() / 6,
                missing: databaseTools.OwedTest);
            record.RefuseCommand = null;
            database = databaseTools.HandedOver();
        }

        if (databaseTools is not null)
        {
            logger.LogInformation(
                "Database for the testers: {Database}, test {Test}; {Reason}", database is null ? "none" : "ready", database?.Test?.Path ?? "none", databaseTools.Without ?? "not given up");
        }

        // The passes that only write down get half of the time that is left; trying what they found gets the other half.
        var found = new List<(int Rank, Suspicion Suspicion)>();
        var inUse = false;
        if (hasSources)
        {
            var rules = new StoredRuleTools(o.MaxStoredRulesTried, sources);
            await RunAsync("stored data", rules.All(), InspectionPrompts.StoredRules(project, focus, areas, o.MaxStoredRulesTried, browserText),
                o.MaxStoredRulesTokens, InspectionPrompts.StoredRulesWrapUp, o.ReadsBeforeNudge, slice: Left() / (2 * (areas.Count + 1)),
                missing: rules.Owed);
            logger.LogInformation(
                "{Rules} rule(s) for stored data written down:\n{List}\n{Unenforced} to try, in this order:\n{Tried}",
                rules.Rules.Count, string.Join('\n', rules.Rules), rules.Suspicions.Count, string.Join('\n', rules.Suspicions.Select(s => s.Title)));

            // Two of these for one of every area: of those tried, more than half held up, of the areas' fewer than one in ten,
            // and what comes last is not tried when the tokens run out.
            found.AddRange(rules.Suspicions.Select((s, rank) => (rank / 2, s)));
        }

        // After the rules, so that it is known what has to be there, and before the areas, whose screens show little without records.
        if (app?.App is { } empty)
        {
            await app.RestartAsync(cancellationToken);
            var tasks = InspectionPrompts.Tasks(areas, found.Select(f => f.Suspicion.Title));
            record.RefuseCommand = app.RefuseCommandAsync;
            var forRecords = await app.ForRecordsAsync(tasks, cancellationToken);
            // Twice what the others get: it ran out of time with half of its tokens left and the first orders not in yet,
            // and of the checks after it most could not be run for want of them.
            await RunAsync("records", [.. forRecords, .. startService], InspectionPrompts.Records(project, tasks, Setup(), empty, app.FillsDatabase, app.NeedsOfListed),
                o.MaxRecordsTokens, app.FillsDatabase ? InspectionPrompts.KeptRecordsWrapUp : InspectionPrompts.RecordsWrapUp, readsBeforeNudge: int.MaxValue, slice: Left() / 3, missing: app.OwedRecords, web: beside!.Tools, neededToFinish: InBrowser);
            record.RefuseCommand = null;
            await app.KeepRecordsAsync(cancellationToken);
            await app.EndAsync(cancellationToken);
            logger.LogInformation("Records for the testers: {Records}; {Reason}", app.App?.Records switch { null => "none", { Script: null } kept => kept.Notes, _ => "put in at every start" }, app.WithoutRecords ?? "not given up");
        }

        if (app is not null)
        {
            foreach (var why in app.Refusals)
            {
                logger.LogInformation("Application refused because: {Why}", why);
            }
        }

        var baseline = hasSources ? await WorkspaceBaseline.TakeAsync(runtime, session, cancellationToken) : null;

        for (var i = 0; i < areas.Count; i++)
        {
            var earlier = found.ConvertAll(f => f.Suspicion);
            var (web, webText, webTools) = await ScreensAsync(areas[i].OnScreen);
            var tools = new SuspicionTools(o.MaxSuspicionsPerArea, earlier, hasSources ? sources : null, areas[i].OnScreen && web is not null, record.Outputs);
            record.RefuseCommand = (kind, line, _) => new(RefuseWhileInUse(kind, line));
            await RunAsync($"area: {areas[i].Name}", [.. tools.All(), .. webTools],
                InspectionPrompts.Area(project, focus, areas[i], Setup(), earlier, o.MaxSuspicionsPerArea, webText,
                    withFrame: web is not null && areas[i].OnScreen && !areas.Take(i).Any(a => a.OnScreen)),
                web is null ? o.MaxAreaTokens : o.MaxScreenAreaTokens, InspectionPrompts.AreaWrapUp, o.ReadsBeforeNudge, slice: Left() / (2 * (areas.Count - i)), missing: tools.Owed, web: web);
            await EndScreensAsync();
            found.AddRange(tools.Suspicions.Select((s, rank) => (rank, s)));
        }

        // The first ones of every pass before the next of any: if something is cut, it is what each area ranked last.
        // What an area of the code suspects of a screen is tried on that screen all the same: without one, a tester sent the request
        // that the page's source seemed to send, and reported a failure that users never see, because the page changes it on the way.
        var suspicions = found.OrderBy(f => f.Rank).Select(f => f.Suspicion)
            .Select(s => app?.App is not null && !s.Stored && SourceExcerpts.IsScreen(s.Location) ? s with { OnScreen = true } : s).ToList();
        var (notTried, cutOff) = (0, 0);
        for (var i = 0; i < suspicions.Count; i++)
        {
            var checkedFrom = time.GetUtcNow();
            var title = suspicions[i].Title.Length > MaxTitle ? suspicions[i].Title[..MaxTitle] : suspicions[i].Title;
            var left = Left();
            if (left <= TimeSpan.Zero || timeout.IsCancellationRequested || total.IsExhausted)
            {
                notTried++;
                record.ToolCalls.Add(new ToolCallEntry("SuspicionNotTried", title, Success: false, 0));
                continue;
            }

            if (baseline is not null && !await baseline.RestoreAsync(cancellationToken))
            {
                logger.LogWarning("The files another tester changed could not be put back");
            }

            var share = left / (suspicions.Count - i);
            var atLeast = o.MinCheckDuration * Slowness();

            // What must not be stored is tried where users enter it: testers without the screen spent all they had on finding
            // the address and the fields of the request that the page sends by itself.
            // Without a test to copy, the application that somebody already got to start and signed in to is the shortest way in for the rest as well.
            var throughApp = suspicions[i].OnScreen || suspicions[i].Stored || database is { Test: null };
            var (web, webText, webTools) = await ScreensAsync(throughApp);

            var (starts, stood) = (app?.Starts, web is not null && appDatabase is not null && suspicions[i] is { Stored: true, Record: { } kind } ? await appDatabase.ReadAsync(kind, cancellationToken) : null);
            var tools = new CheckTools(record.Findings, record.Outputs, hasSources ? sources : null, suspicions[i].Stored, suspicions[i].OnScreen ? null : Setup()?.Database?.Test, suspicions[i].Twice, suspicions[i].Record,
                hasScreens: hasSources && (browser is not null || app?.App is not null), inBrowser: hasSources && web is not null, stood,
                async token => app?.Starts == starts ? await appDatabase!.ReadAsync(suspicions[i].Record!, token) : null, $"{project.Purpose} {project.Vision}".Trim());
            record.RefuseCommand = (kind, line, _) => new(RefuseWhileInUse(kind, line) ?? tools.RefuseCommand(kind, line));

            var instead = throughApp && (suspicions[i].Stored || !suspicions[i].OnScreen) ? app?.App : null;
            var check = await RunAsync($"{CheckPass}{title}", [.. tools.All(), .. startService, .. webTools],
                InspectionPrompts.Check(project, suspicions[i], Setup(), record.Findings.Findings, services?.Offered ?? [], webText, instead),
                o.MaxCheckTokens, InspectionPrompts.CheckWrapUp, readsBeforeNudge: int.MaxValue, slice: share > atLeast ? share : atLeast,
                missing: () => tools is { Outcome: SuspicionOutcome.Unsettled, Reason: null } ? InspectionPrompts.CheckUnsettled : null, web: web, calls: o.MaxCheckCalls);
            await EndScreensAsync();
            logger.LogInformation("Suspicion {Outcome}; {Refused} finding(s) refused; {Reason}", tools.Outcome, tools.Refused, tools.Reason ?? "no reason given");
            foreach (var why in tools.Refusals)
            {
                logger.LogInformation("Refused because: {Why}", why);
            }

            var isSettled = tools.Outcome is SuspicionOutcome.Confirmed or SuspicionOutcome.Dropped or SuspicionOutcome.AlreadyReported;
            settled += isSettled ? 1 : 0;
            cutOff += !isSettled && check.Failure is not null ? 1 : 0;
            if (isSettled && check.ModelCallFailed is not null)
            {
                // The call that failed came after the answer.
                unanswered--;
            }

            record.ToolCalls.Add(new ToolCallEntry(
                $"Suspicion{tools.Outcome}", title, isSettled, (int)(time.GetUtcNow() - checkedFrom).TotalMilliseconds));
        }

        logger.LogInformation(
            "Inspection passes covered {Areas} area(s) and tried {Suspicions} suspicion(s): {Findings} finding(s), {Tokens} token(s) used",
            areas.Count, suspicions.Count, record.Findings.Findings.Count, total.Used);

        record.IncompleteReason = Incomplete();
        if (record.IncompleteReason is { } incomplete)
        {
            logger.LogWarning("The inspection is incomplete: {Reason}", incomplete);
        }

        // «Nothing found» is an answer when suspicions were tried and dropped; one slow call among them does not undo it.
        if (failure is not null && record.Findings.Findings.Count == 0 && unanswered > settled)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        SandboxSetup? Setup()
        {
            var setup = database is null && withoutDatabase is { } why
                ? new SandboxSetup($"{survey.Setup?.Notes}\n\n{InspectionPrompts.WithoutDatabase(why, loaders)}".TrimStart(), survey.Setup?.Example)
                : database is null ? survey.Setup : new SandboxSetup(survey.Setup?.Notes ?? string.Empty, survey.Setup?.Example, database, [.. loaders.Select(SchemaLoader.QueryBeside)]);
            return services is null ? setup : services.Describe(setup);
        }

        // The deployed application serves every pass; the one in the sandbox runs only while somebody uses its screens.
        async Task<(IReadOnlyList<AIFunction>? Web, string? Text, IReadOnlyList<AIFunction> Tools)> ScreensAsync(bool onScreen)
        {
            if (browser is not null || !onScreen || app?.App is not { } running)
            {
                return (browser?.Tools, browserText, []);
            }

            if (!await app.RestartAsync(cancellationToken))
            {
                logger.LogWarning("The application did not start again for the next tester");
            }
            else if (app.NotPutIn is { } why)
            {
                logger.LogWarning("The records did not go in for the next tester: {Why}", why);
            }

            // One tester before may have left the window as narrow as a phone.
            if (beside!.Tools.FirstOrDefault(t => t.Name == "browser_resize") is { } resize)
            {
                await resize.InvokeAsync(new AIFunctionArguments { ["width"] = WindowWidth, ["height"] = WindowHeight }, cancellationToken);
            }

            record.Outputs.BeginTester();
            inUse = true;
            return (beside.Tools, InspectionPrompts.Running(running, app.NotPutIn), app.ForUse());
        }

        // A test that runs without the application may build the database anew: the next start brings back what was in it.
        string? RefuseWhileInUse(CommandKind kind, string line) => inUse ? app!.RefuseReplacing(kind, line) : null;

        async Task EndScreensAsync()
        {
            inUse = false;
            if (app?.App is not null)
            {
                await app.EndAsync(cancellationToken);
            }
        }

        TimeSpan Left() => (o.MaxDuration * Slowness()) - (time.GetUtcNow() - started);

        // How many times longer than usual the model takes to answer: a few calls say nothing of it.
        double Slowness() => total.TimedCalls < MinTimedCalls ? 1 : Math.Clamp(total.AverageCall / o.UsualModelCall, 1, o.MaxSlowDuration / o.MaxDuration);

        string? Incomplete()
        {
            List<string> left = [];
            if (notTried > 0)
            {
                left.Add($"{notTried} of {suspicions.Count} suspicions were not tried");
            }

            if (cutOff > 0)
            {
                left.Add($"{cutOff} of {suspicions.Count} suspicions were cut off before an answer");
            }

            if (cut.Count > 0)
            {
                left.Add($"ended early: {string.Join(", ", cut)}");
            }

            if (left.Count > 0 && total.TimedCalls >= MinTimedCalls && total.AverageCall > o.UsualModelCall)
            {
                left.Add(string.Create(CultureInfo.InvariantCulture, $"the model took {total.AverageCall.TotalSeconds:0} s a call, where {o.UsualModelCall.TotalSeconds:0} s is usual"));
            }

            return left.Count == 0 ? null : string.Join("; ", left);
        }

        async Task<PassOutcome> RunAsync(
            string pass, IReadOnlyList<AIFunction> tools, string prompt, long tokens, string wrapUp, int readsBeforeNudge, TimeSpan slice, Func<string?>? missing = null, IReadOnlyList<AIFunction>? web = null,
            Func<string, bool>? neededToFinish = null, int? calls = null)
        {
            if (!timeout.IsCancellationRequested)
            {
                timeout.CancelAfter(Left() is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero);
            }

            var passStarted = time.GetUtcNow();
            var budget = new TokenBudget(tokens, total);
            var monitor = new PassToolMonitor(readsBeforeNudge, logger, new(budget, wrapUp, new(time, slice), neededToFinish, calls));
            var outcome = await runner.RunAsync(
                token => loops.CreateInspectionLoopAsync(session, project.Id, tools, web ?? browser?.Tools ?? [], InspectionPrompts.System, monitor, record, token),
                prompt, new PassLimits(budget, slice), missing);
            logger.LogInformation(
                "Inspection pass {Pass} {Outcome} after {Seconds:0}s — {Tokens} token(s) charged, {Cached} more came from the cache, {Rounds} model call(s), {Average:0.0}s each; tool calls: {Calls}",
                pass, outcome.Failure ?? "finished", (time.GetUtcNow() - passStarted).TotalSeconds, budget.Used, budget.Cached, budget.Calls, budget.AverageCall.TotalSeconds, monitor.Summary());
            if (outcome.Failure is { } reason)
            {
                failure ??= outcome.ModelCallFailed;
                unanswered += outcome.ModelCallFailed is null ? 0 : 1;
                if (!pass.StartsWith(CheckPass, StringComparison.Ordinal))
                {
                    cut.Add($"{pass} ({reason})");
                }

                record.ToolCalls.Add(new ToolCallEntry("PassEndedEarly", $"{pass} — {reason}", Success: false, (int)(time.GetUtcNow() - passStarted).TotalMilliseconds));
            }

            return outcome;
        }
    }
}
