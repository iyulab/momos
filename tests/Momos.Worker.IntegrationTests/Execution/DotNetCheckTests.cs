using Momos.Worker.Execution;
using Momos.Worker.Quality;

namespace Momos.Worker.IntegrationTests.Execution;

/// <summary>The real SDK against a small repository: the check reads the SDK's text, and only the SDK can tell
/// whether that text still looks as expected.</summary>
public sealed class DotNetCheckTests
{
    [Theory]
    [InlineData("class C { int unused; }", ExamVerdict.Watch, "CS0169")]
    [InlineData("class C { int x = true; }", ExamVerdict.Abnormal, "CS0029")]
    public async Task WhatTheCompilerSays_IsReadWithItsPlace(string source, ExamVerdict verdict, string rule)
    {
        using var runtime = new LocalProcessExecutionRuntimeProvider();
        var session = await runtime.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), TestContext.Current.CancellationToken);
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>";
        var created = await runtime.ExecuteAsync(session, new ExecutionCommand(
            "sh", ["-ec", "git init -q; mkdir 'src dir'; printf '%s' \"$1\" > 'src dir/App.csproj'; printf '%s' \"$2\" > 'src dir/C.cs'; git add .", "sh", Project, source]), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        var outcomes = new Dictionary<string, AxisOutcome>();

        await new DotNetCheck(runtime).ExamineAsync(session, outcomes.Add, CancellationToken.None);

        Assert.Equal((verdict, null), (outcomes["build"].Verdict, outcomes["build"].Reason));
        var followUp = Assert.Single(outcomes["build"].FollowUps, f => f.RuleId == rule);
        Assert.Equal(("src dir/C.cs", 1), (followUp.Locations[0].Path, followUp.Locations[0].StartLine));
        Assert.Equal((ExamVerdict.Normal, null), (outcomes["dependencies.vulnerable"].Verdict, outcomes["dependencies.vulnerable"].Reason));
    }
}
