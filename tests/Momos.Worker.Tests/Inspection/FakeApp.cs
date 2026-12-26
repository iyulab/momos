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

    /// <summary>Whether something of it goes on when its process group is ended.</summary>
    public bool Detaches { get; set; }

    public List<string> Log { get; } = [];

    public FakeWebRuntimeProvider Browser() => new([
        AIFunctionFactory.Create((string url) => IsUp ? "### Page" : "### Error\nERR_CONNECTION_REFUSED", "browser_navigate"),
        AIFunctionFactory.Create(() => IsUp ? "- heading \"Orders of today\"" : "", "browser_snapshot"),
        AIFunctionFactory.Create(() => "4. [GET] http://localhost:5173/$data/Customers => [200] OK\n5. [POST] http://localhost:5173/$data/Orders => [201] Created", "browser_network_requests"),
    ]);

    public ExecutionCommandResult? Respond(ExecutionCommand command)
    {
        if (command is not { Name: "sh", Args: ["-c", var script, ..] })
        {
            return null;
        }

        if (script.Contains("setsid", StringComparison.Ordinal))
        {
            Log.Add($"start {command.Args[^1]}");
            IsUp = Starts;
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
            return new ExecutionCommandResult(IsUp, null, null, 1);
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
