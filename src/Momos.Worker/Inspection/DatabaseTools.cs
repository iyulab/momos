using System.ComponentModel;
using System.Data.Common;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>
/// What the pass that sets up the project's database hands on. It is only taken once its commands have run:
/// notes on a database that nobody could rebuild cost every tester after it the same search again. The database
/// and a test that uses it are made in two passes, so that the first is not lost when the second fails and leaves
/// its long way there out of the second one's conversation.
/// </summary>
public sealed partial class DatabaseTools(
    IExecutionRuntimeProvider runtime, ExecutionSessionHandle session, SourceExcerpts sources, ServiceTools services, ToolCallTraceSink trace, RunOutputLedger outputs)
{
    private static readonly string[] Servers = ["Server", "Data Source", "Host", "Address", "Addr", "Network Address"];
    private static readonly string[] Databases = ["Database", "Initial Catalog", "AttachDbFilename"];
    private const int MaxOutput = 3_000;
    private const int MaxReadsInARow = 12;
    private const int MaxTakenUp = 4;

    // Starting the project and signing in is what makes the test long, and what the testers after this one copy.
    private const int MaxTest = 16_000;

    private bool _refusalSaid;
    private bool _viewsAsked;
    private string? _databaseAnswer;
    private string? _testAnswer;

    /// <summary>The database as it was proved to work, with the test once that ran too; null until then.</summary>
    public PreparedDatabase? Prepared { get; private set; }

    /// <summary>Why there is none, or no test for it, in the tester's own words; null when it gave no reason.</summary>
    public string? Without { get; private set; }

    /// <summary>What the pass that sets the database up still owes; null when nothing.</summary>
    public string? OwedDatabase() => Prepared is null && Without is null ? HandOver.Owed(InspectionPrompts.DatabaseWrapUp, outputs, _databaseAnswer) : null;

    /// <summary>What the pass that writes a test for it still owes; null when nothing.</summary>
    public string? OwedTest() => Prepared is { Test: null } && Without is null ? HandOver.Owed(InspectionPrompts.DatabaseTestWrapUp, outputs, _testAnswer) : null;

    /// <summary>What the testers after it should know when there is no database; null when there is one, or nothing was tried.</summary>
    public string? LeftWithoutDatabase => Prepared is null ? Without ?? _databaseAnswer : null;

    /// <summary>The database for the testers. One without a test says how far that got, also when the pass ran out before it said so itself.</summary>
    public PreparedDatabase? HandedOver() => Prepared is { Test: null, WithoutTest: null } && _testAnswer is not null
        ? Prepared with { WithoutTest = $"It ran out before it was done. The last answer to its test was: {_testAnswer}" } : Prepared;

    public IReadOnlyList<AIFunction> ForDatabase() => [AIFunctionFactory.Create(RecordDatabase), AIFunctionFactory.Create(GiveUpBeforeDatabase, nameof(GiveUpDatabase))];

    public IReadOnlyList<AIFunction> ForTest() => [AIFunctionFactory.Create(RecordDatabaseTest), AIFunctionFactory.Create(GiveUpDatabase)];

    /// <summary>Holds a tester who keeps reading to the part that counts.</summary>
    public string? RefuseCommand(CommandKind kind, string line = "") =>
        kind == CommandKind.Reads && outputs.ReadsInARow >= MaxReadsInARow
            ? $"Not run: {MaxReadsInARow} commands in a row only read files. Write the {(Prepared is null ? "program that creates the database" : "test")} with what you know and run it; its errors will tell you what is missing."
            : null;

    [Description("Hand the database over to the testers after you. The command is run twice from the workspace root before it is taken; if it fails you get its output.")]
    public async Task<string> RecordDatabase(
        [Description("One shell line that drops the project's database in the service if it is there and creates it again with the whole schema.")] string resetCommand,
        [Description("How to connect to that database, as the project's setting for it wants it.")] string connection,
        CancellationToken cancellationToken = default) =>
        _databaseAnswer = await TakeDatabaseAsync(resetCommand, connection, cancellationToken);

    private async Task<string> TakeDatabaseAsync(string resetCommand, string connection, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(resetCommand) || string.IsNullOrWhiteSpace(connection))
        {
            return "Rejected: resetCommand and connection are both needed.";
        }

        if (services.Hosts.Count == 0)
        {
            return "Rejected: no service runs. Call StartService first.";
        }

        // A connection to the server alone opens the one the server gives, and what later passes read, kept and brought back was that.
        connection = connection.Trim();
        if (DatabaseIn(connection) is "")
        {
            if (SchemaLoader.CallIn(resetCommand) is not { } made)
            {
                return "Rejected: Connection does not name the database, so it opens the server's own. Add Database=... with the one that resetCommand creates.";
            }

            connection = made.Connection;
        }

        // Twice, because the second time there is a database to replace: that is what every tester after this one meets.
        foreach (var name in new[] { "resetCommand", "resetCommand, run a second time," })
        {
            var (success, output) = await RunAsync(nameof(RecordDatabase), name, resetCommand, cancellationToken);
            if (!success)
            {
                return $"Rejected: {name} failed.\n{output}";
            }
        }

        // One that held the tables alone passed for the whole schema. The project started on it, and half of its screens
        // answered with an error to every tester after that, because the views they read were not there.
        if (!_viewsAsked && SchemaLoader.CallIn(resetCommand) is { } call
            && await sources.ViewFoldersOutsideAsync(call.Command.Split([' ', '\'', '"'], StringSplitOptions.RemoveEmptyEntries), cancellationToken) is { Count: > 0 } folders)
        {
            _viewsAsked = true;
            return "Not recorded yet: it works, but the repository also defines views, procedures, functions or triggers in SQL files that it leaves out:\n"
                + $"{string.Join('\n', folders)}\nIf the project's code reads or calls them, add those folders and call RecordDatabase again. "
                + "If they are old migrations or belong to another database, call it again as it is.";
        }

        Prepared = new PreparedDatabase(resetCommand.Trim(), connection, null);
        return "It works, also a second time. Recorded. Finish now.";
    }

    /// <summary>The database that a connection of the form "Host=...;Database=..." names, empty if it names none; null for any other form.</summary>
    private static string? DatabaseIn(string connection)
    {
        try
        {
            var settings = new DbConnectionStringBuilder { ConnectionString = connection };
            return !Servers.Any(settings.ContainsKey) ? null : Databases.Where(settings.ContainsKey).Select(k => settings[k].ToString()).FirstOrDefault() ?? "";
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    [Description("Hand over a test that runs the project against the recorded database; the testers after you copy it. Its command is run once more before it is taken.")]
    public async Task<string> RecordDatabaseTest(
        [Description("The path of the test: it starts the project's own code against that database, sends an input the way a user does, and prints what came back.")] string test,
        [Description("One shell line that builds and runs only that test.")] string command,
        [Description("What of the project stored the record: the address of the request, or the name of the project's own function that the test calls, exactly as it stands in the test. " +
            "Not SQL, and not the project's data context.")] string storedBy,
        [Description("What a tester needs to know to write another one: the records it needs first, how it signs in, what does not work.")] string? notes = null,
        CancellationToken cancellationToken = default) =>
        _testAnswer = await TakeTestAsync(test, command, storedBy, notes, cancellationToken);

    private async Task<string> TakeTestAsync(string test, string command, string storedBy, string? notes, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(test) || string.IsNullOrWhiteSpace(command))
        {
            return "Rejected: test and command are both needed.";
        }

        if (Prepared is null)
        {
            return "Rejected: call RecordDatabase first.";
        }

        if (await sources.ReadWrittenAsync(test, cancellationToken, MaxTest) is not { } content)
        {
            return $"Rejected: there is no file '{test}'. Give its path from the workspace root.";
        }

        if (!services.Hosts.Any(h => content.Contains(h, StringComparison.OrdinalIgnoreCase) || command.Contains(h, StringComparison.OrdinalIgnoreCase)))
        {
            return $"Rejected: neither the test nor its command names the service's host ({string.Join(", ", services.Hosts)}), so nothing shows that it uses the real database. "
                + "Set the project's connection in the test, or pass it in the command.";
        }

        // A test that only opened a connection and counted tables was handed on as the example. Nobody after it
        // knew how to start the project or sign in, and each of them gave up there.
        if (string.IsNullOrWhiteSpace(storedBy) || StoringCall.WritesItself(storedBy)
            || !content.Contains(StoringCall.InTest(storedBy), StringComparison.Ordinal))
        {
            return "Rejected: StoredBy must name what of the project stores the record, as it stands in the test: the address a client sends it to, or the function that handles it. "
                + "A test that only reaches the database shows the testers after you neither how to start the project nor how to sign in. "
                + "Let the test start the project, sign in and send the request; if you cannot get that far, call GiveUpDatabase and say what stopped you.";
        }

        var (success, output) = await RunAsync(nameof(RecordDatabaseTest), test.Trim(), command, cancellationToken);
        if (!success)
        {
            return $"Rejected: command failed.\n{output}";
        }

        // Written to pass whatever comes back, a test that was turned away at the door looks as good as one that
        // stored something, and every tester who copies it is turned away too.
        var refused = Refusal().Match(output) is { Success: true } refusal ? refusal.Value : null;
        if (refused is not null && !_refusalSaid)
        {
            _refusalSaid = true;
            return $"Rejected: it ran, but the project answered \"{refused}\", so nothing was stored and the testers after you could not get in either. "
                + "Sign in the way the project's existing tests or its first start do, or store the user and the role it needs, and print the record that came back. "
                + $"If a refusal is only a part of what it shows, or you cannot get further, call this again as it is.\n{output}";
        }

        notes = refused is null ? notes : $"{notes}\nIts output has \"{refused}\" in it: it may not get past the sign-in, which you then have to settle first.".Trim();
        Prepared = Prepared with { Test = new DatabaseTest(test.Trim(), content, command.Trim(), notes?.Trim()) };
        // A test runner told to run a test it does not find often calls that a success.
        return $"It ran. Recorded. If this output does not show what your test printed, the test did not run: correct it and call this again. Otherwise finish now.\n{output}";
    }

    /// <summary>
    /// Takes a command that applied the whole of what it was given, when the pass ends without handing one over. A tester
    /// whose first try built the schema went on to old migrations that it already held, spent everything on them and gave up.
    /// </summary>
    public async Task TakeWhatAppliedAsync(CancellationToken cancellationToken)
    {
        if (Prepared is not null || services.Hosts.Count == 0)
        {
            return;
        }

        // Nobody is left to answer.
        _viewsAsked = true;
        var applied = outputs.Commands.Where(c => SchemaLoader.AppliedAll(c.Output)).Select(c => SchemaLoader.CallIn(c.Line))
            .OfType<(string Command, string Connection)>().Distinct().Take(MaxTakenUp).ToList();
        foreach (var (command, connection) in applied)
        {
            await TakeDatabaseAsync(command, connection, cancellationToken);
            if (Prepared is not null)
            {
                Without = null;
                return;
            }
        }
    }

    [Description("Stop here: the project keeps no data in one of the services, or you could not get further.")]
    public string GiveUpBeforeDatabase([Description("Why, and what you tried.")] string reason) =>
        // Some call it to say that they are done; taken as a reason, it would excuse the next pass from its test.
        Prepared is null ? GiveUpDatabase(reason) : "There is nothing to give up: the database is recorded. Finish now.";

    [Description("Stop here: the project keeps no data in one of the services, or you could not get further. What you recorded before stays.")]
    public string GiveUpDatabase([Description("Why, and what you tried.")] string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "Rejected: Reason must not be empty.";
        }

        Without = reason.Trim();

        // How far it got is worth handing on even without a test: the file it leaves and the one thing that was missing.
        if (Prepared is { Test: null })
        {
            Prepared = Prepared with { WithoutTest = Without };
        }

        return "Noted. Finish now.";
    }

    [GeneratedRegex(@"\b40[13]\b[^\r\n]{0,40}|\b(Unauthorized|Forbidden)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Refusal();

    // The commands and their output stay out of the trace: they carry the connection.
    private async Task<(bool Success, string Output)> RunAsync(string tool, string what, string line, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var result = await runtime.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", line]), cancellationToken);
        trace.Add(new ToolCallEntry(tool, what, result.Success, (int)watch.ElapsedMilliseconds));
        var output = $"{result.Error}\n{result.Output}".Trim();
        return (result.Success, output.Length > MaxOutput ? output[^MaxOutput..] : output);
    }
}
