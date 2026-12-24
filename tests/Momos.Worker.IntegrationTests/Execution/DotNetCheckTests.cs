using Microsoft.Extensions.Options;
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

        await new DotNetCheck(runtime, Options.Create(new StaticQualityOptions()), TimeProvider.System).ExamineAsync(session, outcomes.Add, CancellationToken.None);

        Assert.Equal((verdict, null), (outcomes["build"].Verdict, outcomes["build"].Reason));
        var followUp = Assert.Single(outcomes["build"].FollowUps, f => f.RuleId == rule);
        Assert.Equal(("src dir/C.cs", 1), (followUp.Locations[0].Path, followUp.Locations[0].StartLine));
        Assert.Equal((ExamVerdict.Normal, null), (outcomes["dependencies.vulnerable"].Verdict, outcomes["dependencies.vulnerable"].Reason));
    }

    [Fact]
    public async Task ASecurityRuleAProjectHasOff_IsReadAllTheSame()
    {
        using var runtime = new LocalProcessExecutionRuntimeProvider();
        var session = await runtime.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), TestContext.Current.CancellationToken);
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup></Project>";
        const string Source = """
            var app = Microsoft.AspNetCore.Builder.WebApplication.Create(args);
            app.Run();
            public class FilesController : Microsoft.AspNetCore.Mvc.ControllerBase
            {
                [Microsoft.AspNetCore.Mvc.HttpGet] public string Get([Microsoft.AspNetCore.Mvc.FromQuery] string name) => System.IO.File.ReadAllText("/data/" + name);
            }
            """;
        var created = await runtime.ExecuteAsync(session, new ExecutionCommand(
            "sh", ["-ec", "git init -q; printf '%s' \"$1\" > App.csproj; printf '%s' \"$2\" > C.cs; git add .", "sh", Project, Source]), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        var outcomes = new Dictionary<string, AxisOutcome>();

        await new DotNetCheck(runtime, Options.Create(new StaticQualityOptions()), TimeProvider.System).ExamineAsync(session, outcomes.Add, CancellationToken.None);

        Assert.Equal(ExamVerdict.Normal, outcomes["build"].Verdict);
        var security = outcomes["security.code"];
        Assert.Equal((ExamVerdict.Watch, 1, null), (security.Verdict, security.Count, security.Reason));
        Assert.Equal(("CA3003", FollowUpSeverity.Major, 5), (security.FollowUps[0].RuleId, security.FollowUps[0].Severity, security.FollowUps[0].Locations[0].StartLine));
    }

    [Theory]
    [InlineData("""<PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.0.1" /><PackageReference Include="xunit" Version="2.9.3" /><PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />""", "{}")]
    [InlineData("""<PackageReference Include="xunit.v3" Version="4.0.4" />""", """{"test":{"runner":"Microsoft.Testing.Platform"}}""")]
    public async Task WhatTheTestsSay_IsReadForBothRunners(string packages, string globalJson)
    {
        using var runtime = new LocalProcessExecutionRuntimeProvider();
        var session = await runtime.CreateSessionAsync(new ExecutionSessionRequest("dotnet"), TestContext.Current.CancellationToken);
        var project = $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup>{packages}</ItemGroup></Project>";
        const string Source = "public class T { [Xunit.Fact] public void Good() { } [Xunit.Fact] public void Bad() => Xunit.Assert.Fail(\"no\"); }";
        var created = await runtime.ExecuteAsync(session, new ExecutionCommand(
            "sh", ["-ec", "git init -q; printf '%s' \"$1\" > App.csproj; printf '%s' \"$2\" > T.cs; printf '%s' \"$3\" > global.json; git add .", "sh", project, Source, globalJson]), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        var outcomes = new Dictionary<string, AxisOutcome>();

        await new DotNetCheck(runtime, Options.Create(new StaticQualityOptions()), TimeProvider.System).ExamineAsync(session, outcomes.Add, CancellationToken.None);

        var tests = outcomes["tests"];
        Assert.Equal((ExamVerdict.Watch, 1, null), (tests.Verdict, tests.Count, tests.Reason));
        Assert.Equal("1 failed, 1 passed, 0 skipped\nT.Bad", Assert.Single(tests.Evidence).Excerpt);
    }
}
