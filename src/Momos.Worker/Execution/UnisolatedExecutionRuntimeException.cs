namespace Momos.Worker.Execution;

/// <summary>
/// Thrown when a sandbox was opened with weaker isolation than was asked for. What runs there could reach
/// other processes and data on a shared machine, so it is refused rather than merely logged.
/// </summary>
public sealed class UnisolatedExecutionRuntimeException(string message) : InvalidOperationException(message);
