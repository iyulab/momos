using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Momos.Worker.Analysis;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>What the survey writes down.</summary>
/// <param name="onScreen">How many of the areas are kept for the project's screens; none when it has none or nobody can open them.
/// Left to choose, surveys named server code only, and what users meet on the screens was never looked at.</param>
public sealed class SurveyTools(int maxAreas, SourceExcerpts sources, int onScreen = 0)
{
    private readonly List<InspectionArea> _areas = [];
    private bool _askedForOutsiders;

    public IReadOnlyList<InspectionArea> Areas => _areas;

    /// <summary>What the survey still owes; null when nothing.</summary>
    public string? Owed() => onScreen > 0 && _areas.Count > 0 && !_areas.Exists(a => a.OnScreen) ? InspectionPrompts.SurveyWithoutScreens : null;

    /// <summary>How to build the project and run something against it; null until recorded.</summary>
    public SandboxSetup? Setup { get; private set; }

    public IReadOnlyList<AIFunction> All() => [AIFunctionFactory.Create(RecordSetup), AIFunctionFactory.Create(ProposeArea)];

    /// <summary>What there is to write down when there is no code to run in the sandbox.</summary>
    public IReadOnlyList<AIFunction> ForUse() => [AIFunctionFactory.Create(ProposeArea)];

    [Description("Record how to run this project's code in the sandbox, for the testers who come after you and see nothing else of what you did. " +
        "Call it again to replace what you recorded.")]
    public async Task<string> RecordSetup(
        [Description("The exact commands that work here: building, running the existing tests, running one test by name; where a new test goes. " +
            "Also what does not work here, and why.")] string notes,
        [Description("The path of a small test you wrote and ran, which the testers will copy: it starts the project's own code as close to the user's input as works here. " +
            "Leave out only if none can run.")] string? exampleTest = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return "Rejected: Notes must not be empty.";
        }

        string? example = null;
        if (!string.IsNullOrWhiteSpace(exampleTest))
        {
            example = await sources.ReadWrittenAsync(exampleTest, cancellationToken);
            if (example is null)
            {
                return $"Rejected: there is no file '{exampleTest}'. Give its path from the workspace root.";
            }

            example = $"{exampleTest.Trim()}\n{example}";
        }

        Setup = new SandboxSetup(notes.Trim(), example);
        return "Recorded.";
    }

    [Description("Name one area worth testing: something a user does with this project from start to finish, with all the code it goes through.")]
    public string ProposeArea(
        [Description("What the user does, in a few words.")] string name,
        [Description("The files it goes through, from where the input comes in to where the result is stored and shown.")] string files,
        [Description("What the project says should happen, and where it says so.")] string expectedBehavior,
        [Description("True when it is about what a user sees and does on the project's screens; then Files names those screens.")] bool isOnScreen = false,
        [Description("True when people open that screen without an account, by a link they were sent.")] bool withoutAccount = false)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(files))
        {
            return "Rejected: Name and Files must not be empty.";
        }

        if (_areas.Count >= maxAreas)
        {
            return $"Rejected: all {maxAreas} areas are named. Finish now.";
        }

        if (_areas.Exists(a => ModelIds.NormalizeTopic(a.Name) == ModelIds.NormalizeTopic(name)))
        {
            return "Rejected: that area is already named.";
        }

        if (!isOnScreen && onScreen > 0 && _areas.Count(a => !a.OnScreen) >= maxAreas - onScreen)
        {
            return $"Rejected: the remaining {maxAreas - _areas.Count} are for what users see and do on the project's screens. Name those with IsOnScreen, or finish if there are no such screens.";
        }

        _areas.Add(new InspectionArea(name.Trim(), files.Trim(), expectedBehavior?.Trim() ?? string.Empty, isOnScreen));
        if (_areas.Count == maxAreas)
        {
            return "Recorded. That was the last area.";
        }

        // Said among the instructions it was passed over: surveys took the screens that the project's own staff use.
        if (isOnScreen && !withoutAccount && !_askedForOutsiders)
        {
            _askedForOutsiders = true;
            return "Recorded. Does somebody outside, such as a customer or a supplier, open a page of this project without an account, by a link? Look for such a route or address. "
                + "If there is one, name that page next, with WithoutAccount, and what they send back through it.";
        }

        return "Recorded.";
    }
}

/// <summary>What the pass over one area writes down.</summary>
/// <param name="sources">Where the cited code is read from; null when the project has no repository.</param>
/// <param name="onScreen">Whether the area is about screens that are open in a browser.</param>
/// <param name="outputs">Tells what was done in that browser; null when there is none.</param>
public sealed class SuspicionTools(int max, IReadOnlyList<Suspicion> earlier, SourceExcerpts? sources, bool onScreen = false, RunOutputLedger? outputs = null)
{
    /// <summary>Of an area's suspicions, how many wait until the screens were used in a narrow window. What the code suggests took all of them.</summary>
    private const int KeptForNarrow = 2;

    private readonly (int Entered, int Narrow) _before = (outputs?.Entered ?? 0, outputs?.ActedNarrow ?? 0);
    private bool _askedToEnter;
    private bool _askedForNarrow;

    private readonly List<Suspicion> _suspicions = [];
    private readonly HashSet<Suspicion> _askedAbout = [];

    public IReadOnlyList<Suspicion> Suspicions => _suspicions;

    /// <summary>What a tester of screens still owes, each asked once; null when nothing.</summary>
    public string? Owed()
    {
        if (!onScreen || outputs is null)
        {
            return null;
        }

        if (!_askedToEnter && outputs.Entered == _before.Entered)
        {
            _askedToEnter = true;
            return InspectionPrompts.AreaNothingEntered;
        }

        if (!_askedForNarrow && !WasNarrow)
        {
            _askedForNarrow = true;
            return InspectionPrompts.AreaNotNarrow;
        }

        return null;
    }

    private bool WasNarrow => outputs is null || outputs.ActedNarrow > _before.Narrow;

    public IReadOnlyList<AIFunction> All() => [AIFunctionFactory.Create(ProposeSuspicion)];

    [Description("Write down one thing that may go wrong for a user, so that a tester can try it. It needs a concrete input or sequence of steps; " +
        "a missing feature, a style issue or a general worry is not a suspicion.")]
    public async Task<string> ProposeSuspicion(
        [Description("The suspected defect in one line: what goes wrong, and when.")] string title,
        [Description("The file it comes from, as a path from the workspace root.")] string file,
        [Description("The lines in that file, such as 120-150.")] string lines,
        [Description("The exact input, value or sequence of steps that should show it.")] string trigger,
        [Description("What should happen instead, and what says so: another part of the code, a document, what the user was told.")] string expected,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(expected))
        {
            return "Rejected: every field is needed. If you cannot name the trigger yet, read until you can.";
        }

        if (_suspicions.Count >= max)
        {
            return $"Rejected: all {max} suspicions of this area are written down. Finish now.";
        }

        if (onScreen && !WasNarrow && _suspicions.Count >= max - KeptForNarrow)
        {
            return $"Rejected: the last {KeptForNarrow} are kept until you used these screens in a window as narrow as a phone. Call browser_resize with width 390 and height 844, "
                + "and click through their menus, dialogs and buttons there. Then write down what is worse for the user, this or what you found there.";
        }

        if (earlier.Concat(_suspicions).Any(s => ModelIds.NormalizeTopic(s.Title) == ModelIds.NormalizeTopic(title)))
        {
            return "Rejected: that suspicion is already written down.";
        }

        // Asked, and only once for each: of two testers sent after one defect, the second has found what the first let go.
        if (earlier.Concat(_suspicions).FirstOrDefault(s => !_askedAbout.Contains(s) && TitleOverlap.IsClose(s.Title, title)) is { } close)
        {
            _askedAbout.Add(close);
            return $"Not written down yet. This one is already there: «{close.Title}» ({close.Location}), to be tried with: {close.Trigger}\n"
                + "Would the tester of that one see yours go wrong as well, or would one fix end both? Then leave it, and use the place for something else. "
                + "If it is another defect, call ProposeSuspicion again with a title that says what is different.";
        }

        string? code = null;
        if (sources is not null)
        {
            code = await sources.ReadAsync(file, lines, cancellationToken);
            if (code is null)
            {
                return $"Rejected: there is no file '{file}' in the repository. Give one path from the workspace root.";
            }
        }

        _suspicions.Add(new Suspicion(title.Trim(), $"{file.Trim()} {lines?.Trim()}".TrimEnd(), trigger.Trim(), expected.Trim(), code, OnScreen: onScreen));
        return _suspicions.Count == max ? "Recorded. That was the last one for this area." : "Recorded.";
    }
}

/// <summary>How the pass that tries one suspicion ends it: a finding, or dropped with what was seen.</summary>
/// <param name="twice">Whether the defect would be that a second one is stored.</param>
/// <param name="record">What would be stored, as the code names it.</param>
/// <param name="stands">The rows that keep such records, as they are now; null when they cannot be read or the application was started again since.</param>
/// <param name="owner">What the project is to be, in its owner's words.</param>
/// <param name="stood">The same before the tester began.</param>
/// <param name="inBrowser">Whether this tester has the running application in a browser.</param>
/// <param name="hasScreens">Whether the project's users enter things on screens, whose code the repository holds.</param>
public sealed partial class CheckTools(FindingSink findings, RunOutputLedger outputs, SourceExcerpts? sources = null, bool stored = false, DatabaseTest? example = null, bool twice = false, string? record = null, bool hasScreens = false, bool inBrowser = false,
    IReadOnlyList<string>? stood = null, Func<CancellationToken, Task<IReadOnlyList<string>?>>? stands = null, string? owner = null)
{
    private const int MaxReadsInARow = 10;
    private const int MaxOwnWritesRefused = 2;
    private const int MinQuoteLength = 12;

    private readonly FindingReportingTools _reporting = new(findings, outputs);
    private readonly int _before = findings.Findings.Count;
    private readonly int _runsBefore = outputs.Runs;
    private const int MaxSentToTheScreen = 2;

    private readonly int _browserCallsBefore = outputs.BrowserCalls;
    private readonly (int Entered, int Acted) _doneBefore = (outputs.Entered, outputs.Acted);
    private int _sentToTheScreen;
    private SuspicionOutcome _ended = SuspicionOutcome.Unsettled;
    private bool _askedWhetherItWentThrough;
    private bool _pointedToTheExample;
    private bool _shownWhatIsSaid;
    private bool _askedBeforeWithdrawal;
    private bool _askedWhetherItIsTheRule;
    private int _ownWritesRefused;

    public SuspicionOutcome Outcome =>
        findings.Findings.Count > _before ? SuspicionOutcome.Confirmed : _ended;

    /// <summary>Why the tester let the suspicion go, in its own words; null when it did not.</summary>
    public string? Reason { get; private set; }

    /// <summary>Findings offered that were refused, most often because the quoted output did not hold up.</summary>
    public int Refused => _reporting.Refused;

    public IEnumerable<string> Refusals => _reporting.Refusals;

    public IReadOnlyList<AIFunction> All() =>
    [
        stored ? AIFunctionFactory.Create(ReportStored, nameof(FindingReportingTools.ReportFinding)) : AIFunctionFactory.Create(ReportFinding),
        AIFunctionFactory.Create(DropSuspicion), AIFunctionFactory.Create(WithdrawFinding),
        .. sources is not null ? [AIFunctionFactory.Create(CiteRule)] : Array.Empty<AIFunction>(),
        // Offered as a choice of its own, and only when there is something to be the same as: as an argument of
        // the other one it was filled in for suspicions that were simply wrong.
        .. _before > 0 ? [AIFunctionFactory.Create(SameAsFinding)] : Array.Empty<AIFunction>(),
    ];

    [Description("Report one defect that you reproduced. The quoted output is checked: it must be what a call that ran something returned. " +
        "Do not call this to report that all is well.")]
    private async Task<string> ReportFinding(
        DefectCategory category,
        [Description("The defect: what happens, when, and what should happen instead.")] string description,
        [Description("How to reproduce it, step by step.")] string steps,
        [Description("The part of one call's output that shows the defect, copied exactly. A line with only ... marks what you leave out, and separates what different browser calls returned.")] string output,
        [Description("True if what is wrong is that the project accepts or allows something that you think it should refuse or prevent. False for an error, a wrong value, input that is lost, " +
            "a page that contradicts another, or somebody who reaches what belongs to others.")] bool shouldBeRefused = false,
        CancellationToken cancellationToken = default)
    {
        if (await InventedAsync($"{description} {steps}", cancellationToken) is { } invented)
        {
            return _reporting.Refuse(invented);
        }

        // That goods left before they were paid for was reported as a defect. The business sends the invoice after them.
        if (shouldBeRefused)
        {
            if (NotOnScreen(outputs.Acted == _doneBefore.Acted) is { } unseen)
            {
                return _reporting.Refuse(unseen);
            }

            return await AskAsync(description, steps, output, cancellationToken);
        }

        var answer = await _reporting.ReportFinding(category, description, steps, output, cancellationToken);
        return findings.Findings.Count > _before ? answer + await SaidAboutItAsync($"{description} {steps}", cancellationToken) : answer;
    }

    // What must be refused is what a tester thinks, whether read from the code or from a rule for stored data. Of those rules broken here, nearly all that nobody could judge
    // were about something stored twice of which the repository nowhere says that there may be only one.
    private async Task<string> AskAsync(string description, string steps, string output, CancellationToken cancellationToken)
    {
        var answer = await _reporting.ReportAsync(FindingCategory.OpenQuestion, description, steps, output, cancellationToken);
        return findings.Findings.Count > _before
            ? $"{answer} It stands as a question to the project's people, because no text of theirs is named yet that says this must not be. "
                + $"If you know one, call CiteRule with it.{AllowedByOwner()}{HeldBackOnScreen()}{await SaidAboutItAsync($"{description} {steps}", cancellationToken)}"
            : answer;
    }

    // That an order can skip steps was reported of a project whose owner says that its staff move between steps in any order.
    private string AllowedByOwner() => string.IsNullOrWhiteSpace(owner) ? string.Empty
        : $" Its owner says of the project: \"{owner}\" If that already allows what you saw, call WithdrawFinding.";

    // A sum below zero was reported as what users enter by mistake, after a test that called the server. The page takes none below 0.01.
    private string HeldBackOnScreen() => hasScreens && (inBrowser ? outputs.Acted == _doneBefore.Acted : outputs.BrowserCalls == _browserCallsBefore)
        ? " You showed this without the project's screens. Look up in the code of the screen where users enter it whether that holds it back. "
            + "If it does, no user gets there: call WithdrawFinding and name that check, unless something else than that screen sends it too."
        : string.Empty;

    // Asked afterwards to look the screen up in the code, testers left it at the request they had sent themselves. Who has the screen in front
    // of them tries it there first. Not for ever: some of what the project takes is entered on no screen.
    private string? NotOnScreen(bool nothingDone)
    {
        if (!inBrowser || !nothingDone || _sentToTheScreen >= MaxSentToTheScreen)
        {
            return null;
        }

        _sentToTheScreen++;
        return "you sent this yourself and did nothing on the application's screens, so nobody knows whether a user gets there. Open the screen where users do this, enter it there with browser_type or "
            + "browser_fill_form, and send it. If the screen takes it, report that with what it showed. If the screen holds it back and nothing else sends it, call DropSuspicion with that check as Answer. "
            + "If it holds it back and something else sends it too, or if there is no such screen, report again and say so in Description.";
    }

    /// <summary>Why a report cannot stand that names an index or a constraint of which neither the repository nor any output tells; null when it names none.</summary>
    /// <remarks>"The schema has the unique index UX_..." stood in a finding as its reason, and there was no such index.</remarks>
    private async Task<string?> InventedAsync(string report, CancellationToken cancellationToken)
    {
        foreach (var name in ConstraintName().Matches(report).Select(m => m.Value).Distinct(StringComparer.Ordinal))
        {
            if (sources is not null && !outputs.Returned(name) && !await sources.NamesAsync(name, cancellationToken))
            {
                return $"neither the repository nor any output of yours names {name}. Say only what you have seen: look up what the schema really holds the record to, and report again without what is not there.";
            }
        }

        return null;
    }

    [GeneratedRegex(@"\b(?:UX|UQ|UK|IX|IDX|FK|PK|CK|AK)_\w+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ConstraintName();

    [Description("Name the text in the repository that says that what you reported must not be. The finding then counts as a defect; without it, it is a question to the project's people.")]
    public async Task<string> CiteRule(
        [Description("The file, as a path from the workspace root.")] string file,
        [Description("Its words, copied exactly without line numbers: a document, a comment, a test's name or a message to the user.")] string words,
        CancellationToken cancellationToken = default)
    {
        if (findings.Findings.Count == _before)
        {
            return "Rejected: report the finding first.";
        }

        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(words) || words.Trim().Length < MinQuoteLength
            || sources is null || !await sources.ContainsAsync(file, words, cancellationToken))
        {
            return $"Rejected: '{file?.Trim()}' does not contain that text, or it is too short to recognize. Copy it from the file, or finish: the finding stands as a question.";
        }

        if (findings.Findings[^1] is not { Category: FindingCategory.OpenQuestion } question)
        {
            return "Rejected: a text is already named for this finding. Finish now.";
        }

        if (!_askedWhetherItIsTheRule)
        {
            _askedWhetherItIsTheRule = true;
            return "Not taken yet. Do these words themselves say that " + (twice ? "there may be only one" : "this must not be")
                + "? That a column exists, that records are numbered or that there may be several leaves it open, and so does what you conclude from it. "
                + "If they say it, call CiteRule again with them. Otherwise finish now, and the finding stands as a question.";
        }

        findings.ReplaceLast(question with
        {
            Category = FindingCategory.FunctionalDefect,
            Evidence = $"{file.Trim()} says: \"{words.Trim()}\"\n\n{question.Evidence}",
        });
        return "Recorded as a defect. Finish now.";
    }

    // What was reported as a defect stood in a comment of the same file, in a test or in a document as what the project means to do.
    // Told beforehand to look out for such a text, testers did not: they had their eyes on the steps.
    private async Task<string> SaidAboutItAsync(string finding, CancellationToken cancellationToken)
    {
        if (_shownWhatIsSaid || sources is null || await sources.SaidAboutAsync(record is null ? finding : $"{finding} '{record}'", cancellationToken) is not { Count: > 0 } said)
        {
            return string.Empty;
        }

        _shownWhatIsSaid = true;
        return $" Before you finish, read what the repository says near the names in it:\n{string.Join('\n', said)}\n"
            + "Does one of these say that the project does this on purpose — that it allows, keeps or only warns of what you call wrong? Read around it if it is not clear. "
            + "Then call WithdrawFinding with its file and words. A text that only describes the record, or a plan to mend it, is no such thing: then finish, and the finding stands."
            + (findings.Findings[^1].Category == FindingCategory.OpenQuestion ? " If one of them says that it must not be, call CiteRule with it." : string.Empty);
    }

    // Told that a missing constraint alone is no defect, testers still wrote two rows into the table themselves and
    // reported that both were there: it shows what the database does, not that the project ever does it.
    [Description("Report what you reproduced: the project itself stored what it must not. The quoted output is checked: it must be what a call that ran something returned.")]
    private async Task<string> ReportStored(
        [Description("What is wrong: what happens, when, and what should happen instead.")] string description,
        [Description("How to reproduce it, step by step.")] string steps,
        [Description("The part of one call's output that shows the defect, copied exactly. A line with only ... marks what you leave out.")] string output,
        [Description("What of the project stored it: the address of the request, the command, or the name of the project's own function that your test called, exactly as it stands in your test, in the script you ran in the page, " +
            "or in what browser_network_requests returned. Empty if your test wrote to the database itself, through SQL or through the project's data context.")] string? storedBy = null,
        [Description("The records in Output that are stored now and must not be, each as Output tells it: its id or number, or on a screen the words of its row. " +
            "If a second one is the defect, both; if nothing tells the two apart, the words that stand in Output twice.")] string[]? storedRecords = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storedBy) || StoringCall.WritesItself(storedBy))
        {
            return _reporting.Refuse("that your test could write it into the database shows only that no constraint is there. Let the project store it: send the request that its client sends, or call the "
                + "function that handles it, twice if it is about a second one, and quote what is stored then. If no way into the project stores it, call DropSuspicion.");
        }

        if (await InventedAsync($"{description} {steps}", cancellationToken) is { } invented)
        {
            return _reporting.Refuse(invented);
        }

        // A list of the table's indexes was quoted for "two can be stored", with a request as StoredBy that stored one.
        if (!StoringCall.Shows(output ?? string.Empty, storedRecords ?? [], twice))
        {
            return _reporting.Refuse("Output does not show " + (twice ? "both records" : "the record") + " that StoredRecords names. That no constraint is there is no defect yet: let the project store "
                + (twice ? "the second one" : "it") + ", read back what is stored, quote that, and name in StoredRecords what stands there"
                + (twice ? ": both ids, which a GET of its list returns, or for two rows that look the same the words of one of them, with both rows in Output." : "."));
        }

        if (await StoodBeforeAsync(storedRecords ?? [], cancellationToken) is { } before)
        {
            return _reporting.Refuse(before);
        }

        if (NotOnScreen(outputs.Entered == _doneBefore.Entered) is { } unseen)
        {
            return _reporting.Refuse(unseen);
        }

        return StoringCall.InTest(storedBy) is var call && (outputs.Typed(call) || outputs.Sent(call))
            ? await AskAsync(description, steps, output!, cancellationToken)
            : _reporting.Refuse("what StoredBy names stands in none of your commands, and no page sent it. Copy it from the test you ran, or call browser_network_requests after the page stored it, before you leave the page, and copy the address."
                + (outputs.SentTo is { Count: > 0 } sent ? $"\nThe pages sent: {string.Join(", ", sent.Take(10))}" : string.Empty));
    }

    // Two rounds with the same number were reported that another tester had written into the database before this one began.
    private async Task<string?> StoodBeforeAsync(string[] storedRecords, CancellationToken cancellationToken)
    {
        if (stood is null)
        {
            return null;
        }

        var ids = storedRecords.SelectMany(r => Id().Matches(r).Select(m => m.Value)).ToList();
        var areOld = twice && ids.Count > 0 && ids.TrueForAll(id => stood.Any(row => row.Contains(id, StringComparison.OrdinalIgnoreCase)));
        var isUnchanged = stands is not null && await stands(cancellationToken) is { } now && (twice ? now.Count <= stood.Count : now.Order().SequenceEqual(stood.Order()));
        return areOld || isUnchanged
            ? $"{(areOld ? "these records" : $"what {record} holds now")} stood there before you began: a tester before you wrote them into the database, which shows nothing about the project. "
                + "Let the project store one now, by the request that its client sends, and name in StoredRecords the one that this adds."
            : null;
    }

    [GeneratedRegex(@"[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Id();

    /// <summary>Holds a tester who keeps reading to the part that counts.</summary>
    public string? RefuseCommand(CommandKind kind, string line = "")
    {
        if (kind == CommandKind.Reads)
        {
            return outputs.ReadsInARow >= MaxReadsInARow
                ? $"Not run: {MaxReadsInARow} commands in a row only read files. Write the test with what you know and run it; its errors will tell you what is missing."
                : null;
        }

        // Told only when it reported, a tester had spent all it had on a test that could prove nothing. Not for ever: the
        // project's own function may be behind a name that is not seen here.
        if (record is null || _ownWritesRefused >= MaxOwnWritesRefused || !StoringCall.OnlyWritesItself(line, record))
        {
            return null;
        }

        _ownWritesRefused++;
        return $"Not run: this writes {record} into the database itself. That it goes in shows only that no constraint is there, and no finding is taken for that. "
            + "Find the request that the project's client sends to store it, or the function that handles it, and let your test use that"
            + (twice ? " for both of them" : string.Empty) + "; only what has to be there beforehand may be written directly.";
    }

    [Description("The suspicion is a real defect, and this inspection has already reported it.")]
    public string SameAsFinding(
        [Description("Its number in the list of what this inspection already reported. Findings of earlier inspections do not count.")] int number)
    {
        if (number < 1 || number > _before)
        {
            return $"Rejected: this inspection's findings are numbered 1 to {_before}. Earlier inspections' findings do not count: try the suspicion.";
        }

        (_ended, Reason) = (SuspicionOutcome.AlreadyReported, $"same as finding {number}");
        return "Noted. Finish now.";
    }

    [Description("Take back the finding you reported for this suspicion because it is no defect after all.")]
    public string WithdrawFinding([Description("What shows that it is none.")] string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || findings.Findings.Count == _before)
        {
            return findings.Findings.Count == _before ? "Rejected: you have not reported a finding for this suspicion." : "Rejected: Reason must not be empty.";
        }

        // Two records with the same number were stored and reported, and then taken back because a document says that an item has
        // several, numbered 1, 2, 3: what the rule itself says was read as leave to break it.
        if (stored && !_askedBeforeWithdrawal)
        {
            _askedBeforeWithdrawal = true;
            return "Not withdrawn yet. Does what you name say that the project may store exactly this" + (twice ? " — two that are the same in what the suspicion names" : string.Empty)
                + "? That there may be several that differ, that the right values are expected, or that nothing checks it is no such leave: it is why this is worth asking. "
                + "If it does say so, call WithdrawFinding again with its words. Otherwise finish now, and the finding stands.";
        }

        findings.KeepFirst(_before);
        (_ended, Reason) = (SuspicionOutcome.Dropped, reason.Trim());
        return "Withdrawn. Finish now.";
    }

    // Dropping says that the suspicion is wrong, and that takes something to quote just as a finding does. Testers who had written
    // "I could not find out" were counted among those who had found that nothing is wrong.
    [Description("Drop the suspicion because you ran it and the project did the right thing, or because the repository itself answers it.")]
    public async Task<string> DropSuspicion(
        [Description("What you ran and what it returned, or why it cannot be run here.")] string reason,
        [Description("True only if you tried and this sandbox has no way to run it. Not when the behavior is intended or the suspicion is wrong.")] bool cannotBeRun = false,
        [Description("The line of your output, copied exactly, that shows the project carrying the action out when everything about it is right: " +
            "the first of two stored, the ordinary value accepted, on a screen what it showed instead of what was suspected.")] string? wentThrough = null,
        [Description("Only if the repository answers it, so that nothing needs to be run: the file that does, as a path from the workspace root.")] string? answeredIn = null,
        [Description("The text in that file, copied exactly without line numbers: the check that prevents it, or the comment or document that says it is meant to be so.")] string? answer = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "Rejected: Reason must not be empty.";
        }

        if (reason.Trim().Equals(nameof(cannotBeRun), StringComparison.OrdinalIgnoreCase))
        {
            return "Rejected: say in Reason what you ran and what stopped it, and set CannotBeRun to true.";
        }

        // Some drop a suspicion to say that they are done with it, others because they think better of the finding.
        if (findings.Findings.Count > _before)
        {
            return "Not dropped: you reported a finding for it. If that finding is a defect, finish now. If it is none after all, call WithdrawFinding.";
        }

        // Most of what the areas suspected fell on a guard a few lines away or a comment that says it is meant to be so,
        // after a test was written for it. A tester's opinion still settles nothing: only what can be quoted does. The rules
        // for stored data are tried first, for what guards them was looked up before they came here.
        if ((!stored || outputs.Runs > _runsBefore) && sources is not null && !string.IsNullOrWhiteSpace(answeredIn) && !string.IsNullOrWhiteSpace(answer))
        {
            if (answer.Trim().Length < MinQuoteLength || !await sources.ContainsAsync(answeredIn, answer, cancellationToken))
            {
                return $"Rejected: '{answeredIn.Trim()}' does not contain that text, or it is too short to recognize. Copy it from the file, or write the test and run it.";
            }

            (_ended, Reason) = (SuspicionOutcome.Dropped, $"answered in {answeredIn.Trim()}: {reason.Trim()}");
            return "Dropped. Finish now.";
        }

        if (cannotBeRun)
        {
            if (outputs.Runs == _runsBefore)
            {
                return "Rejected: try first. Write the test and run it; if it cannot start here, its error is what says so.";
            }

            (_ended, Reason) = (SuspicionOutcome.NotRunnable, reason.Trim());

            // Testers wrote the start and the sign-in out again, got them wrong, and called it the sandbox's limit
            // while a test that does both stood next to theirs. It stands as not tried if nobody answers.
            if (example is not null && !_pointedToTheExample)
            {
                _pointedToTheExample = true;
                return $"Noted, but {example.Path} ran here: it starts the project, signs in and stores a record. If yours failed at the start or the sign-in, reset the database, run that one as it is with "
                    + $"`{example.Command}`, and let your test use its class instead of a user or a host of your own. Then call ReportFinding or DropSuspicion with what it shows. "
                    + "If something else is missing here, call DropSuspicion again and say what.";
            }

            return "Noted as not tried. Finish now.";
        }

        if (outputs.Runs == _runsBefore)
        {
            return "Rejected: you have not run anything yet, and reading does not settle it. Write the test, run it, then decide.";
        }

        // A test that asked at the wrong address got "not found" for the first request and for the second, and the
        // tester took it for the project refusing the second.
        if (string.IsNullOrWhiteSpace(wentThrough) || NotLetIn().IsMatch(wentThrough) || (await outputs.FindAsync(wentThrough, cancellationToken)).Found is null)
        {
            (_ended, Reason) = (SuspicionOutcome.Unsettled, reason.Trim());
            if (_askedWhetherItWentThrough)
            {
                return "Noted as not settled. Finish now.";
            }

            _askedWhetherItWentThrough = true;
            return "Noted, but no output of yours was named that shows the project carrying the action out when everything about it is right. "
                + "If it was refused then too — 401, 403, 404, a missing field — your test never got to what the suspicion is about: look up the address, the sign-in and the fields that the "
                + "project's own client sends, run it again, and call ReportFinding or DropSuspicion with what it shows. If a check or a text in the repository settles it, call DropSuspicion with AnsweredIn and Answer. "
                + "Without anything to quote it stays not settled.";
        }

        (_ended, Reason) = (SuspicionOutcome.Dropped, reason.Trim());
        return "Dropped. Finish now.";
    }

    [GeneratedRegex(@"\b40[1345]\b|Unauthorized|Forbidden|Not ?Found", RegexOptions.CultureInvariant)]
    private static partial Regex NotLetIn();
}
