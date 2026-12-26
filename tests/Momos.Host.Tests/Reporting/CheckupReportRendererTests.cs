using System.Globalization;
using System.Text.RegularExpressions;
using Momos.Host.Domain;
using Momos.Host.Reporting;

namespace Momos.Host.Tests.Reporting;

public sealed partial class CheckupReportRendererTests
{
    private static Checkup Checkup(string language, ExamRunStatus status, string? reason = null) => new()
    {
        ProjectId = Guid.NewGuid(),
        Language = language,
        BaseCommit = "abc1234",
        Status = CheckupStatus.Completed,
        CompletedAt = DateTimeOffset.Parse("2026-09-30T00:00:00Z", CultureInfo.InvariantCulture),
        Exams = [new ExamRun { Program = ExamProgram.DesignAnalysis, RequestId = Guid.NewGuid(), Status = status, Reason = reason }],
    };

    private static string Doc(IReadOnlyList<ReportDocument> tree, string path) => Assert.Single(tree, d => d.Path == path).Content;

    [Fact]
    public void TheReport_FollowsTheCheckupLayout()
    {
        var docs = CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.Completed), DeepReportRendererTests.SampleModel());
        var paths = docs.Select(d => d.Path).ToList();

        Assert.Equal(["index.md", "results.md", "followups/index.md", "exams/design-analysis.md"], paths.Take(4));
        Assert.Contains(paths, p => p.StartsWith("manual/", StringComparison.Ordinal));
        Assert.Contains(paths, p => p.StartsWith("evidence/claims/", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.StartsWith("claims/", StringComparison.Ordinal));
        Assert.Equal(paths.Count, paths.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void AKoreanCheckup_WritesItsOwnPagesInKorean() =>
        Assert.Contains("검진 결과", CheckupReportRenderer.Render("acme", Checkup("ko", ExamRunStatus.Completed), DeepReportRendererTests.SampleModel())[0].Content);

    /// <summary>Whatever is left of a page once everything the model says is taken out is the
    /// report's own text, and none of it may stay in English.</summary>
    [Fact]
    public void AKoreanCheckup_LeavesNoSentenceOfItsOwnInEnglish()
    {
        var model = DeepReportRendererTests.WithCoverage(DeepReportRendererTests.SampleModel(), new ModelCoverage(
            [],
            [new CoverageGap("manual-chapter", "risks.md: token budget reached"), new CoverageGap("manual-chapter", "core-flows.md: partial — time budget reached")],
            [],
            null));
        var said = model.Claims.Select(c => c.Statement)
            .Concat(model.Outline.SelectMany(s => new[] { s.Title, s.Purpose }))
            .Concat(model.Components.SelectMany(c => new[] { c.Name, c.Kind, c.Responsibility }))
            .Concat(model.Patterns.Select(p => p.Name))
            .Concat(model.Flows.Select(f => f.Name))
            .Concat(model.Invariants.SelectMany(i => new[] { i.Statement, i.Kind }))
            .Concat(model.Intents.Select(i => i.Statement))
            .Concat(model.Decisions.SelectMany(d => d.Alternatives.Append(d.Summary).Append(d.Rationale)))
            .Append("acme").Append("Uncovered &lt;b&gt;a token&lt;/b&gt;").OfType<string>().Where(t => t.Length > 0).OrderByDescending(t => t.Length).ToList();

        foreach (var page in CheckupReportRenderer.Render("acme", Checkup("ko", ExamRunStatus.Partial, "token budget reached"), model)
            .Concat(CheckupReportRenderer.Render("acme", WithFollowUps("ko"), model))
            .Where(d => !d.Path.StartsWith("exams/", StringComparison.Ordinal))) // the raw record keeps the Worker's words
        {
            var own = CodeOrLinkTarget().Replace(page.Content, "");
            own = said.Aggregate(own, (text, words) => text.Replace(words, "", StringComparison.Ordinal));
            Assert.False(EnglishWords().IsMatch(own), $"{page.Path}: {EnglishWords().Match(own).Value}");
        }
    }

    [GeneratedRegex(@"```.*?```|`[^`\n]*`|\]\([^)]*\)", RegexOptions.Singleline)]
    private static partial Regex CodeOrLinkTarget();

    [GeneratedRegex(@"[A-Za-z]{3,} +[A-Za-z]{2,}.*|^#+ [A-Za-z]{3,}.*|\| (?:Fact|History|Assessment|High|Medium|Low|Proposed) \|", RegexOptions.Multiline)]
    private static partial Regex EnglishWords();

    [Fact]
    public void ADesignAnalysisThatNeverRan_StillGivesAReport_ThatSaysWhy()
    {
        var docs = CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.NotRun, "clone failed"), model: null);

        Assert.Contains("clone failed", docs.Single(d => d.Path == "manual/index.md").Content);
        Assert.Contains("clone failed", docs.Single(d => d.Path == "results.md").Content);
    }

    private static Checkup WithFollowUps(string language)
    {
        var checkup = Checkup(language, ExamRunStatus.Completed);
        checkup.Exams.Add(new ExamRun
        {
            Program = ExamProgram.StaticQuality,
            RequestId = Guid.NewGuid(),
            Status = ExamRunStatus.Partial,
            Reason = "repository.large-files: the files of the commit could not be listed",
            Results =
            [
                new ExamResult { AxisKey = ExamAxis.Secrets, Verdict = ExamVerdict.Watch, Count = 22, Evidence = [new("gitleaks dir .", "github-pat: 22\n```\nnot the end")] },
                new ExamResult { AxisKey = ExamAxis.LargeFiles, Verdict = ExamVerdict.NotExamined, Count = 0, Reason = "the files of the commit could not be listed" },
            ],
            FollowUps =
            [
                new FollowUp
                {
                    Key = "0123456789ab", AxisKey = ExamAxis.Secrets, RuleId = "github-pat", Severity = FollowUpSeverity.Major, Grade = FollowUpGrade.Observed, // gitleaks:allow
                    Statement = "Uncovered <b>a token</b>", Locations = [new("src/a.cs", 3, 3), new("src/b.cs", 5, 9)], LocationCount = 22,
                },
            ],
            Measurements = [new("gitleaks-version", "8.30.1")],
        });
        return checkup;
    }

    [Fact]
    public void AFollowUp_HasAPageThatCanBeFiledAsItIs()
    {
        var docs = CheckupReportRenderer.Render("acme", WithFollowUps("en"), DeepReportRendererTests.SampleModel());
        var page = Doc(docs, "followups/0123456789ab.md");

        Assert.StartsWith("# [Major · Observed] Text that looks like a credential is committed (github-pat)\n", page);
        Assert.Contains("- `src/a.cs:3`\n- `src/b.cs:5-9`\n- and 20 more\n", page);
        Assert.Contains("&lt;b&gt;a token", page);
        Assert.EndsWith("`momos-finding:0123456789ab`\n", page);
        // An issue cannot follow a link to another page of the report, and has to say what was looked at.
        Assert.DoesNotContain("](", page);
        Assert.Contains("Seen in ", page);
        Assert.Contains("Verdicts: abnormal **0** · watch **1** · normal 0 · not examined 1\n", Doc(docs, "index.md"));
        Assert.Contains("(0123456789ab.md) | 22 |", Doc(docs, "followups/index.md"));
        Assert.Contains("  - Committed secrets — **Watch** · 22 places", Doc(docs, "index.md"));
        Assert.DoesNotContain("not everything was read", Doc(docs, "results.md"));
        // Evidence that holds a fence of its own cannot end the one around it.
        Assert.Contains("````text\n$ gitleaks dir .\n", Doc(docs, "exams/static-quality.md"));
    }

    [Fact]
    public void AVerdictOnPartOfTheRepository_SaysWhatWasNotRead()
    {
        var checkup = WithFollowUps("ko");
        checkup.Exams[^1].Results.Add(new ExamResult { AxisKey = ExamAxis.Build, Verdict = ExamVerdict.Watch, Count = 2, Reason = "b/B.sln: the build did not finish", Evidence = [new("dotnet build", "2 warnings")] });

        var results = Doc(CheckupReportRenderer.Render("acme", checkup, null), "results.md");

        Assert.Contains("**주의** · 빌드가 지적한 곳 2군데 · 일부는 읽지 못했다: b/B.sln: 빌드가 끝나지 않았다", results);
    }

    [Fact]
    public void EveryAxis_HasTextInEveryLanguage()
    {
        foreach (var axis in ExamProgram.All.SelectMany(ExamAxis.Of))
        {
            Assert.All(ReportLanguage.Supported, language => Assert.NotEmpty(AxisText.For(language, axis).Name));
        }
    }

    [Fact]
    public void ProgramsThisCheckupDidNotInclude_AreSaidToBeNotIncluded_NotNormal()
    {
        var results = CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.Completed), DeepReportRendererTests.SampleModel()).Single(d => d.Path == "results.md").Content;

        Assert.Contains("static-quality", results);
        Assert.Contains("Not included in this checkup", results);
        Assert.DoesNotContain("Normal", results);
    }

    /// <summary>A chapter the analysis never got to, recorded in the model's coverage.</summary>
    private static ProjectModel WithAChapterNotAnalyzed() => DeepReportRendererTests.WithCoverage(DeepReportRendererTests.SampleModel(), new ModelCoverage(
        [], [new CoverageGap("manual-chapter", "risks.md: token budget reached")], [], null));

    public static TheoryData<string> Trees => ["follow-ups", "en completed", "ko completed", "en partial", "not run", "no outline"];

    private static IReadOnlyList<ReportDocument> Tree(string name) => name switch
    {
        "follow-ups" => CheckupReportRenderer.Render("acme", WithFollowUps("ko"), DeepReportRendererTests.SampleModel()),
        "en completed" => CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.Completed), DeepReportRendererTests.SampleModel()),
        "ko completed" => CheckupReportRenderer.Render("acme", Checkup("ko", ExamRunStatus.Completed), DeepReportRendererTests.SampleModel()),
        "en partial" => CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.Partial, "token budget reached"), WithAChapterNotAnalyzed()),
        "not run" => CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.NotRun, "clone failed"), model: null),
        "no outline" => CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.Completed), DeepReportRendererTests.SampleModel(m => m.Outline.Clear())),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(Trees))]
    public void EveryRelativeLink_PointsAtADocumentInTheTree(string tree) =>
        DeepReportRendererTests.AssertEveryRelativeLinkResolves(Tree(tree));

    [Theory]
    [MemberData(nameof(Trees))]
    public void EveryDocument_IsReachableFromTheIndex(string tree) =>
        DeepReportRendererTests.AssertEveryDocumentIsReachableFrom(Tree(tree), "index.md");

    [Fact]
    public void TheEvidenceIndex_ListsComponentsAndClaimsNoChapterPlaces()
    {
        var docs = CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.Completed), DeepReportRendererTests.SampleModel(m => m.Outline.Clear()));
        var evidence = Doc(docs, "evidence/index.md");

        Assert.Contains("(components/cmp.lib.md)", evidence);
        Assert.Contains("(claims/clm.ref.md)", evidence);
        Assert.Contains("[summary](../index.md)", evidence);
        Assert.Contains("(evidence/index.md)", Doc(docs, "index.md"));
    }

    [Fact]
    public void RepositoryTextInAChapterTitle_StaysText()
    {
        var docs = CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.Completed), DeepReportRendererTests.SampleModel(m =>
            m.Outline[0] = m.Outline[0] with { Title = "Links like [[cite:1]] and <b>bold</b>" }));

        foreach (var page in new[] { Doc(docs, "index.md"), Doc(docs, "manual/system-map.md") })
        {
            // A chapter title shown as link text also has its remaining brackets escaped, so the
            // wiki-link pair is broken at its first bracket either way.
            Assert.Contains("&#91;", page);
            Assert.Contains("&lt;b&gt;", page);
            Assert.DoesNotContain("[[cite:1]]", page);
            Assert.DoesNotContain("<b>", page);
        }
    }

    [Fact]
    public void TheIndex_StatesWhatThisCheckupCouldNotDo_AndHasNoOverallVerdict()
    {
        var model = WithAChapterNotAnalyzed();
        var index = Doc(CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.Partial, "token budget reached"), model), "index.md");

        Assert.StartsWith("# acme checkup results\n", index);
        Assert.Contains("`abc1234`", index);
        Assert.Contains("2026-09-30", index);
        Assert.Contains("## Limits of this checkup", index);
        Assert.Contains("token budget reached", index);
        Assert.Contains("static-quality", index);
        Assert.Contains("1 chapter", index);
        Assert.DoesNotContain("Opinion", index);
    }

    [Fact]
    public void FollowUps_SayThereAreNone_BecauseNoProgramRaisesThem()
    {
        var followups = Doc(CheckupReportRenderer.Render("acme", Checkup("en", ExamRunStatus.Completed), DeepReportRendererTests.SampleModel()), "followups/index.md");

        Assert.Contains("No follow-ups", followups);
    }

    [Fact]
    public void TheExamPage_CarriesTheRawRecordOfTheDesignAnalysis()
    {
        var checkup = Checkup("en", ExamRunStatus.Completed);
        var model = DeepReportRendererTests.WithCoverage(DeepReportRendererTests.SampleModel(), new ModelCoverage(
            [new CoverageArea("source-files", "12 files")], [new CoverageGap("history", "shallow clone")], [new CoverageRejection("evidence out of range", 2)], null));
        var exam = Doc(CheckupReportRenderer.Render("acme", checkup, model), "exams/design-analysis.md");

        Assert.Contains(checkup.Exams[0].RequestId.ToString(), exam);
        Assert.Contains("12 files", exam);
        Assert.Contains("shallow clone", exam);
        Assert.Contains("evidence out of range", exam);
        Assert.Contains("| 2 |", exam);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ko")]
    public void EveryPage_EndsLinesInLf(string language)
    {
        var docs = CheckupReportRenderer.Render("acme", Checkup(language, ExamRunStatus.Completed), DeepReportRendererTests.SampleModel());

        Assert.All(docs, d => Assert.DoesNotContain('\r', d.Content));
    }

    [Fact]
    public void AKoreanSummary_ReadsTheExamReasonInKorean_WhileTheRecordKeepsTheWorkersOriginal()
    {
        const string reason = "chapter-3.md: partial — time budget reached; chapter-4.md: stopped after 5 rejections in a row from ProposeClaim for evidence without the identifier that locates it";
        var docs = CheckupReportRenderer.Render("acme", Checkup("ko", ExamRunStatus.Partial, reason), DeepReportRendererTests.SampleModel());

        var index = Doc(docs, "index.md");
        Assert.Contains("시간 예산에 도달했다", index, StringComparison.Ordinal);
        Assert.Contains("5번 연속 기각되어 중단했다(ProposeClaim)", index, StringComparison.Ordinal);
        Assert.DoesNotContain("time budget reached", index, StringComparison.Ordinal);
        Assert.Contains("time budget reached", Doc(docs, "exams/design-analysis.md"), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAbandonedRequestReason_IsTranslatedToo() =>
        Assert.Equal("3번 시도했으나 매번 요청을 처리하던 Worker가 응답을 멈춰 포기했다",
            ReportText.For("ko").TranslateReason("Abandoned after 3 attempts: the Worker running it stopped reporting each time."));

    [Fact]
    public void ReportText_RefusesALanguageItHasNoTextFor() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ReportText.For("ja"));
}
