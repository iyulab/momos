using Momos.Host.Contracts;
using Momos.Host.Domain;

namespace Momos.Host.Tests.Contracts;

public sealed class SubmitExamResultsRequestTests
{
    private static readonly ExamEvidence Evidence = new("git ls-tree", "3 files");
    private static readonly ExamResultDto Large = new(ExamAxis.LargeFiles, ExamVerdict.Watch, 1, null, [Evidence]);
    private static readonly ExamResultDto Secrets = new(ExamAxis.Secrets, ExamVerdict.NotExamined, 0, "no scanner", []);
    private static readonly ExamResultDto[] Rest =
        [.. ExamAxis.Of(ExamProgram.StaticQuality).Except([ExamAxis.LargeFiles, ExamAxis.Secrets]).Select(a => new ExamResultDto(a, ExamVerdict.Normal, 0, null, [Evidence]))];
    private static readonly FollowUpDto File = new(
        ExamAxis.LargeFiles, "file-over-50-mb", FollowUpSeverity.Minor, FollowUpGrade.Observed, null, [new("data/large.bin")], 1);
    private static readonly SubmitExamResultsRequest Valid = new(new string('a', 40), [.. Rest, Large, Secrets], [File], []);

    [Fact]
    public void AnHonestSubmission_HasNoErrors() => Assert.Empty(Valid.Errors(ExamProgram.StaticQuality));

    [Fact]
    public void AnAxisTheWorkerDoesNotKnow_IsFilledInAsNotExamined()
    {
        var older = Valid with { Results = [.. Rest, Large] };

        Assert.Empty(older.Errors(ExamProgram.StaticQuality));
        var complete = older.WithEveryAxis(ExamProgram.StaticQuality);
        Assert.Equal(ExamAxis.Of(ExamProgram.StaticQuality).Order(), complete.Results.Select(r => r.AxisKey).Order());
        Assert.Equal((ExamVerdict.NotExamined, "the Worker does not know this axis"), complete.Results.Where(r => r.AxisKey == ExamAxis.Secrets).Select(r => (r.Verdict, r.Reason)).Single());
        Assert.Same(Large, complete.Results.Single(r => r.AxisKey == ExamAxis.LargeFiles));
    }

    [Fact]
    public void WhatStoppedSeveralAxes_IsSaidOnce()
    {
        ExamResultDto Open(string axis, string reason) => new(axis, ExamVerdict.NotExamined, 0, reason, []);

        Assert.Null(CheckupProgress.AxesLeftOpen(Rest));
        Assert.Equal("build, tests: no SDK; repository.secrets: no scanner", CheckupProgress.AxesLeftOpen([Open("build", "no SDK"), Secrets, Open("tests", "no SDK"), Large]));
    }

    public static TheoryData<string, SubmitExamResultsRequest> Refused => new()
    {
        { "a short commit", Valid with { BaseCommit = "abc1234" } },
        { "no results", Valid with { Results = [], FollowUps = [] } },
        { "an axis twice", Valid with { Results = [.. Rest, Large, Large, Secrets] } },
        { "an unknown axis", Valid with { Results = [.. Rest, Large, Secrets, Large with { AxisKey = "nope" }] } },
        { "a verdict without evidence", Valid with { Results = [.. Rest, Large with { Evidence = [] }, Secrets] } },
        { "not examined without a reason", Valid with { Results = [.. Rest, Large, Secrets with { Reason = " " }] } },
        { "normal with something left unread", Valid with { Results = [.. Rest, Large with { Verdict = ExamVerdict.Normal, Count = 0, Reason = "b.sln: no" }, Secrets], FollowUps = [] } },
        { "a count that contradicts the verdict", Valid with { Results = [.. Rest, Large with { Verdict = ExamVerdict.Normal }, Secrets], FollowUps = [] } },
        { "a follow-up on an axis that was not examined", Valid with { FollowUps = [File with { AxisKey = ExamAxis.Secrets }] } },
        { "one rule twice", Valid with { FollowUps = [File, File] } },
        { "a follow-up without a place", Valid with { FollowUps = [File with { Locations = [] }] } },
        { "fewer places than shown", Valid with { FollowUps = [File with { LocationCount = 0 }] } },
        { "a rule id that is not a name", Valid with { FollowUps = [File with { RuleId = "a b](x)" }] } },
        { "a path out of the repository", Valid with { FollowUps = [File with { Locations = [new("../etc/passwd")] }] } },
        { "an absolute path", Valid with { FollowUps = [File with { Locations = [new("/etc/passwd")] }] } },
        { "a line range backwards", Valid with { FollowUps = [File with { Locations = [new("a.cs", 5, 2)] }] } },
        { "a text too long", Valid with { FollowUps = [File with { Statement = new string('x', 2001) }] } },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void WhatCannotBeShownHonestly_IsRefused(string what, SubmitExamResultsRequest submission) =>
        Assert.True(submission.Errors(ExamProgram.StaticQuality).Count > 0, what);

    [Fact]
    public void AFollowUpsKey_IsMadeOfTheCauseOnly_AndStaysAsItIs() =>
        Assert.Equal("b9db0abf3bfb", FollowUp.KeyOf(ExamProgram.StaticQuality, ExamAxis.LargeFiles, "file-over-50-mb"));
}
