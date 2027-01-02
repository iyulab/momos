using System.Globalization;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>
/// The database behind the application in the sandbox: clean before every start, or, once somebody put records into it, as
/// they left it. Whatever way the records went in, they are kept. Asked to write a script that puts them in again, testers
/// spent more on the script than on the records, and some had none when their tokens were gone.
/// </summary>
/// <param name="loaders">The programs of <see cref="SchemaLoader"/> that were built in this sandbox.</param>
public sealed class AppDatabase(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session, PreparedDatabase database, IReadOnlyList<string> loaders)
{
    private string? _loader;

    /// <summary>Whether records are kept, which every start then brings back.</summary>
    public bool IsKept { get; private set; }

    /// <summary>Whether <paramref name="line"/> builds the database anew, and so takes away what is in it.</summary>
    public bool IsReplacedBy(string line) =>
        loaders.Any(l => line.Contains(l, StringComparison.Ordinal)) || line.Contains(database.ResetCommand.Trim(), StringComparison.Ordinal);

    /// <summary>How to look something up in it, or write to it; empty when nothing here can.</summary>
    public string QueryCommand => (_loader ?? loaders.FirstOrDefault()) is { } loader
        ? $"To ask it something or to write a row, give your SQL, or the path of a file with it, to: {SchemaLoader.QueryBeside(loader)} '{database.Connection.Replace("'", "'\\''", StringComparison.Ordinal)}' \"SELECT ...\"" : string.Empty;

    /// <summary>How many rows each table has; null when the database cannot be read, and so not be kept either.</summary>
    public async Task<IReadOnlyDictionary<string, long>?> RowsAsync(CancellationToken cancellationToken)
    {
        foreach (var loader in _loader is null ? loaders : [_loader])
        {
            if (await RunAsync(loader, "--rows", cancellationToken) is { Success: true } answer)
            {
                _loader = loader;
                return Rows(answer.Output);
            }
        }

        return null;
    }

    /// <summary>The rows of the table that keeps <paramref name="record"/>, one line each; null when there is no such table or not all of it was read.</summary>
    public async Task<IReadOnlyList<string>?> ReadAsync(string record, CancellationToken cancellationToken)
    {
        var name = record.Split('.')[^1].Trim();
        if (await RowsAsync(cancellationToken) is not { } tables || tables.Keys.FirstOrDefault(t => t.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } table)
        {
            return null;
        }

        var quoted = _loader!.Contains("sqlserver", StringComparison.Ordinal) ? $"[{table}]" : $"\"{table}\"";
        var answer = await runtime.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", $"{SchemaLoader.QueryBeside(_loader)} \"$1\" \"$2\"", "sh", database.Connection, $"SELECT * FROM {quoted}"]), cancellationToken);
        return answer is { Success: true, Output: { } rows } && !rows.Contains("... more rows", StringComparison.Ordinal)
            ? rows.Split('\n', StringSplitOptions.RemoveEmptyEntries)[1..] : null;
    }

    /// <summary>What a row of each of <paramref name="tables"/> cannot be stored without, and before it the rows that must be there first,
    /// in the order in which they go in; or why the database did not say.</summary>
    public async Task<string> NeedsAsync(IReadOnlyList<string> tables, CancellationToken cancellationToken)
    {
        if (_loader is null)
        {
            return "nothing here can read the database";
        }

        var answer = await runtime.ExecuteAsync(session,
            new ExecutionCommand("sh", ["-c", $"{_loader} --needs \"$@\"", "sh", database.Connection, .. tables]), cancellationToken);
        var said = $"{answer.Output}\n{answer.Error}".Trim();

        // Told of the command at the beginning only, a tester wrote a program of its own for the inserts, and most of its rounds went into that.
        return !answer.Success ? said
            : $"{said}\nLeave out what a row may refer to and you do not need. Write rows with this command, which takes SQL or the path of a file with it, several rows in one go; a refusal names what is wrong:\n"
                + $"{SchemaLoader.QueryBeside(_loader)} '{database.Connection.Replace("'", "'\\''", StringComparison.Ordinal)}' records.sql";
    }

    /// <summary>Keeps it as it is now; what it holds, or null and why it could not be kept.</summary>
    public async Task<(IReadOnlyDictionary<string, long>? Rows, string? Problem)> KeepAsync(CancellationToken cancellationToken)
    {
        if (_loader is null)
        {
            return (null, "nothing here can read it");
        }

        var answer = await RunAsync(_loader, "--keep", cancellationToken);
        IsKept = answer.Success;
        return answer.Success ? (Rows(answer.Output), null) : (null, $"{answer.Output}\n{answer.Error}".Trim());
    }

    public void Forget() => IsKept = false;

    /// <summary>Makes it what every tester begins with; why that failed, or null.</summary>
    public async Task<string?> ResetAsync(CancellationToken cancellationToken)
    {
        var answer = IsKept ? await RunAsync(_loader!, "--bring-back", cancellationToken)
            : await runtime.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", database.ResetCommand]), cancellationToken);
        return answer.Success ? null : $"{answer.Output}\n{answer.Error}".Trim();
    }

    private Task<ExecutionCommandResult> RunAsync(string loader, string mode, CancellationToken cancellationToken) =>
        runtime.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", $"{loader} {mode} \"$1\"", "sh", database.Connection]), cancellationToken);

    private static Dictionary<string, long> Rows(string? output) =>
        (output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split('\t'))
            .Where(p => p.Length == 2 && long.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .GroupBy(p => p[0], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(p => long.Parse(p[1], CultureInfo.InvariantCulture)), StringComparer.Ordinal);
}
