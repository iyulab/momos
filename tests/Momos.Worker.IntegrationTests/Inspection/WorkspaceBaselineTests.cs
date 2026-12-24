using Momos.Worker.Execution;
using Momos.Worker.Inspection;
using Momos.Worker.IntegrationTests.Execution;

namespace Momos.Worker.IntegrationTests.Inspection;

public sealed class WorkspaceBaselineTests : IDisposable
{
    private readonly LocalProcessExecutionRuntimeProvider _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    [Fact]
    public async Task WhatATesterChanged_IsPutBack_AndWhatWasPreparedAndBuiltStays()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The sandbox is a Linux one.");
        var token = TestContext.Current.CancellationToken;
        var session = await _sandbox.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), token);
        await ShAsync(session, """
            git init -q . && echo bin/ > .gitignore && echo code > app.cs && echo old > 'a file.cs' && git add . && git commit -qm x
            echo prepared > example.cs && echo set > app.cs
            """);

        var baseline = await WorkspaceBaseline.TakeAsync(_sandbox, session, token);
        await ShAsync(session, """
            mkdir -p bin 'left behind' && echo built > bin/app && echo broken > 'left behind/한 test.cs' && echo mine > app.cs && rm 'a file.cs' example.cs
            git add app.cs && git commit -qm mine
            """);

        Assert.True(await baseline!.RestoreAsync(token));
        Assert.True(await baseline.RestoreAsync(token));
        Assert.Equal("set\nold\nprepared\nbuilt\n", await ShAsync(session, "cat app.cs 'a file.cs' example.cs bin/app"));
        Assert.Equal("", await ShAsync(session, "find . -name '*test.cs'"));
    }

    [Fact]
    public async Task WithoutWhatItRemembers_NothingIsRemoved()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The sandbox is a Linux one.");
        var token = TestContext.Current.CancellationToken;
        var session = await _sandbox.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), token);
        Assert.Null(await WorkspaceBaseline.TakeAsync(_sandbox, session, token));

        await ShAsync(session, "git init -q . && echo code > app.cs && git add . && git commit -qm x");
        var baseline = await WorkspaceBaseline.TakeAsync(_sandbox, session, token);
        await ShAsync(session, "rm -rf .git && git init -q .");

        Assert.False(await baseline!.RestoreAsync(token));
        Assert.Equal("code\n", await ShAsync(session, "cat app.cs"));
    }

    private async Task<string> ShAsync(ExecutionSessionHandle session, string line)
    {
        var result = await _sandbox.ExecuteAsync(session, new ExecutionCommand("sh", ["-c", line]), TestContext.Current.CancellationToken);
        Assert.True(result.Success, $"{result.Output}\n{result.Error}");
        return result.Output!;
    }
}
