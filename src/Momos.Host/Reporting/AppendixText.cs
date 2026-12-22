using Momos.Host.Domain;

namespace Momos.Host.Reporting;

/// <summary>
/// The fixed text of the design analysis's own pages — chapters, components, claims, the evidence
/// index and the unknowns — in one of <see cref="ReportLanguage.Supported"/>. Free text and markdown
/// links are passed in already rendered. The two languages share one structure; only words differ.
/// </summary>
internal sealed record AppendixText
{
    public required Func<string, string> BackToSummary { get; init; }

    /// <summary>What a claim's grades and verdicts, and an intent's source, are called.</summary>
    public required Func<Enum, string> Grade { get; init; }

    /// <summary>Puts the fixed phrases of a recorded reason into the report's language.</summary>
    public required Func<string, string> Reason { get; init; }

    // Chapters
    public required Func<string, string> PartialChapter { get; init; }
    public required Func<string, string> ChapterNotAnalyzed { get; init; }
    public required string NoEvidence { get; init; }
    public required string OwnerSummary { get; init; }
    public required string NoOwnerSummary { get; init; }
    public required string Details { get; init; }
    public required Func<string, string> BackedBy { get; init; }
    public required Func<string, string> Component { get; init; }
    public required Func<string, string> Pattern { get; init; }
    public required Func<string, string> AppliesTo { get; init; }
    public required Func<string, string> Decision { get; init; }
    public required Func<string, string> RationaleUnrecorded { get; init; }
    public required Func<string, string> Rationale { get; init; }
    public required Func<string, string> Alternatives { get; init; }
    public required Func<string, string> Intent { get; init; }
    public required Func<string, string> Source { get; init; }
    public required Func<string, string> Flow { get; init; }
    public required Func<string, string> Invariant { get; init; }
    public required Func<string, string> Kind { get; init; }
    public required string WholeMap { get; init; }
    public required Func<string, string> Map { get; init; }
    public required Func<string, string> BlockNotFound { get; init; }

    // Evidence index, components and claims
    public required string EvidenceTitle { get; init; }
    public required Func<int, string> EvidenceIntro { get; init; }
    public required string Structure { get; init; }
    public required string NoComponents { get; init; }
    public required string ComponentColumn { get; init; }
    public required string KindColumn { get; init; }
    public required string Claims { get; init; }
    public required string ClaimColumn { get; init; }
    public required string Tier { get; init; }
    public required string Confidence { get; init; }
    public required string Origin { get; init; }
    public required string Status { get; init; }
    public required string Statement { get; init; }
    public required string Relations { get; init; }

    /// <summary>The other component's link, then the relation's kind: it points at the page's own component.</summary>
    public required Func<string, string, string> Incoming { get; init; }

    public required string ClaimsBehindComponent { get; init; }
    public required Func<string, string> Claim { get; init; }
    public required string Evidence { get; init; }
    public required string DeveloperVerdict { get; init; }

    /// <summary>The verdict, then its date or null.</summary>
    public required Func<string, string?, string> Verdict { get; init; }

    public required Func<string, string> Commit { get; init; }
    public required Func<string, string> PullRequest { get; init; }
    public required Func<string, string> Issue { get; init; }
    public required Func<string, string> Finding { get; init; }
    public required Func<string, string> Interprets { get; init; }

    // Unknowns
    public required string UnknownsTitle { get; init; }
    public required string UnknownsIntro { get; init; }
    public required string AreasNotAnalyzed { get; init; }
    public required string NoCoverage { get; init; }
    public required string NoUnreadAreas { get; init; }
    public required string WhyDecided { get; init; }
    public required string WhyDecidedIntro { get; init; }
    public required Func<string, string> Why { get; init; }
    public required string StillRight { get; init; }
    public required Func<string, string> StillRightIntro { get; init; }

    /// <summary>The earlier verdict, then the wording it was given for.</summary>
    public required Func<string, string, string> EarlierVerdict { get; init; }

    public required string ReadingRight { get; init; }
    public required Func<string, string> ReadingRightIntro { get; init; }
    public required string Disputed { get; init; }
    public required string DisputedIntro { get; init; }
    public required string ChaptersNotAnalyzed { get; init; }
    public required string ChaptersNotAnalyzedIntro { get; init; }
    public required string ChaptersWithoutEvidence { get; init; }
    public required string NoEvidenceInline { get; init; }
    public required string NotPlaced { get; init; }
    public required string NotPlacedIntro { get; init; }
    public required string Discarded { get; init; }
    public required string DiscardedIntro { get; init; }

    public static AppendixText For(string language) => language switch
    {
        "en" => English,
        "ko" => Korean,
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, "No report text for this language."),
    };

    public static AppendixText English { get; } = new()
    {
        BackToSummary = summary => $"Back to the [summary]({summary}).",
        Grade = grade => grade.ToString(),
        Reason = reason => reason,

        PartialChapter = reason => $"This chapter is partial: {reason}.",
        ChapterNotAnalyzed = reason => $"This chapter was not analyzed: {reason}.",
        NoEvidence = "No evidence for this chapter was found in this repository.",
        OwnerSummary = "Owner summary",
        NoOwnerSummary = "No owner summary was produced for this chapter.",
        Details = "Details",
        BackedBy = claims => $"Backed by {claims}.",
        Component = name => $"Component: {name}",
        Pattern = name => $"Pattern: {name}",
        AppliesTo = components => $"Applies to {components}.",
        Decision = summary => $"Decision: {summary}",
        RationaleUnrecorded = unknowns => $"Rationale: _unrecorded_ — asked in [what this report does not know]({unknowns}).",
        Rationale = rationale => $"Rationale: {rationale}",
        Alternatives = alternatives => $"Alternatives: {alternatives}.",
        Intent = statement => $"Intent: {statement}",
        Source = source => $"Source: {source}.",
        Flow = name => $"Flow: {name}",
        Invariant = statement => $"Invariant: {statement}",
        Kind = kind => $"Kind: {kind}.",
        WholeMap = "Map: whole structure",
        Map = name => $"Map: {name}",
        BlockNotFound = block => $"{block} — not found in this model version.",

        EvidenceTitle = "Evidence",
        EvidenceIntro = version => $"Every component and every claim of project model version {version}, each on a page of its own.",
        Structure = "Structure",
        NoComponents = "No components were extracted from this commit.",
        ComponentColumn = "Component",
        KindColumn = "Kind",
        Claims = "Claims",
        ClaimColumn = "Claim",
        Tier = "Tier",
        Confidence = "Confidence",
        Origin = "Origin",
        Status = "Status",
        Statement = "Statement",
        Relations = "Relations",
        Incoming = (component, kind) => $"{component} {kind} this",
        ClaimsBehindComponent = "Claims behind this component",
        Claim = key => $"Claim {key}.",
        Evidence = "Evidence",
        DeveloperVerdict = "Developer verdict",
        Verdict = (verdict, date) => date is null ? $"{verdict}." : $"{verdict} on {date}.",
        Commit = sha => $"commit {sha}",
        PullRequest = url => $"pull request {url}",
        Issue = url => $"issue {url}",
        Finding = inspection => $"reproduced finding (inspection {inspection})",
        Interprets = claim => $"interprets {claim}",

        UnknownsTitle = "What this report does not know",
        UnknownsIntro = "Everything below is either unread, unexplained, or waiting for a developer's verdict — this page is kept even when it is short, because an empty one would be a claim too.",
        AreasNotAnalyzed = "Areas not analyzed",
        NoCoverage = "This model version records no analysis coverage, so what the analysis left unread is unknown.",
        NoUnreadAreas = "The analysis recorded no unread areas.",
        WhyDecided = "Why was this decided?",
        WhyDecidedIntro = "These decisions are visible in the repository, but nothing in it records why they were made. To answer, record the reason in the repository — a commit message or a document — and analyze again: a history claim can then back it.",
        // "<summary> — why?" reads the same whether the summary is a sentence or a phrase.
        Why = summary => $"{summary} — why?",
        StillRight = "Is this still right?",
        StillRightIntro = route => $"A developer judged these claims, and the latest analysis worded them differently, so the verdict no longer applies. Answer again through `{route}`.",
        EarlierVerdict = (verdict, before) => $"{verdict} as “{before}”",
        ReadingRight = "Is this reading right?",
        ReadingRightIntro = route => $"Low-confidence claims no developer has judged yet. Answer with a verdict — Confirmed, Disputed, or Corrected — through `{route}`.",
        Disputed = "Disputed claims",
        DisputedIntro = "A developer said these are wrong and gave no correction; the model still holds them until an analysis says otherwise.",
        ChaptersNotAnalyzed = "Chapters not analyzed",
        ChaptersNotAnalyzedIntro = "The analysis ran out of budget or stopped before it wrote these chapters; the repository may well hold evidence for them.",
        ChaptersWithoutEvidence = "Chapters without evidence",
        NoEvidenceInline = "no evidence for this chapter was found in this repository.",
        NotPlaced = "Not placed in any chapter",
        NotPlacedIntro = "The analysis proposed these statements but no chapter shows them. They are still claims with evidence, on pages of their own.",
        Discarded = "Discarded during analysis",
        DiscardedIntro = "Statements the analysis proposed but threw away because their evidence did not hold up, by reason:",
    };

    private static AppendixText Korean { get; } = new()
    {
        BackToSummary = ReportText.For("ko").BackToSummary,
        Grade = grade => grade switch
        {
            ClaimTier.Fact => "사실",
            ClaimTier.History => "이력",
            ClaimTier.Assessment => "해석",
            ClaimConfidence.High => "높음",
            ClaimConfidence.Medium => "중간",
            ClaimConfidence.Low => "낮음",
            ClaimOrigin.Deterministic => "기계 추출",
            ClaimOrigin.Synthesized => "언어 모델",
            ClaimStatus.Proposed => "검토 전",
            ClaimStatus.Confirmed => "확인됨",
            ClaimStatus.Disputed => "반박됨",
            ClaimStatus.Corrected => "교정됨",
            IntentSource.Developer => "개발자",
            IntentSource.Document => "문서",
            IntentSource.Inferred => "추정",
            _ => grade.ToString(),
        },
        Reason = ReportText.For("ko").TranslateReason,

        PartialChapter = reason => $"이 장은 일부만 작성됐다: {reason}.",
        ChapterNotAnalyzed = reason => $"이 장은 분석하지 못했다: {reason}.",
        NoEvidence = "이 장에 쓸 근거를 이 리포에서 찾지 못했다.",
        OwnerSummary = "요약",
        NoOwnerSummary = "이 장의 요약은 만들어지지 않았다.",
        Details = "상세",
        BackedBy = claims => $"근거: {claims}.",
        Component = name => $"구성 요소: {name}",
        Pattern = name => $"패턴: {name}",
        AppliesTo = components => $"적용 대상: {components}.",
        Decision = summary => $"결정: {summary}",
        RationaleUnrecorded = unknowns => $"이유: _기록 없음_ — [설계 분석이 모르는 것]({unknowns})에서 묻는다.",
        Rationale = rationale => $"이유: {rationale}",
        Alternatives = alternatives => $"대안: {alternatives}.",
        Intent = statement => $"의도: {statement}",
        Source = source => $"출처: {source}.",
        Flow = name => $"흐름: {name}",
        Invariant = statement => $"불변식: {statement}",
        Kind = kind => $"종류: {kind}.",
        WholeMap = "지도: 전체 구조",
        Map = name => $"지도: {name}",
        BlockNotFound = block => $"{block} — 이 모델 버전에 없다.",

        EvidenceTitle = "근거",
        EvidenceIntro = version => $"프로젝트 모델 버전 {version}의 모든 구성 요소와 진술이며, 저마다 자기 페이지가 있다.",
        Structure = "구조",
        NoComponents = "이 커밋에서 뽑아낸 구성 요소가 없다.",
        ComponentColumn = "구성 요소",
        KindColumn = "종류",
        Claims = "진술",
        ClaimColumn = "진술 키",
        Tier = "성격",
        Confidence = "확신도",
        Origin = "출처",
        Status = "검토",
        Statement = "진술",
        Relations = "관계",
        Incoming = (component, kind) => $"{component} → 이 구성 요소({kind})",
        ClaimsBehindComponent = "이 구성 요소를 뒷받침하는 진술",
        Claim = key => $"진술 {key}.",
        Evidence = "근거",
        DeveloperVerdict = "개발자 판정",
        Verdict = (verdict, date) => date is null ? $"{verdict}." : $"{verdict} ({date}).",
        Commit = sha => $"커밋 {sha}",
        PullRequest = url => $"풀 리퀘스트 {url}",
        Issue = url => $"이슈 {url}",
        Finding = inspection => $"재현된 지적(검사 {inspection})",
        Interprets = claim => $"{claim}에 대한 해석",

        UnknownsTitle = ReportText.For("ko").UnknownsTitle,
        UnknownsIntro = "아래는 읽지 못했거나, 설명되지 않았거나, 개발자의 판정을 기다리는 것이다. 짧아도 이 페이지는 남긴다 — 비어 있다는 것도 하나의 주장이기 때문이다.",
        AreasNotAnalyzed = "분석하지 못한 영역",
        NoCoverage = ReportText.For("ko").NoCoverage,
        NoUnreadAreas = "읽지 못했다고 기록된 영역이 없다.",
        WhyDecided = "왜 이렇게 정했나?",
        WhyDecidedIntro = "리포에서 결정은 보이지만 그 이유는 어디에도 적혀 있지 않다. 답하려면 커밋 메시지나 문서로 리포에 이유를 남기고 다시 분석한다 — 그러면 이력이 근거가 된다.",
        Why = summary => $"{summary} — 이유는?",
        StillRight = "여전히 맞나?",
        StillRightIntro = route => $"개발자가 판정한 진술인데 최근 분석이 문장을 바꿔 그 판정이 더는 이어지지 않는다. `{route}`로 다시 답한다.",
        EarlierVerdict = (verdict, before) => $"이전 문장 “{before}”은(는) {verdict}",
        ReadingRight = "이 해석이 맞나?",
        ReadingRightIntro = route => $"확신도가 낮고 아직 아무도 판정하지 않은 진술이다. `{route}`로 판정(Confirmed · Disputed · Corrected)을 남긴다.",
        Disputed = "반박된 진술",
        DisputedIntro = "개발자가 틀렸다고 했으나 고친 내용은 남기지 않았다. 다음 분석이 달리 말할 때까지 모델에 남아 있다.",
        ChaptersNotAnalyzed = "분석하지 못한 장",
        ChaptersNotAnalyzedIntro = "예산이 떨어졌거나 분석이 멈춰 쓰지 못한 장이다. 리포에 근거가 있을 수 있다.",
        ChaptersWithoutEvidence = "근거를 찾지 못한 장",
        NoEvidenceInline = "이 장에 쓸 근거를 이 리포에서 찾지 못했다.",
        NotPlaced = "어느 장에도 놓이지 않은 진술",
        NotPlacedIntro = "분석이 제안했으나 어느 장에도 나오지 않는 진술이다. 근거가 있는 진술이며 저마다 자기 페이지가 있다.",
        Discarded = "분석 중 버린 진술",
        DiscardedIntro = "분석이 제안했지만 근거가 성립하지 않아 버린 진술의 수를 사유별로 적는다:",
    };
}
