using Momos.Worker.Execution;

namespace Momos.Worker.IntegrationTests.Execution;

/// <summary>Real commands over a real git repository: what they print is what a finding may quote.</summary>
public sealed class RunOutputLedgerTests : IAsyncLifetime
{
    private const string Source = "amount=${1:-0}\necho \"total: $((amount * 2))\"\n";

    private readonly LocalProcessExecutionRuntimeProvider _runtime = new();
    private ExecutionSessionHandle _session = null!;
    private RunOutputLedger _outputs = null!;

    public async ValueTask InitializeAsync()
    {
        _session = await _runtime.CreateSessionAsync(new ExecutionSessionRequest("dotnet"));
        _outputs = new RunOutputLedger(_runtime, _session);
        await Run("git", "init", "-q");
        await Run("sh", "-c", $"cat > total.sh <<'X'\n{Source}X");
        await Run("git", "add", ".");
        await Run("git", "commit", "-q", "-m", "total");
        // Only what an agent would have typed counts as typed: start over once the repository is there.
        _outputs = new RunOutputLedger(_runtime, _session);
    }

    public ValueTask DisposeAsync()
    {
        _runtime.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task Run(string command, params string[] args)
    {
        var result = await _runtime.ExecuteAsync(_session, new ExecutionCommand(command, args));
        _outputs.AddCommand(command, args, result.Output, result.Error);
    }

    [Fact]
    public async Task WhatTheProgramPrinted_Counts()
    {
        await Run("sh", "total.sh", "-3");

        var (found, problem) = await _outputs.FindAsync("total: -6", TestContext.Current.CancellationToken);

        Assert.Null(problem);
        Assert.Equal(new QuotedOutput("sh total.sh -3", "total: -6"), found);
    }

    [Fact]
    public async Task TheProgramsOwnSource_DoesNot_EvenNextToARealRun()
    {
        await Run("sh", "-c", "cat total.sh; sh total.sh 1");

        Assert.Null((await _outputs.FindAsync("amount=${1:-0}\necho \"total: $((amount * 2))\"", TestContext.Current.CancellationToken)).Found);
        Assert.Null((await _outputs.FindAsync("echo  \\\"total: $(( amount*2 ))\\\"", TestContext.Current.CancellationToken)).Found);
        Assert.NotNull((await _outputs.FindAsync("echo \"total: $((amount * 2))\"\ntotal: 2", TestContext.Current.CancellationToken)).Found);
    }

    [Fact]
    public async Task AFileTheAgentWroteItself_DoesNot()
    {
        await Run("sh", "-c", "printf 'negative totals are accepted\\n' > note.txt");
        await Run("cat", "note.txt");
        await Run("sh", "-c", "sh total.sh 1 && cat note.txt");

        Assert.Null((await _outputs.FindAsync("negative totals are accepted", TestContext.Current.CancellationToken)).Found);
    }
}
