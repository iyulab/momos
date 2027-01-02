using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>What one inspection leaves behind, shared by all of its passes. The caller creates it, so a
/// run that fails can still report what was attempted before that.</summary>
public sealed class InspectionRecord(IExecutionRuntimeProvider runtime, ExecutionSessionHandle session)
{
    public FindingSink Findings { get; } = new();

    public ToolCallTraceSink ToolCalls { get; } = new();

    public RunOutputLedger Outputs { get; } = new(runtime, session);

    /// <summary>What was left out because time, tokens or the model ran out, or null when everything was gone through.</summary>
    public string? IncompleteReason { get; set; }

    /// <summary>Set by the pass that is running: answers a command, given with its kind and its arguments, instead of running it, or lets it run with null.</summary>
    public Func<CommandKind, string, CancellationToken, ValueTask<string?>>? RefuseCommand { get; set; }
}
