using Momos.Worker.Execution;

namespace Momos.Worker.Inspection;

/// <summary>What a tester is asked who stopped without handing over what the ones after it start from.</summary>
public static class HandOver
{
    private const int MaxAnswer = 600;

    /// <summary>
    /// <paramref name="instruction"/> with where the hand-over stands. It changes with every command run since, so a tester
    /// who got on is asked again and one that did nothing is let go: one was turned away, mended its test, saw it pass
    /// and stopped there, and nobody after it learned of that test.
    /// </summary>
    public static string Owed(string instruction, RunOutputLedger outputs, string? lastAnswer)
    {
        var text = $"{instruction}\nYou have run {outputs.Runs} command(s) in this inspection, and nothing is handed over yet: that a command of yours succeeded hands nothing over.";
        return lastAnswer is null ? text
            : $"{text} The last time you tried, the answer was:\n{(lastAnswer.Length > MaxAnswer ? lastAnswer[..MaxAnswer] : lastAnswer)}";
    }
}
