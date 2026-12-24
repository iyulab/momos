using System.Text.RegularExpressions;
using Momos.Host.Domain;

namespace Momos.Host.Reporting;

/// <summary>
/// The fixed text of a checkup report's own pages, in one of <see cref="ReportLanguage.Supported"/>.
/// Only the report's own sentences live here; free text (project names, reasons, chapter titles)
/// is passed in already escaped and is never translated.
/// </summary>
internal sealed record ReportText
{
    public required Func<string, string> Title { get; init; }

    /// <summary>The line under the title: commit (a code span), date, report language.</summary>
    public required Func<string, string, string, string> Header { get; init; }

    public required string DefaultBranch { get; init; }

    public required string ExamStatusHeading { get; init; }
    public required string LimitsHeading { get; init; }
    public required string LimitsIntro { get; init; }
    public required string NoLimits { get; init; }

    /// <summary>Program, then its reason — already escaped, or null.</summary>
    public required Func<string, string?, string> DidNotRun { get; init; }

    public required Func<string, string?, string> RanInPart { get; init; }

    /// <summary>Puts the fixed phrases of an exam's reason — what the Worker records in English
    /// — into the report's language. Anything it does not recognise (a chapter file name, an
    /// exception type) is left as written.</summary>
    public required Func<string, string> TranslateReason { get; init; }
    public required Func<string, string> NotFinished { get; init; }

    /// <summary>The number of chapters, then the markdown link to the unknowns page.</summary>
    public required Func<int, string, string> ChaptersNotAnalyzed { get; init; }

    public required Func<int, string> ChaptersPartial { get; init; }
    public required Func<string, string> ProgramsNotIncluded { get; init; }

    public required string AppendicesHeading { get; init; }
    public required string ResultsTitle { get; init; }
    public required string FollowUpsTitle { get; init; }
    public required string ManualTitle { get; init; }
    public required string UnknownsTitle { get; init; }
    public required string EvidenceTitle { get; init; }
    public required Func<string, string> ExamRecordTitle { get; init; }

    /// <summary>The markdown link target of the summary page, relative to the page it is on.</summary>
    public required Func<string, string> BackToSummary { get; init; }

    public required string ResultsIntro { get; init; }
    public required string ProgramColumn { get; init; }
    public required string StatusColumn { get; init; }
    public required string DetailColumn { get; init; }
    public required string NotIncluded { get; init; }
    public required Func<ExamRunStatus, string> Status { get; init; }

    /// <summary>Chapters written, then chapters in the outline.</summary>
    public required Func<int, int, string> ChaptersWritten { get; init; }

    public required string NoFollowUps { get; init; }
    public required string FollowUpsIntro { get; init; }
    public required string VerdictsHeading { get; init; }
    public required string AxisColumn { get; init; }
    public required string VerdictColumn { get; init; }
    public required string RuleColumn { get; init; }
    public required Func<ExamVerdict, string> Verdict { get; init; }
    public required Func<FollowUpSeverity, string> Severity { get; init; }
    public required Func<FollowUpGrade, string> Grade { get; init; }
    public required string SeverityColumn { get; init; }
    public required string FollowUpColumn { get; init; }
    public required string PlacesColumn { get; init; }
    public required string ProblemHeading { get; init; }
    public required string PlacesHeading { get; init; }

    /// <summary>Places not listed, of a follow-up that has more than the report carries.</summary>
    public required Func<int, string> MorePlaces { get; init; }

    public required string WhyHeading { get; init; }
    public required string SuggestionHeading { get; init; }

    /// <summary>The scanner's own words, already escaped.</summary>
    public required Func<string, string> ToolSays { get; init; }

    public required Func<string, string, string> SeenIn { get; init; }

    /// <summary>How many axes came out abnormal, to watch, normal and not examined, in that order.</summary>
    public required Func<int, int, int, int, string> Tally { get; init; }
    public required string EvidenceHeading { get; init; }
    public required string MeasurementsHeading { get; init; }

    public required string RequestLabel { get; init; }
    public required string ReasonLabel { get; init; }
    public required string ModelVersionLabel { get; init; }
    public required string CommitLabel { get; init; }
    /// <summary>Beside a verdict that rests on part of the repository only.</summary>
    public required Func<string, string> NotAllRead { get; init; }

    public required string NoModel { get; init; }
    public required string NoCoverage { get; init; }
    public required string AnalyzedHeading { get; init; }
    public required string NotAnalyzedHeading { get; init; }
    public required string RejectedHeading { get; init; }
    public required string CountColumn { get; init; }
    public required string NoneRecorded { get; init; }
    public required string NoChapters { get; init; }

    public static ReportText For(string language) => language switch
    {
        "en" => English,
        "ko" => Korean,
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, "No report text for this language."),
    };

    // The phrases the Worker and the Host write into an exam's reason (English). Order matters: the
    // longer phrase first.
    private static readonly (Regex Pattern, string Replacement)[] KoreanReasonPhrases =
    [
        (new Regex(@"Abandoned after (\d+) attempts: the Worker running it stopped reporting each time\.?", RegexOptions.CultureInvariant), "$1번 시도했으나 매번 요청을 처리하던 Worker가 응답을 멈춰 포기했다"),
        (new Regex(@"stopped after (\d+) rejections in a row from (\w+) for ([^;]+)", RegexOptions.CultureInvariant), "같은 사유로 $1번 연속 기각되어 중단했다($2)"),
        (new Regex(@"the model call failed \((\w+)\)", RegexOptions.CultureInvariant), "모델 호출이 실패했다($1)"),
        (new Regex(@"time budget reached", RegexOptions.CultureInvariant), "시간 예산에 도달했다"),
        (new Regex(@"token budget reached", RegexOptions.CultureInvariant), "토큰 예산에 도달했다"),
        (new Regex(@"Only project files and git history are read; source code is not analyzed", RegexOptions.CultureInvariant), "프로젝트 파일과 git 이력만 읽었다. 소스 코드는 분석하지 않았다"),
        (new Regex(@"Only \.NET project files \(\*\.csproj\) are recognized; other build systems are not read", RegexOptions.CultureInvariant), ".NET 프로젝트 파일(*.csproj)만 알아본다. 다른 빌드 체계는 읽지 않았다"),
        (new Regex(@"(\S+) is not a well-formed MSBuild project file", RegexOptions.CultureInvariant), "$1은(는) 올바른 MSBuild 프로젝트 파일이 아니다"),
        (new Regex(@"Language-model analysis is turned off by configuration; this model holds deterministic facts only", RegexOptions.CultureInvariant), "설정에서 언어 모델 분석을 껐다. 이 모델에는 기계로 뽑은 사실만 있다"),
        (new Regex(@"Language-model analysis did not run \((\w+)\); this model holds deterministic facts only", RegexOptions.CultureInvariant), "언어 모델 분석이 돌지 않았다($1). 이 모델에는 기계로 뽑은 사실만 있다"),
        (new Regex(@"The overview pass did not finish \((.+)\); no chapters were written", RegexOptions.CultureInvariant), "개관이 끝나지 않아($1) 장을 쓰지 못했다"),
        (new Regex(@"the scanner could not be fetched into the sandbox", RegexOptions.CultureInvariant), "스캐너를 샌드박스에 내려받지 못했다"),
        (new Regex(@"the scanner did not finish", RegexOptions.CultureInvariant), "스캐너가 끝나지 않았다"),
        (new Regex(@"the scanner's answer could not be read", RegexOptions.CultureInvariant), "스캐너의 답을 읽지 못했다"),
        (new Regex(@"the files of the commit could not be listed", RegexOptions.CultureInvariant), "커밋의 파일 목록을 얻지 못했다"),
        (new Regex(@"the time limit of the exam was reached", RegexOptions.CultureInvariant), "검사의 시간 상한에 이르렀다"),
        (new Regex(@"the check gave no verdict", RegexOptions.CultureInvariant), "검사가 판정을 내지 않았다"),
        (new Regex(@"the repository has no \.NET solution or project", RegexOptions.CultureInvariant), "리포에 .NET 솔루션이나 프로젝트가 없다"),
        (new Regex(@"the \.NET SDK the repository asks for could not be had", RegexOptions.CultureInvariant), "리포가 요구하는 .NET SDK를 구하지 못했다"),
        (new Regex(@"the packages could not be restored", RegexOptions.CultureInvariant), "패키지를 복원하지 못했다"),
        (new Regex(@"the package report could not be read", RegexOptions.CultureInvariant), "패키지 보고를 읽지 못했다"),
        (new Regex(@"the build did not finish", RegexOptions.CultureInvariant), "빌드가 끝나지 않았다"),
        (new Regex(@"the code does not build here", RegexOptions.CultureInvariant), "코드가 여기서 빌드되지 않는다"),
        (new Regex(@"no time was left for the tests", RegexOptions.CultureInvariant), "시험을 돌릴 시간이 남지 않았다"),
        (new Regex(@"the tests did not end in the time they have", RegexOptions.CultureInvariant), "시험이 주어진 시간 안에 끝나지 않았다"),
        (new Regex(@"a test run was aborted", RegexOptions.CultureInvariant), "시험 실행이 중간에 멈췄다"),
        (new Regex(@"the tests could not be run", RegexOptions.CultureInvariant), "시험을 돌리지 못했다"),
        (new Regex(@"the security rules read C# and Visual Basic only", RegexOptions.CultureInvariant), "보안 규칙은 C#과 Visual Basic만 읽는다"),
        (new Regex(@"no test ran", RegexOptions.CultureInvariant), "돌아간 시험이 없다"),
        (new Regex(@"the Worker does not know this axis", RegexOptions.CultureInvariant), "이 검사를 돌린 Worker가 이 항목을 모르는 판이다"),
        (new Regex(@"nuget\.org is not among the package sources, and it is where the answer comes from", RegexOptions.CultureInvariant), "패키지 소스에 답의 출처인 nuget.org가 없다"),
        (new Regex(@"only the first (\d+) of (\d+) solutions and projects were read", RegexOptions.CultureInvariant), "솔루션과 프로젝트 $2개 가운데 처음 $1개만 읽었다"),
        (new Regex(@"the check failed \((\w+)\)", RegexOptions.CultureInvariant), "검사가 실패했다($1)"),
        (new Regex(@"\bpartial — ", RegexOptions.CultureInvariant), "일부만 작성 — "),
    ];

    private static string KoreanReason(string reason) =>
        KoreanReasonPhrases.Aggregate(reason, (text, phrase) => phrase.Pattern.Replace(text, phrase.Replacement));

    private static string WithReason(string sentence, string? reason) =>
        reason is null ? $"{sentence}." : $"{sentence}: {reason.TrimEnd('.')}.";

    private static readonly ReportText English = new()
    {
        Title = project => $"{project} checkup results",
        Header = (commit, date, language) => $"Commit {commit} · {date} · report language `{language}`.",
        DefaultBranch = "the default branch",
        ExamStatusHeading = "Exam status",
        LimitsHeading = "Limits of this checkup",
        LimitsIntro = "What this checkup did not look at, or did not finish. None of this says those parts are sound — only that this checkup does not know them.",
        NoLimits = "Every program in this checkup ran to the end.",
        DidNotRun = (program, reason) => WithReason($"`{program}` did not run", reason),
        RanInPart = (program, reason) => WithReason($"`{program}` ran only in part", reason),
        TranslateReason = reason => reason,
        NotFinished = program => $"`{program}` has not finished.",
        ChaptersNotAnalyzed = (n, link) => $"{n} chapter{(n == 1 ? " was" : "s were")} not analyzed — see {link}.",
        ChaptersPartial = n => $"{n} chapter{(n == 1 ? " was" : "s were")} written only in part.",
        ProgramsNotIncluded = programs => $"Not included in this checkup: {programs}.",
        AppendicesHeading = "Appendices",
        ResultsTitle = "Exam results",
        FollowUpsTitle = "Follow-ups",
        ManualTitle = "Engineering manual",
        UnknownsTitle = "What the design analysis does not know",
        EvidenceTitle = "Evidence: every component and claim",
        ExamRecordTitle = program => $"Exam record: {program}",
        BackToSummary = summary => $"Back to the [summary]({summary}).",
        ResultsIntro = "Every exam program and how it ended in this checkup. A program the checkup did not include is listed as such, so its absence is not read as a clean result.",
        ProgramColumn = "Program",
        StatusColumn = "Status",
        DetailColumn = "Detail",
        NotIncluded = "Not included in this checkup",
        Status = status => status switch
        {
            ExamRunStatus.Completed => "Completed",
            ExamRunStatus.Partial => "Partial",
            ExamRunStatus.NotRun => "Not run",
            _ => "Not finished",
        },
        ChaptersWritten = (written, total) => $"{written} of {total} chapters written",
        NoFollowUps = "No follow-ups: the programs that ran raised none. What they did not look at is under the limits in the summary.",
        FollowUpsIntro = "What to look at again, most severe first. The same cause in many places is one follow-up. Each page is written to be the body of an issue as it is: `gh issue create --title \"…\" --body-file <key>.md`.",
        VerdictsHeading = "Verdicts",
        AxisColumn = "Axis",
        VerdictColumn = "Verdict",
        NotAllRead = reason => $"not everything was read: {reason}",
        RuleColumn = "Rule",
        Verdict = v => v switch
        {
            ExamVerdict.Normal => "Normal",
            ExamVerdict.Watch => "Watch",
            ExamVerdict.Abnormal => "Abnormal",
            _ => "Not examined",
        },
        Severity = s => s.ToString(),
        Grade = g => g.ToString(),
        SeverityColumn = "Severity",
        FollowUpColumn = "Follow-up",
        PlacesColumn = "Places",
        ProblemHeading = "What is wrong",
        PlacesHeading = "Where",
        MorePlaces = n => $"and {n} more",
        WhyHeading = "Why it matters",
        SuggestionHeading = "Suggestion",
        ToolSays = text => $"The tool's own words: {text}",
        SeenIn = (commit, date) => $"Seen in {commit} · {date}",
        Tally = (abnormal, watch, normal, notExamined) => $"Verdicts: abnormal **{abnormal}** · watch **{watch}** · normal {normal} · not examined {notExamined}",
        EvidenceHeading = "Commands and their answers",
        MeasurementsHeading = "Measurements",
        RequestLabel = "Request",
        ReasonLabel = "Reason",
        ModelVersionLabel = "Project model version",
        CommitLabel = "Commit",
        NoModel = "This exam produced no project model.",
        NoCoverage = "This model version records no analysis coverage, so what the analysis left unread is unknown.",
        AnalyzedHeading = "Analyzed",
        NotAnalyzedHeading = "Not analyzed",
        RejectedHeading = "Discarded during analysis, by reason",
        CountColumn = "Count",
        NoneRecorded = "None recorded.",
        NoChapters = "The design analysis wrote no chapters for this model version.",
    };

    private static readonly ReportText Korean = new()
    {
        Title = project => $"{project} 검진 결과",
        Header = (commit, date, language) => $"커밋 {commit} · {date} · 결과지 언어 `{language}`.",
        DefaultBranch = "기본 브랜치",
        ExamStatusHeading = "검사 현황",
        LimitsHeading = "이번 검진의 한계",
        LimitsIntro = "이번 검진이 보지 않았거나 끝내지 못한 것이다. 어느 것도 그곳에 문제가 없다는 뜻이 아니다 — 이번 검진이 알지 못한다는 뜻이다.",
        NoLimits = "이 검진의 모든 프로그램이 끝까지 실행됐다.",
        DidNotRun = (program, reason) => WithReason($"`{program}`이(가) 실행되지 않았다", reason),
        RanInPart = (program, reason) => WithReason($"`{program}`이(가) 일부만 실행됐다", reason),
        TranslateReason = KoreanReason,
        NotFinished = program => $"`{program}`이(가) 아직 끝나지 않았다.",
        ChaptersNotAnalyzed = (n, link) => $"{n}개 장을 분석하지 못했다 — {link} 참고.",
        ChaptersPartial = n => $"{n}개 장은 일부만 작성됐다.",
        ProgramsNotIncluded = programs => $"이 검진에 포함되지 않음: {programs}.",
        AppendicesHeading = "부록",
        ResultsTitle = "검사 결과",
        FollowUpsTitle = "재검 권고",
        ManualTitle = "엔지니어링 매뉴얼",
        UnknownsTitle = "설계 분석이 모르는 것",
        EvidenceTitle = "근거: 모든 구성 요소와 진술",
        ExamRecordTitle = program => $"검사 원자료: {program}",
        BackToSummary = summary => $"[요약]({summary})으로 돌아가기.",
        ResultsIntro = "검사 프로그램마다 이번 검진에서 어떻게 끝났는지를 적는다. 이 검진에 포함되지 않은 프로그램도 그렇다고 적어, 빠진 것을 이상 없음으로 읽지 않게 한다.",
        ProgramColumn = "프로그램",
        StatusColumn = "상태",
        DetailColumn = "내용",
        NotIncluded = "이 검진에 포함되지 않음",
        Status = status => status switch
        {
            ExamRunStatus.Completed => "완료",
            ExamRunStatus.Partial => "부분 완료",
            ExamRunStatus.NotRun => "미시행",
            _ => "미완",
        },
        ChaptersWritten = (written, total) => $"장 {total}개 중 {written}개 작성",
        NoFollowUps = "재검 권고 없음 — 실행된 검사가 지적한 것이 없다. 보지 않은 것은 요약의 «이번 검진의 한계»에 있다.",
        FollowUpsIntro = "다시 볼 것을 심한 것부터 적는다. 같은 원인이 여러 곳에 있으면 한 건으로 묶는다. 페이지 하나가 그대로 이슈 하나의 본문이다: `gh issue create --title \"…\" --body-file <키>.md`.",
        VerdictsHeading = "판정",
        AxisColumn = "축",
        VerdictColumn = "판정",
        NotAllRead = reason => $"일부는 읽지 못했다: {reason}",
        RuleColumn = "기준",
        Verdict = v => v switch
        {
            ExamVerdict.Normal => "정상",
            ExamVerdict.Watch => "주의",
            ExamVerdict.Abnormal => "이상",
            _ => "미시행",
        },
        Severity = s => s switch
        {
            FollowUpSeverity.Critical => "치명",
            FollowUpSeverity.Major => "중대",
            FollowUpSeverity.Minor => "경미",
            _ => "사소",
        },
        Grade = g => g == FollowUpGrade.Reproduced ? "재현됨" : "관찰됨",
        SeverityColumn = "심각도",
        FollowUpColumn = "재검 권고",
        PlacesColumn = "곳",
        ProblemHeading = "무엇이 문제인가",
        PlacesHeading = "위치",
        MorePlaces = n => $"그 밖에 {n}곳",
        WhyHeading = "왜 문제인가",
        SuggestionHeading = "제안",
        ToolSays = text => $"도구의 원문: {text}",
        SeenIn = (commit, date) => $"{commit}에서 봄 · {date}",
        Tally = (abnormal, watch, normal, notExamined) => $"판정: 이상 **{abnormal}** · 주의 **{watch}** · 정상 {normal} · 미시행 {notExamined}",
        EvidenceHeading = "명령과 그 답",
        MeasurementsHeading = "측정값",
        RequestLabel = "요청",
        ReasonLabel = "사유",
        ModelVersionLabel = "프로젝트 모델 버전",
        CommitLabel = "커밋",
        NoModel = "이 검사는 프로젝트 모델을 만들지 않았다.",
        NoCoverage = "이 모델 버전은 분석 범위를 기록하지 않아, 분석이 읽지 않은 곳을 알 수 없다.",
        AnalyzedHeading = "분석한 영역",
        NotAnalyzedHeading = "분석하지 못한 영역",
        RejectedHeading = "분석 중 버린 진술(사유별)",
        CountColumn = "수",
        NoneRecorded = "기록 없음.",
        NoChapters = "이 모델 버전에는 설계 분석이 쓴 장이 없다.",
    };
}
