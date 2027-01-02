using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Momos.Worker.Agent;

/// <summary>
/// Watches one pass's tool calls. It counts every call and every failed call by tool, so
/// a pass that proposed nothing can be told apart from one whose proposals broke before any rule
/// saw them. A call that throws — arguments the tool cannot bind, most often — is answered with
/// what went wrong instead of function invocation's generic failure text, which gives the agent
/// nothing to correct. And after <c>readsBeforeNudge</c> reading calls in a row it appends a
/// reminder to propose what was found: a pass cut by its budget keeps only what it proposed.
/// Once most of the token budget, of the time or of the model calls is spent it says so with <see cref="WrapUp.Instruction"/> and from
/// then on answers reading calls with that instruction instead of running them: the call that crosses
/// the limit fails without warning, and an agent that is only asked to finish keeps reading until then.
/// </summary>
public sealed class PassToolMonitor(int readsBeforeNudge, ILogger? logger = null, PassToolMonitor.WrapUp? wrapUp = null)
{
    /// <summary>What to tell the agent when <paramref name="Budget"/>, <paramref name="Time"/> or <paramref name="Calls"/> is nearly spent.</summary>
    /// <param name="IsNeeded">The reading tools that still run then, because the pass cannot be finished without them.</param>
    /// <param name="Calls">The model calls the pass may make, or null when only tokens and time bound it.</param>
    public sealed record WrapUp(TokenBudget Budget, string Instruction, PassTime? Time = null, Func<string, bool>? IsNeeded = null, int? Calls = null);

    /// <summary>The time a pass has, counted from when this was made.</summary>
    public sealed class PassTime(TimeProvider clock, TimeSpan limit)
    {
        private readonly long _started = clock.GetTimestamp();

        public TimeSpan Limit => limit;

        public TimeSpan Left => limit - clock.GetElapsedTime(_started);
    }

    /// <summary>Share of the budget left when the agent is told to finish. A model call of an
    /// analysis pass costs 2 to 4% of a default chapter budget, so a fifth leaves room for several.</summary>
    private const double WrapUpShare = 0.2;

    /// <summary>Whether a tool looks at the project instead of writing down what was found. Using the application in
    /// the browser counts: a pass that only clicks through it leaves as little behind as one that only reads.</summary>
    public static bool IsReading(string tool) =>
        tool is "RunCommand" or "QueryProjectKnowledge" || tool.StartsWith("browser_", StringComparison.Ordinal);

    private readonly ConcurrentDictionary<string, (int Calls, int Failed)> _counts = new(StringComparer.Ordinal);
    private int _readsInARow;
    private int _nudges;
    private int _refusedReads;
    private int _wrappingUp;

    public int Calls => _counts.Values.Sum(c => c.Calls);

    public int Failed => _counts.Values.Sum(c => c.Failed);

    /// <summary>How many times a reminder to propose was appended.</summary>
    public int Nudges => Volatile.Read(ref _nudges);

    /// <summary>How many reading calls were answered with the instruction to finish instead of being run.</summary>
    public int RefusedReads => Volatile.Read(ref _refusedReads);

    public int CallsTo(string tool) => _counts.TryGetValue(tool, out var c) ? c.Calls : 0;

    public int FailedCallsTo(string tool) => _counts.TryGetValue(tool, out var c) ? c.Failed : 0;

    /// <summary>Calls by tool, such as <c>RunCommand 12, ProposeClaim 3 (1 failed)</c>.</summary>
    public string Summary() => _counts.IsEmpty
        ? "none"
        : string.Join(", ", _counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c =>
            c.Value.Failed == 0
                ? string.Create(CultureInfo.InvariantCulture, $"{c.Key} {c.Value.Calls}")
                : string.Create(CultureInfo.InvariantCulture, $"{c.Key} {c.Value.Calls} ({c.Value.Failed} failed)")));

    public IReadOnlyList<AIFunction> Watch(IEnumerable<AIFunction> tools) => [.. tools.Select(t => new Watched(t, this))];

    private object? Completed(string tool, object? result) => WithWrapUp(WithNudge(tool, result));

    private object? WithWrapUp(object? result) =>
        WrapUpNotice() is { } notice && AsText(result) is { } text && Interlocked.Exchange(ref _wrappingUp, 1) == 0
            ? $"{text}\n\n{notice}"
            : result;

    /// <summary>The answer to a reading call that comes when the pass should be finishing, or null
    /// when the call may run.</summary>
    private string? RefusedRead(string tool)
    {
        if (!IsReading(tool) || wrapUp?.IsNeeded?.Invoke(tool) == true || WrapUpNotice() is not { } notice)
        {
            return null;
        }

        Interlocked.Exchange(ref _wrappingUp, 1);
        Interlocked.Increment(ref _refusedReads);
        _counts.AddOrUpdate(tool, (1, 0), (_, c) => (c.Calls + 1, c.Failed));
        return $"Not run: this pass reads nothing more.\n\n{notice}";
    }

    private string? WrapUpNotice() =>
        wrapUp?.Time is { } time && time.Left <= time.Limit * WrapUpShare
            ? string.Create(CultureInfo.InvariantCulture, $"[momos] {Math.Max(0, time.Left.TotalSeconds):0} seconds are left. {wrapUp.Instruction}")
            : wrapUp is { Budget: var budget } && budget.Remaining <= budget.Limit * WrapUpShare
            ? string.Create(CultureInfo.InvariantCulture, $"[momos] {budget.Remaining:N0} of {budget.Limit:N0} tokens are left. {wrapUp.Instruction}")
            : wrapUp is { Calls: { } calls } && calls - wrapUp.Budget.Calls <= calls * WrapUpShare
            ? string.Create(CultureInfo.InvariantCulture, $"[momos] {Math.Max(0, calls - wrapUp.Budget.Calls)} of {calls} answers are left. {wrapUp.Instruction}")
            : null;

    private object? WithNudge(string tool, object? result)
    {
        _counts.AddOrUpdate(tool, (1, 0), (_, c) => (c.Calls + 1, c.Failed));
        if (!IsReading(tool))
        {
            Interlocked.Exchange(ref _readsInARow, 0);
            return result;
        }

        var reads = Interlocked.Increment(ref _readsInARow);
        if (reads < readsBeforeNudge || AsText(result) is not { } text)
        {
            return result;
        }

        Interlocked.Exchange(ref _readsInARow, 0);
        Interlocked.Increment(ref _nudges);
        return text + string.Create(CultureInfo.InvariantCulture,
            $"\n\n[momos] {reads} reads in a row without a proposal. Propose what you have found so far before reading more: when this pass runs out of time or tokens it keeps only what you proposed.");
    }

    private string Threw(string tool, Exception ex)
    {
        _counts.AddOrUpdate(tool, (1, 1), (_, c) => (c.Calls + 1, c.Failed + 1));
        Interlocked.Exchange(ref _readsInARow, 0);
        // The type and, for JSON, the path of the bad argument — never the message, which may
        // quote the argument's value and so the repository.
        var where = ex is JsonException { Path: { } path } ? $" at {path}" : string.Empty;
        logger?.LogWarning("{Tool} call failed before it ran — {Exception}{Where}", tool, ex.GetType().Name, where);
        return $"Rejected: this call could not be carried out ({ex.GetType().Name}{where}: {ex.Message}). Check the argument names and types against the tool's schema and call again.";
    }

    private static string? AsText(object? result) => result switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        _ => null,
    };

    private sealed class Watched(AIFunction inner, PassToolMonitor monitor) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            if (monitor.RefusedRead(Name) is { } refusal)
            {
                return refusal;
            }

            // The model's answer ended inside this call, or was no JSON: what arrived of the arguments may still bind, and
            // half a command would then run as if it had been meant.
            if (FunctionInvokingChatClient.CurrentContext?.CallContent is { Exception: { } unreadable } call && call.Name == Name)
            {
                return monitor.Threw(Name, unreadable);
            }

            object? result;
            try
            {
                result = await base.InvokeCoreAsync(arguments, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return monitor.Threw(Name, ex);
            }

            return monitor.Completed(Name, result);
        }
    }
}
