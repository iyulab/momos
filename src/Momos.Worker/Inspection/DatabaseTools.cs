using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.AI;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>
/// What the pass that sets up the project's database hands on. It is only taken once its commands have run:
/// notes on a database that nobody could rebuild cost every tester after it the same search again.
/// </summary>
public sealed class DatabaseTools(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session, SourceExcerpts sources, ServiceTools services, ToolCallTraceSink trace)
{
    private const int MaxOutput = 3_000;

    /// <summary>The database as it was proved to work; null until then.</summary>
    public PreparedDatabase? Prepared { get; private set; }

    /// <summary>Why there is none, in the tester's own words; null when it gave no reason.</summary>
    public string? Without { get; private set; }

    public bool IsSettled => Prepared is not null || Without is not null;

    public IReadOnlyList<AIFunction> All() => [AIFunctionFactory.Create(RecordDatabase), AIFunctionFactory.Create(NoDatabase)];

    [Description("Hand the database over to the testers after you. Both commands are run from the workspace root before it is taken: " +
        "resetCommand twice, then exampleCommand. If one fails you get its output: fix it and call this again.")]
    public async Task<string> RecordDatabase(
        [Description("One shell line that drops the project's database in the service if it is there and creates it again with the whole schema.")] string resetCommand,
        [Description("The path of a test you wrote: it starts the project's own code against that database, sends an input the way a user does, and prints what came back and what was stored.")] string exampleTest,
        [Description("One shell line that builds and runs only that test.")] string exampleCommand,
        [Description("What a tester needs to know to write another one: the records it needs first, how it signs in, what does not work.")] string? notes = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(resetCommand) || string.IsNullOrWhiteSpace(exampleTest) || string.IsNullOrWhiteSpace(exampleCommand))
        {
            return "Rejected: resetCommand, exampleTest and exampleCommand are all needed.";
        }

        if (services.Hosts.Count == 0)
        {
            return "Rejected: no service runs. Call StartService first.";
        }

        if (await sources.ReadWrittenAsync(exampleTest, cancellationToken) is not { } example)
        {
            return $"Rejected: there is no file '{exampleTest}'. Give its path from the workspace root.";
        }

        if (!services.Hosts.Any(h => example.Contains(h, StringComparison.OrdinalIgnoreCase) || exampleCommand.Contains(h, StringComparison.OrdinalIgnoreCase)))
        {
            return $"Rejected: neither the test nor its command names the service's host ({string.Join(", ", services.Hosts)}), so nothing shows that it uses the real database. "
                + "Set the project's connection in the test, or pass it in the command.";
        }

        var watch = Stopwatch.StartNew();
        var output = string.Empty;
        // Twice, because the second time there is a database to replace: that is what every tester after this one meets.
        foreach (var (name, line) in new[] { ("resetCommand", resetCommand), ("resetCommand, run a second time,", resetCommand), ("exampleCommand", exampleCommand) })
        {
            var result = await runtime.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", line]), cancellationToken);
            output = $"{result.Error}\n{result.Output}".Trim();
            output = output.Length > MaxOutput ? output[^MaxOutput..] : output;
            if (!result.Success)
            {
                trace.Add(new ToolCallEntry(nameof(RecordDatabase), name, Success: false, (int)watch.ElapsedMilliseconds));
                return $"Rejected: {name} failed.\n{output}";
            }
        }

        trace.Add(new ToolCallEntry(nameof(RecordDatabase), exampleTest.Trim(), Success: true, (int)watch.ElapsedMilliseconds));
        (Prepared, Without) = (new PreparedDatabase(resetCommand.Trim(), exampleTest.Trim(), example, exampleCommand.Trim(), notes?.Trim()), null);
        // A test runner told to run a test it does not find often calls that a success.
        return $"Both commands ran. Recorded. If this output of exampleCommand does not show what your test printed, the test did not run: correct it and call this again. Otherwise finish now.\n{output}";
    }

    [Description("Say that there is no database to hand over: the project keeps no data in one of the services, or you could not get it to run against one.")]
    public string NoDatabase([Description("Why, and what you tried.")] string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "Rejected: Reason must not be empty.";
        }

        if (Prepared is not null)
        {
            return "Rejected: one is already recorded. Finish now.";
        }

        Without = reason.Trim();
        return "Noted. Finish now.";
    }
}
