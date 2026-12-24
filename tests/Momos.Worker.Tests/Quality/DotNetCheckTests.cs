using System.Text.Json;
using Microsoft.Extensions.Options;
using Momos.Worker.Execution;
using Momos.Worker.Quality;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Quality;

public sealed class DotNetCheckTests
{
    private const string NuGet = "https://api.nuget.org/v3/index.json";

    /// <summary>What the sandbox answers; the shapes are those of the real SDK.</summary>
    private sealed class Sandbox
    {
        public string[] Files { get; init; } = ["App.slnx", "src/App/App.csproj"];
        public bool HasSdk { get; init; } = true;
        public bool SdkCanBeFetched { get; init; } = true;
        public Func<string, bool> Restores { get; init; } = _ => true;
        public string Vulnerable { get; init; } = Report();
        public string Deprecated { get; init; } = Report();
        public bool Builds { get; init; } = true;
        public string Log { get; init; } = "";
        public string SecurityLog { get; init; } = "";
        public string TestsEnded { get; init; } = "ended";
        public string TestLog { get; init; } = "Passed!  - Failed:     0, Passed:    57, Skipped:     1, Total:    58, Duration: 281 ms - App.Tests.dll (net10.0)";
        public List<ExecutionCommand> Commands { get; } = [];
        private bool _installed;

        public async Task<Dictionary<string, AxisOutcome>> ExamineAsync()
        {
            var runtime = new FakeExecutionRuntimeProvider { Respond = Answer };
            var outcomes = new Dictionary<string, AxisOutcome>();
            await new DotNetCheck(runtime, Options.Create(new StaticQualityOptions()), TimeProvider.System).ExamineAsync(new("s"), outcomes.Add, CancellationToken.None);
            return outcomes;
        }

        private ExecutionCommandResult Answer(ExecutionCommand command)
        {
            Commands.Add(command);
            if (command.Name == "git")
            {
                return command.Args[0] == "rev-parse" ? Ok("/work/repo\n")
                    : Ok(string.Concat(Files.Where(f => f.Contains(".sln", StringComparison.Ordinal) == (command.Args[0] == "grep")).Select(f => f + "\0")));
            }

            // sh -c <script> sh <directory> <dotnet's arguments>
            var args = command.Args.Skip(4).ToList();
            return args switch
            {
                ["--version"] => HasSdk || (_installed && command.Args[1].Contains("export DOTNET_ROOT=")) ? Ok("11.0.101\n") : new(false, "", "The command could not be loaded\n\nRequested SDK version: 10.0.100\nglobal.json file: x", 1),
                ["10.0.100"] => (_installed = SdkCanBeFetched) ? Ok() : Failed,
                ["restore", var file, ..] => Restores(file) ? Ok() : Failed,
                ["list", _, _, "--vulnerable", ..] => Ok(Vulnerable),
                ["list", _, _, "--deprecated", ..] => Ok(Deprecated),
                ["list", _, _, "--outdated", ..] => Ok(Report(Package("A.Pack", "1.0.0"), Package("a.pack", "1.0.0"))),
                ["build", ..] => Builds ? Ok() : Failed,
                ["msbuild", var project, "-getProperty:IsTestProject,IsTestingPlatformApplication"] => Ok($$$"""{"Properties":{"IsTestProject": "","IsTestingPlatformApplication": "{{{(project.Contains("Tests", StringComparison.Ordinal) ? "true" : "")}}}" } }"""),
                _ when command.Args[1].Contains("CA[0-9]+", StringComparison.Ordinal) => Ok(SecurityLog),
                [_, "--solution" or "--project", ..] => Ok(TestsEnded + "\n"),
                _ => Ok(command.Args[1].Contains("/tests-", StringComparison.Ordinal) ? TestLog : Log),
            };
        }

        private static ExecutionCommandResult Ok(string output = "") => new(true, output, null, 1);

        private static ExecutionCommandResult Failed => new(false, null, "no", 1);
    }

    private static object Package(string id, string version, params (string Severity, string Url)[] advisories) =>
        new { id, requestedVersion = version, resolvedVersion = version, vulnerabilities = advisories.Select(a => new { severity = a.Severity, advisoryurl = a.Url }) };

    private static string Report(params object[] packages) => Report(NuGet, packages, []);

    private static string Report(string source, object[] packages, object[] transitive) => JsonSerializer.Serialize(new
    {
        version = 1,
        sources = new[] { source },
        projects = new object[]
        {
            new { path = "/work/repo/src/Clean/Clean.csproj" },
            new
            {
                path = "/work/repo/src/App/App.csproj",
                frameworks = new[] { "net10.0", "net8.0" }.Select(framework => new { framework, topLevelPackages = packages, transitivePackages = transitive }),
            },
        },
    });

    [Fact]
    public async Task ACleanRepository_IsNormal()
    {
        var sandbox = new Sandbox();
        var outcomes = await sandbox.ExamineAsync();

        Assert.All(outcomes.Values, o => Assert.Equal((ExamVerdict.Normal, 0, null), (o.Verdict, o.Count, o.Reason)));
        Assert.Equal(["dependencies.vulnerable", "dependencies.deprecated", "build", "tests", "security.code"], outcomes.Keys);
        Assert.Equal("dotnet build App.slnx --no-restore -nologo -tl:off", Assert.Single(outcomes["build"].Evidence).Command);
        Assert.Contains(new ExamMeasurementPayload("packages-behind-latest", "1"), outcomes["build"].Measurements);
        // The SDK looks for global.json from the working directory up.
        Assert.All(sandbox.Commands.Where(c => c.Args.Contains("App.slnx")), c => Assert.Equal("/work/repo/", c.Args[3]));
    }

    [Fact]
    public async Task TheSdkARepositoryPins_IsFetched_AndUsedForItsCommands()
    {
        var sandbox = new Sandbox { HasSdk = false };
        var outcomes = await sandbox.ExamineAsync();

        Assert.Equal(ExamVerdict.Normal, outcomes["build"].Verdict);
        Assert.All(sandbox.Commands.Where(c => c.Args.Contains("App.slnx")), c => Assert.Contains("export DOTNET_ROOT=", c.Args[1], StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnePackage_IsOneFollowUp_AtTheProjectsThatUseIt()
    {
        var outcome = (await new Sandbox
        {
            Vulnerable = Report(
                NuGet,
                [Package("Old.Json", "8.0.0", ("Moderate", "https://example.org/1"), ("Critical", "https://example.org/2"))],
                [Package("Deep.Pack", "1.0.0", ("Low", "https://example.org/3"))]),
        }.ExamineAsync())["dependencies.vulnerable"];

        Assert.Equal((ExamVerdict.Abnormal, 2), (outcome.Verdict, outcome.Count));
        Assert.Equal([("Old.Json", FollowUpSeverity.Critical), ("Deep.Pack", FollowUpSeverity.Minor)], outcome.FollowUps.Select(f => (f.RuleId, f.Severity)));
        Assert.Equal("Moderate: https://example.org/1; Critical: https://example.org/2", outcome.FollowUps[0].Statement);
        Assert.Equal(new FollowUpLocationPayload("src/App/App.csproj", Note: "8.0.0"), Assert.Single(outcome.FollowUps[0].Locations));
        Assert.Equal("1.0.0 (transitive)", Assert.Single(outcome.FollowUps[1].Locations).Note);
        Assert.Equal("Moderate Critical Old.Json 8.0.0\nLow Deep.Pack 1.0.0", Assert.Single(outcome.Evidence).Excerpt);
    }

    [Fact]
    public async Task AVulnerabilityOfModerateSeverity_IsSomethingToWatch() => Assert.Equal(
        ExamVerdict.Watch,
        (await new Sandbox { Vulnerable = Report(Package("Old.Json", "8.0.0", ("Moderate", "u"))) }.ExamineAsync())["dependencies.vulnerable"].Verdict);

    [Fact]
    public async Task ADeprecatedPackage_IsSomethingToWatch_AndNamesItsAlternative()
    {
        var outcome = (await new Sandbox
        {
            Deprecated = Report(new { id = "Old.Db", resolvedVersion = "2.0.0", deprecationReasons = new[] { "Legacy" }, alternativePackage = new { id = "New.Db", versionRange = ">= 0.0.0" } }),
        }.ExamineAsync())["dependencies.deprecated"];

        Assert.Equal(ExamVerdict.Watch, outcome.Verdict);
        Assert.Equal("Legacy; Alternative: New.Db", Assert.Single(outcome.FollowUps).Statement);
    }

    [Theory]
    [InlineData("""{"version":1,"problems":[{"text":"Restore failed.","level":"error"}]}""")]
    [InlineData("""{"version":1,"sources":[],"projects":[{"path":"/wo""")]
    [InlineData("""{"projects":[{"path":"a","frameworks":[{"topLevelPackages":[{"id":"x"}]}]}]}""")]
    [InlineData("[]")]
    [InlineData("")]
    public async Task APackageReportThatCannotBeRead_IsNoCleanOne(string report)
    {
        var outcomes = await new Sandbox { Vulnerable = report }.ExamineAsync();

        Assert.Equal((ExamVerdict.NotExamined, "the package report could not be read"), (outcomes["dependencies.vulnerable"].Verdict, outcomes["dependencies.vulnerable"].Reason));
        Assert.Equal(ExamVerdict.Normal, outcomes["build"].Verdict);
    }

    [Fact]
    public async Task ASourceThatKnowsNoVulnerabilities_IsNoCleanAnswer()
    {
        var outcome = (await new Sandbox { Vulnerable = Report("https://feed.example/nuget.org", [], []) }.ExamineAsync())["dependencies.vulnerable"];

        Assert.Equal(ExamVerdict.NotExamined, outcome.Verdict);
        Assert.StartsWith("nuget.org is not among", outcome.Reason, StringComparison.Ordinal);
    }

    private const string Warnings = """
        /work/repo/src/App/C.cs(1,23): warning CS0169: The field 'C._a[0]' is never used [/work/repo/src/App/App.csproj::TargetFramework=net10.0]
        /work/repo/src/App/C.cs(1,23): warning CS0169: The field 'C._a[0]' is never used [/work/repo/src/App/App.csproj::TargetFramework=net8.0]
        /work/repo/src/App/Data (old).cs(7,5): warning CA2100: Review the query [/work/repo/src/App/App.csproj]
        /work/repo/src/App/obj/Debug/net10.0/G.g.cs(3,1): warning CS0169: The field 'G.b' is never used [/work/repo/src/App/App.csproj]
        /work/repo/src/App/App.csproj : warning NU1510: PackageReference X will not be pruned.
        """;

    [Fact]
    public async Task WarningsOfOneRule_AreOneFollowUp()
    {
        var outcome = (await new Sandbox { Log = Warnings }.ExamineAsync())["build"];

        Assert.Equal((ExamVerdict.Watch, 4), (outcome.Verdict, outcome.Count));
        Assert.Equal("0 errors, 4 warnings\n2 CS0169\n1 CA2100\n1 NU1510", Assert.Single(outcome.Evidence).Excerpt);
        // A security rule the project itself has on is told by the axis of those rules.
        Assert.Equal([("CS0169", FollowUpSeverity.Minor), ("NU1510", FollowUpSeverity.Minor)], outcome.FollowUps.Select(f => (f.RuleId, f.Severity)));
        // A generated file is no place to fix anything.
        Assert.Equal([new("src/App/C.cs", 1, 1), new("src/App/App.csproj")], outcome.FollowUps[0].Locations);
        Assert.Equal("The field 'C._a[0]' is never used", outcome.FollowUps[0].Statement);
    }

    [Fact]
    public async Task ASecurityRule_IsSomethingToWatch_OutsideTheTests()
    {
        const string Log = """
            /work/repo/src/App/Data.cs(7,5): warning CA2100: Review the query [/work/repo/src/App/App.csproj::TargetFramework=net10.0]
            /work/repo/src/App/Data.cs(7,5): warning CA2100: Review the query [/work/repo/src/App/App.csproj::TargetFramework=net8.0]
            /work/repo/src/App/Data.cs(7,5): warning CA3001: Potential SQL injection [/work/repo/src/App/App.csproj]
            /work/repo/src/App/Native.cs(3,1): warning CA5392: No DefaultDllImportSearchPaths [/work/repo/src/App/App.csproj]
            /work/repo/src/App/C.cs(3,1): warning CA1822: Can be static [/work/repo/src/App/App.csproj]
            /work/repo/tests/App.Tests/T.cs(3,1): warning CA5394: Random is insecure [/work/repo/tests/App.Tests/App.Tests.csproj]
            """;

        var outcome = (await new Sandbox { SecurityLog = Log }.ExamineAsync())["security.code"];

        Assert.Equal((ExamVerdict.Watch, 2, null), (outcome.Verdict, outcome.Count, outcome.Reason));
        Assert.Equal("1 CA3001\n1 CA2100", Assert.Single(outcome.Evidence).Excerpt);
        Assert.Equal([("CA3001", FollowUpSeverity.Major), ("CA2100", FollowUpSeverity.Minor)], outcome.FollowUps.Select(f => (f.RuleId, f.Severity)));
        Assert.Equal(new("src/App/Data.cs", 7, 7), Assert.Single(outcome.FollowUps[0].Locations));
    }

    [Fact]
    public async Task CodeTheSecurityRulesDoNotRead_IsNotCalledNormal() => Assert.Equal(
        (ExamVerdict.NotExamined, "the security rules read C# and Visual Basic only"),
        (await new Sandbox { Files = ["App.slnx", "src/App/App.fsproj"] }.ExamineAsync())["security.code"] is var o ? (o.Verdict, o.Reason) : default);

    [Fact]
    public async Task ACompilerError_IsAbnormal()
    {
        var outcome = (await new Sandbox { Builds = false, Log = Warnings + "\n/work/repo/src/App/a.fs(5,15): error FS0001: This expression was expected to have type 'int' [/work/repo/src/App/App.fsproj]" }.ExamineAsync())["build"];

        Assert.Equal((ExamVerdict.Abnormal, 5), (outcome.Verdict, outcome.Count));
        Assert.Equal(("FS0001", FollowUpSeverity.Major), (outcome.FollowUps[0].RuleId, outcome.FollowUps[0].Severity));
    }

    [Fact]
    public async Task ABuildThatFailsAroundTheCompiler_IsNotExamined()
    {
        var log = "/sdk/Sdk.targets(10,5): error NETSDK1147: To build this project, the following workloads must be installed: android [/work/repo/src/App/App.csproj]";

        var outcome = (await new Sandbox { Builds = false, Log = log }.ExamineAsync())["build"];

        Assert.Equal((ExamVerdict.NotExamined, "the build did not finish"), (outcome.Verdict, outcome.Reason));
        Assert.Empty(outcome.FollowUps);
    }

    [Fact]
    public async Task AFailingTest_IsSomethingToWatch_AndNoFollowUp()
    {
        const string VsTest = """
              Failed App.Tests.OrderTests.Total(quantity: 2) [415 ms]
            Failed!  - Failed:     1, Passed:    26, Skipped:     2, Total:    29, Duration: 5 s - App.Tests.dll (net10.0)
            Passed!  - Failed:     0, Passed:     3, Skipped:     0, Total:     3, Duration: 5 s - Other.Tests.dll (net10.0)
            """;
        const string Platform = """
            failed App.Tests.OrderTests.Total(quantity: 2) (968ms)
            Test run summary: Failed!
              failed: 1
              succeeded: 29
              skipped: 2
            """;
        foreach (var log in new[] { VsTest, Platform })
        {
            var outcome = (await new Sandbox { TestsEnded = "failed", TestLog = log }.ExamineAsync())["tests"];

            Assert.Equal((ExamVerdict.Watch, 1, null), (outcome.Verdict, outcome.Count, outcome.Reason));
            Assert.Equal("1 failed, 29 passed, 2 skipped\nApp.Tests.OrderTests.Total(quantity: 2)", Assert.Single(outcome.Evidence).Excerpt);
            Assert.Empty(outcome.FollowUps);
        }
    }

    [Theory]
    [InlineData("ended", "", "no test ran")]
    [InlineData("failed", "", "the tests could not be run")]
    [InlineData("out of time", "Passed!  - Failed:     0, Passed:    57, Skipped:     1, Total:    58, Duration: 1 s - A.dll (net10.0)", "the tests did not end in the time they have")]
    [InlineData("failed", "Passed!  - Failed:     0, Passed:    57, Skipped:     1, Total:    58, Duration: 1 s - A.dll (net10.0)\nTest Run Aborted.", "a test run was aborted")]
    public async Task TestsThatDidNotAllRun_AreNotCalledNormal(string ended, string log, string reason)
    {
        var outcome = (await new Sandbox { TestsEnded = ended, TestLog = log }.ExamineAsync())["tests"];

        Assert.Equal((ExamVerdict.NotExamined, 0, reason), (outcome.Verdict, outcome.Count, outcome.Reason));
    }

    [Fact]
    public async Task CodeThatDoesNotBuild_IsNotTested()
    {
        var sandbox = new Sandbox { Builds = false, Log = "/work/repo/a.cs(1,1): error CS0029: no [/work/repo/a.csproj]" };

        var outcomes = await sandbox.ExamineAsync();
        Assert.Equal(("the code does not build here", "the code does not build here"), (outcomes["tests"].Reason, outcomes["security.code"].Reason));
        Assert.DoesNotContain(sandbox.Commands, c => c.Args.Contains("--solution"));
    }

    [Fact]
    public async Task WhatKeepsTheSdkFromReading_IsTheReason()
    {
        async Task<string?> ReasonAsync(Sandbox sandbox)
        {
            var outcomes = await sandbox.ExamineAsync();
            Assert.All(outcomes.Values, o => Assert.Equal(ExamVerdict.NotExamined, o.Verdict));
            Assert.Equal(5, outcomes.Count);
            return outcomes["build"].Reason;
        }

        Assert.Equal("the repository has no .NET solution or project", await ReasonAsync(new Sandbox { Files = [] }));
        Assert.Equal("the .NET SDK the repository asks for could not be had", await ReasonAsync(new Sandbox { HasSdk = false, SdkCanBeFetched = false }));
        Assert.Equal("the packages could not be restored", await ReasonAsync(new Sandbox { Restores = _ => false }));
    }

    [Fact]
    public async Task WhenOnlySomeSolutionsCouldBeRead_WhatWasFoundStands_AndNothingIsNormal()
    {
        var outcomes = await new Sandbox { Files = ["a/A.sln", "b/B.sln"], Restores = f => f == "A.sln", Log = Warnings }.ExamineAsync();

        Assert.Equal((ExamVerdict.NotExamined, "b/B.sln: the packages could not be restored"), (outcomes["dependencies.vulnerable"].Verdict, outcomes["dependencies.vulnerable"].Reason));
        Assert.Equal((ExamVerdict.Watch, "b/B.sln: the packages could not be restored"), (outcomes["build"].Verdict, outcomes["build"].Reason));
    }

    [Fact]
    public async Task WhatStoppedSeveralSolutions_IsSaidOnce() => Assert.Equal(
        "a/A.sln, b/B.sln: the packages could not be restored",
        (await new Sandbox { Files = ["a/A.sln", "b/B.sln"], Restores = _ => false }.ExamineAsync())["build"].Reason);

    [Fact]
    public void Targets_AreTheTopmostSolutions_OrTheProjects()
    {
        Assert.Equal(["App.slnx"], DotNetCheck.Targets(["App.slnx", "App.sln", "samples/S.sln", "src/A/A.csproj"]));
        Assert.Equal(["a/A.sln", "ab/B.slnx"], DotNetCheck.Targets(["a/A.sln", "a/x/X.slnx", "ab/B.slnx"]));
        Assert.Equal(["a/A.fsproj", "b/B.csproj"], DotNetCheck.Targets(["b/B.csproj", "a/A.fsproj"]));
    }

    [Fact]
    public async Task MoreSolutionsThanAreRead_AreNotCalledNormal() => Assert.Equal(
        "only the first 10 of 11 solutions and projects were read",
        (await new Sandbox { Files = [.. Enumerable.Range(0, 11).Select(i => $"p{i:00}/P.csproj")] }.ExamineAsync())["build"].Reason);
}
