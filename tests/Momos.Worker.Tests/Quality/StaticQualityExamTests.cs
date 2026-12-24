using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Momos.Worker.Execution;
using Momos.Worker.Quality;
using Momos.Worker.Tests.Execution;

namespace Momos.Worker.Tests.Quality;

public sealed class StaticQualityExamTests
{
    private const long MB = 1024 * 1024;
    private static readonly ExecutionSessionHandle Session = new("s");
    private readonly FakeTimeProvider _time = new();

    private static FakeExecutionRuntimeProvider Answering(Func<ExecutionCommand, ExecutionCommandResult> respond) => new() { Respond = respond };

    private static ExecutionCommandResult Ok(string output = "") => new(true, output, null, 1);

    private static ExecutionCommandResult Failed => new(false, null, "no", 1);

    private static string Entry(string path, string size) => $"100644 blob 0123456789012345678901234567890123456789 {size,7}\t{path}\0";

    private static Task<AxisOutcome> LargeFilesAsync(params (string Path, long Size)[] files) =>
        new LargeFilesAxis(Answering(_ => Ok(string.Concat(files.Select(f => Entry(f.Path, f.Size.ToString()))) + Entry("vendor/module", "-"))))
            .ExamineAsync(Session, CancellationToken.None);

    [Fact]
    public async Task FilesAtTheLimit_AreNormal()
    {
        var outcome = await LargeFilesAsync(("a.bin", 50 * MB), ("b.cs", 10));

        Assert.Equal(ExamVerdict.Normal, outcome.Verdict);
        Assert.Equal(0, outcome.Count);
        Assert.Empty(outcome.FollowUps);
        Assert.Equal("2 files, 50.0 MB in all; the largest is 50.0 MB", Assert.Single(outcome.Evidence).Excerpt); // the submodule is none
    }

    [Fact]
    public async Task SmallFiles_AreNotSaidToBeEmpty() => Assert.Equal("1 file, under 0.1 MB in all; the largest is under 0.1 MB", Assert.Single((await LargeFilesAsync(("a.cs", 10))).Evidence).Excerpt);

    [Fact]
    public async Task LargeFiles_AreOneFollowUpPerLimit_WithTheirSizes()
    {
        var outcome = await LargeFilesAsync(("한글 자료.zip", 60 * MB), ("big.bin", 150 * MB), ("other.zip", 51 * MB));

        Assert.Equal(ExamVerdict.Abnormal, outcome.Verdict);
        Assert.Equal(3, outcome.Count);
        Assert.Equal(["file-over-100-mb", "file-over-50-mb"], outcome.FollowUps.Select(f => f.RuleId));
        Assert.Equal(("big.bin", "150.0 MB"), outcome.FollowUps[0].Locations.Select(l => (l.Path, l.Note!)).Single());
        Assert.Equal(["한글 자료.zip", "other.zip"], outcome.FollowUps[1].Locations.Select(l => l.Path));
    }

    [Fact]
    public async Task MorePlacesThanAreShown_AreStillCounted()
    {
        var outcome = await LargeFilesAsync([.. Enumerable.Range(0, 25).Select(i => ($"f{i}.bin", 60 * MB))]);

        var followUp = Assert.Single(outcome.FollowUps);
        Assert.Equal(20, followUp.Locations.Count);
        Assert.Equal(25, followUp.LocationCount);
        Assert.Equal(ExamVerdict.Watch, outcome.Verdict);
    }

    private static string Match(string rule, string file, int line) =>
        $$"""{"RuleID":"{{rule}}","Description":"Detected a key.","StartLine":{{line}},"EndLine":{{line}},"Match":"key=REDACTED","Secret":"REDACTED","File":"{{file}}","Fingerprint":"x"}""";

    private static Task<AxisOutcome> SecretsAsync(ExecutionCommandResult report, bool fetched = true, bool scanned = true) =>
        new SecretsAxis(Answering(c => c.Name switch
        {
            "sh" => fetched ? Ok() : Failed,
            "head" => report,
            _ => scanned ? Ok() : Failed,
        })).ExamineAsync(Session, CancellationToken.None);

    [Fact]
    public async Task MatchesOfOneRule_AreOneFollowUp_AndNeverMoreThanSomethingToWatch()
    {
        var outcome = await SecretsAsync(Ok($"[{Match("github-pat", "b.cs", 7)},{Match("github-pat", "a.cs", 3)},{Match("rule of/ours", "a.cs", 9)}]"));

        Assert.Equal(ExamVerdict.Watch, outcome.Verdict);
        Assert.Equal(3, outcome.Count);
        Assert.Equal(["github-pat", "rule-of-ours"], outcome.FollowUps.Select(f => f.RuleId));
        Assert.Equal([("a.cs", 3), ("b.cs", 7)], outcome.FollowUps[0].Locations.Select(l => (l.Path, l.StartLine!.Value)));
        Assert.Equal("Detected a key.", outcome.FollowUps[0].Statement);
        Assert.DoesNotContain("REDACTED", string.Concat(outcome.Evidence), StringComparison.Ordinal);
        Assert.Equal("2 github-pat\n1 rule-of-ours", Assert.Single(outcome.Evidence).Excerpt); // not "rule: count", which the Host redacts
    }

    [Fact]
    public async Task APlaceThatCannotBeShown_IsCountedAndLeftOut()
    {
        var outcome = await SecretsAsync(Ok($"[{Match("github-pat", "../outside", 1)},{Match("github-pat", "a.cs", 3)}]"));

        Assert.Equal(["a.cs"], Assert.Single(outcome.FollowUps).Locations.Select(l => l.Path));
        Assert.Equal(2, outcome.Count);
    }

    [Fact]
    public async Task NoMatches_AreNormal() => Assert.Equal(ExamVerdict.Normal, (await SecretsAsync(Ok("[]\n"))).Verdict);

    [Fact]
    public async Task AScannerThatDidNotAnswer_LeavesTheAxisNotExamined()
    {
        Assert.Equal("the scanner could not be fetched into the sandbox", (await SecretsAsync(Ok("[]"), fetched: false)).Reason);
        Assert.Equal("the scanner did not finish", (await SecretsAsync(Ok("[]"), scanned: false)).Reason);
        foreach (var report in new[] { Ok(), Failed, Ok($"[{Match("github-pat", "a.cs", 3)},{{\"Rule"), Ok("{}"), Ok("[{}]"), Ok("[1]") })
        {
            var outcome = await SecretsAsync(report);
            Assert.Equal((ExamVerdict.NotExamined, "the scanner's answer could not be read"), (outcome.Verdict, outcome.Reason));
        }
    }

    private Task<ExamResultsPayload> ExamAsync(TimeSpan limit, params IQualityCheck[] checks) =>
        new StaticQualityExam(Answering(_ => Ok("abc123\n")), checks, Options.Create(new StaticQualityOptions { MaxDuration = limit }), _time, NullLogger<StaticQualityExam>.Instance)
            .ExamineAsync(Session, CancellationToken.None);

    [Fact]
    public async Task ACheckThatBreaks_CostsOnlyTheVerdictsItHadNotGivenYet()
    {
        var results = await ExamAsync(TimeSpan.FromMinutes(1), new Check(_ => throw new InvalidOperationException("boom")), new Check(_ => Task.CompletedTask));

        Assert.Equal("abc123", results.BaseCommit);
        Assert.Equal([ExamVerdict.Normal, ExamVerdict.NotExamined, ExamVerdict.Normal, ExamVerdict.NotExamined], results.Results.Select(r => r.Verdict));
        Assert.Equal("the check failed (InvalidOperationException)", results.Results[1].Reason);
        Assert.Equal("the check gave no verdict", results.Results[3].Reason);
    }

    [Fact]
    public async Task WhatTheTimeLimitCutsOff_IsNotExamined_AndWhatWasJudgedStands()
    {
        var limit = TimeSpan.FromMinutes(20);
        var overruns = new Check(token =>
        {
            _time.Advance(limit);
            return Task.Delay(Timeout.Infinite, token);
        });

        var results = await ExamAsync(limit, overruns, new Check(_ => Task.CompletedTask));


        Assert.Equal([ExamVerdict.Normal, ExamVerdict.NotExamined, ExamVerdict.NotExamined, ExamVerdict.NotExamined], results.Results.Select(r => r.Verdict));
        Assert.All(results.Results.Skip(1), r => Assert.Equal("the time limit of the exam was reached", r.Reason));
    }

    /// <summary>Judges its first axis, and then does as it is told.</summary>
    private sealed class Check(Func<CancellationToken, Task> then) : IQualityCheck
    {
        public IReadOnlyList<string> Axes => ["first", "second"];

        public Task ExamineAsync(ExecutionSessionHandle session, Action<string, AxisOutcome> judged, CancellationToken cancellationToken)
        {
            judged("first", new AxisOutcome(ExamVerdict.Normal, 0, null, [], [], []));
            return then(cancellationToken);
        }
    }
}
