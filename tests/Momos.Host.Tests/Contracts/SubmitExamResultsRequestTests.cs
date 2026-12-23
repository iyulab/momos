using Momos.Host.Contracts;
using Momos.Host.Domain;

namespace Momos.Host.Tests.Contracts;

public sealed class SubmitExamResultsRequestTests
{
    private static readonly ExamEvidence Evidence = new("git ls-tree", "3 files");
    private static readonly ExamResultDto Large = new(ExamAxis.LargeFiles, ExamVerdict.Watch, 1, null, [Evidence]);
    private static readonly ExamResultDto Secrets = new(ExamAxis.Secrets, ExamVerdict.NotExamined, 0, "no scanner", []);
    private static readonly FollowUpDto File = new(
        ExamAxis.LargeFiles, "file-over-50-mb", FollowUpSeverity.Minor, FollowUpGrade.Observed, null, [new("data/large.bin")], 1);
    private static readonly SubmitExamResultsRequest Valid = new(new string('a', 40), [Large, Secrets], [File], []);

    [Fact]
    public void AnHonestSubmission_HasNoErrors() => Assert.Empty(Valid.Errors(ExamProgram.StaticQuality));

    public static TheoryData<string, SubmitExamResultsRequest> Refused => new()
    {
        { "a short commit", Valid with { BaseCommit = "abc1234" } },
        { "an axis left out", Valid with { Results = [Large] } },
        { "an axis twice", Valid with { Results = [Large, Large, Secrets] } },
        { "an unknown axis", Valid with { Results = [Large, Secrets, Large with { AxisKey = "nope" }] } },
        { "a verdict without evidence", Valid with { Results = [Large with { Evidence = [] }, Secrets] } },
        { "not examined without a reason", Valid with { Results = [Large, Secrets with { Reason = " " }] } },
        { "a count that contradicts the verdict", Valid with { Results = [Large with { Verdict = ExamVerdict.Normal }, Secrets], FollowUps = [] } },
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
