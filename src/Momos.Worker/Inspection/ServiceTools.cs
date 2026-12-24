using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.AI;
using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>
/// Lets a pass start a service next to the sandbox. One instance serves all passes of an inspection: a service
/// keeps running for the ones after, which are told how to reach it whether or not the pass that started it wrote that down.
/// </summary>
public sealed class ServiceTools(ISessionServices services, ExecutionSessionHandle session, ToolCallTraceSink trace)
{
    private readonly SortedDictionary<string, string> _started = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _hosts = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Offered => services.Offered;

    /// <summary>The host names the started ones answer to.</summary>
    public IReadOnlyCollection<string> Hosts => _hosts;

    public IReadOnlyList<AIFunction> All() => [AIFunctionFactory.Create(StartService)];

    [Description("Start a real service next to the sandbox and wait until it is ready. Returns how to connect to it from here. " +
        "It is empty when it starts, stays for the testers after you, and starting it again only returns the connection again.")]
    public async Task<string> StartService(
        [Description("The name of the service, one of those you were told about.")] string service,
        CancellationToken cancellationToken = default)
    {
        // Checked here, so that the trace holds only names the operator chose.
        if (services.Offered.FirstOrDefault(o => string.Equals(o, service?.Trim(), StringComparison.OrdinalIgnoreCase)) is not { } name)
        {
            return $"Rejected: there is no service '{service}'. There are: {string.Join(", ", services.Offered)}.";
        }

        var watch = Stopwatch.StartNew();
        var result = await services.StartAsync(session, name, cancellationToken);
        trace.Add(new ToolCallEntry(nameof(StartService), name, result.Error is null, (int)watch.ElapsedMilliseconds));
        if (result.Error is not null)
        {
            return $"{result.Error}\nDo not try it again: go on without it and record that it is missing.";
        }

        _hosts.Add(result.Host ?? name);
        _started[name] = $"{name}: host {result.Host}{(result.Connection is null ? string.Empty : $", connect with {result.Connection}")}";
        return $"Running. {_started[name]}";
    }

    /// <summary><paramref name="setup"/> with the services that run; what the survey wrote about them may be incomplete.</summary>
    public SandboxSetup? Describe(SandboxSetup? setup) =>
        _started.Count == 0
            ? setup
            : new SandboxSetup($"{setup?.Notes}\n\nRunning next to the sandbox:\n{string.Join('\n', _started.Values)}".TrimStart(), setup?.Example, setup?.Database);
}
