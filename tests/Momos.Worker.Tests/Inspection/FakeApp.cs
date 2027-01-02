using Microsoft.Extensions.AI;
using Momos.Worker.Execution;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Inspection;

/// <summary>An application in a sandbox and the browser that opens it: up from when its command is run until its process group is ended.</summary>
internal sealed class FakeApp
{
    public const string Address = "http://localhost:5173/";

    public bool IsUp { get; set; }

    /// <summary>Whether the command brings it up.</summary>
    public bool Starts { get; set; } = true;

    /// <summary>Whether the command goes on although nothing opens.</summary>
    public bool Hangs { get; set; }

    /// <summary>What it has printed and worked so far.</summary>
    public Func<string> Activity { get; set; } = () => "120\n4000";

    /// <summary>Whether something of it goes on when its process group is ended.</summary>
    public bool Detaches { get; set; }

    /// <summary>What the browser says about the page that is open.</summary>
    public string OpenPage { get; set; } = "open page localhost with 0";

    /// <summary>The records it has; they are gone when it is started again.</summary>
    public string Records { get; set; } = "[]";

    /// <summary>Whether it takes the records that somebody puts in.</summary>
    public bool TakesRecords { get; set; } = true;

    /// <summary>The ids of what the script returned that the application itself had answered with.</summary>
    public string Answered { get; set; } = "1";

    /// <summary>The kind of record that the script puts in.</summary>
    public string Stores { get; set; } = "calendars";

    /// <summary>What makes its database clean.</summary>
    public const string Reset = "reset the database";

    /// <summary>The program that reads, keeps and brings back its database.</summary>
    public const string Loader = "/tmp/momos/apply-postgres";

    /// <summary>What that program says the tables hold.</summary>
    public string Rows { get; set; } = "Order\t0\nLog\t0";

    /// <summary>What they hold after the next start, when that changes them.</summary>
    public string? RowsAfterStart { get; set; }

    public const string PutRecords = "async () => putRecords()";

    /// <summary>One that returns something and stored nothing.</summary>
    public const string OnlyReturns = "async () => 'done'";

    public List<string> Log { get; } = [];

    public FakeWebRuntimeProvider Browser() => new([
        AIFunctionFactory.Create((string url) => IsUp ? "### Page" : "### Error\nERR_CONNECTION_REFUSED", "browser_navigate"),
        AIFunctionFactory.Create(() => IsUp ? "- heading \"Orders of today\"" : "", "browser_snapshot"),
        AIFunctionFactory.Create(Evaluate, "browser_evaluate"),
        AIFunctionFactory.Create((int width, int height) => $"### Page {width} x {height}", "browser_resize"),
        AIFunctionFactory.Create((string element, string? text = null) => "### Page", "browser_type"),
        AIFunctionFactory.Create((string element) => "### Page", "browser_click"),
        AIFunctionFactory.Create(() => "4. [GET] http://localhost:5173/$data/Customers => [200] OK\n5. [POST] http://localhost:5173/$data/Orders => [201] Created", "browser_network_requests"),
    ]);

    private string Evaluate(string function)
    {
        if (!IsUp)
        {
            return "### Error\nno page";
        }

        if (function.Contains(OnlyReturns, StringComparison.Ordinal))
        {
            return $"### Result\n\"0 - {Uri.EscapeDataString("""{"accepted":{},"refused":["POST /orders 400 Name is required"]}""")} done\"";
        }

        if (!function.Contains(PutRecords, StringComparison.Ordinal))
        {
            return $"### Result\n\"{OpenPage}\"";
        }

        Log.Add("put records");
        Records = TakesRecords ? "[calendar 1]" : Records;
        return TakesRecords ? $"### Result\n\"2 {Answered} {Uri.EscapeDataString($$"""{"accepted":{"POST /{{Stores}}":2},"refused":[]}""")} {Records}\"\n### Ran Playwright code\n{function}" : "### Error\nError: 400 Name is required\n### Ran Playwright code";
    }

    public ExecutionCommandResult? Respond(ExecutionCommand command)
    {
        if (command is not { Name: "sh", Args: ["-c", var script, ..] })
        {
            return null;
        }

        if (script == Reset)
        {
            Log.Add(script);
        }
        else if (script.StartsWith(Loader, StringComparison.Ordinal))
        {
            if (script.Contains("--bring-back", StringComparison.Ordinal))
            {
                Log.Add("bring back");
            }

            return new ExecutionCommandResult(true, script.Contains("--needs", StringComparison.Ordinal) ? $"needs of {string.Join(", ", command.Args.Skip(4))}" : Rows, null, 1);
        }
        else if (script.Contains("setsid", StringComparison.Ordinal))
        {
            Log.Add($"start {command.Args[^1]}");
            IsUp = Starts;
            Records = "[]";
            Rows = RowsAfterStart ?? Rows;
        }
        else if (script.Contains("kill -$s", StringComparison.Ordinal))
        {
            IsUp = false;
        }
        else if (script.Contains("/cmdline", StringComparison.Ordinal))
        {
            return new ExecutionCommandResult(true, IsUp ? "dotnet run" : "\n", null, 1);
        }
        else if (script.Contains("kill -TERM", StringComparison.Ordinal))
        {
            Log.Add("end");
            IsUp = IsUp && Detaches;
        }
        else if (script.StartsWith("[ ! -e", StringComparison.Ordinal))
        {
            return new ExecutionCommandResult(IsUp || Hangs, null, null, 1);
        }
        else if (script.StartsWith("wc", StringComparison.Ordinal))
        {
            return new ExecutionCommandResult(true, Activity(), null, 1);
        }
        else if (script.StartsWith("tail", StringComparison.Ordinal))
        {
            return new ExecutionCommandResult(true, "port 5432 refused", null, 1);
        }
        else
        {
            return null;
        }

        return new ExecutionCommandResult(true, null, null, 1);
    }
}
