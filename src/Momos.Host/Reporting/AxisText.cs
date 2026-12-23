using System.Globalization;
using Momos.Host.Domain;

namespace Momos.Host.Reporting;

/// <summary>What the report says about one exam axis, in one language: what is judged and by which rule, and
/// for its follow-ups what is wrong, why it matters and what to do about it.</summary>
internal sealed record AxisText
{
    public required string Name { get; init; }

    /// <summary>The rule a verdict follows, so that a reader can disagree with it.</summary>
    public required string Rule { get; init; }

    /// <summary>What the count of a verdict that is not normal counts.</summary>
    public required Func<int, string> Found { get; init; }

    /// <summary>A follow-up's title, from its rule id — already escaped.</summary>
    public required Func<string, string> Title { get; init; }

    public required string Problem { get; init; }
    public required string Why { get; init; }
    public required string Suggestion { get; init; }

    public static AxisText For(string language, string axisKey) => (language, axisKey) switch
    {
        ("en", ExamAxis.LargeFiles) => LargeFilesEnglish,
        ("ko", ExamAxis.LargeFiles) => LargeFilesKorean,
        ("en", ExamAxis.Secrets) => SecretsEnglish,
        ("ko", ExamAxis.Secrets) => SecretsKorean,
        _ => throw new ArgumentOutOfRangeException(nameof(axisKey), $"{language}/{axisKey}", "No report text for this axis."),
    };

    private static string Plural(int n, string one, string many) => $"{n.ToString(CultureInfo.InvariantCulture)} {(n == 1 ? one : many)}";

    private static readonly AxisText LargeFilesEnglish = new()
    {
        Name = "Large files",
        Rule = "Watch: a tracked file over 50 MB. Abnormal: over 100 MB. These are the sizes at which GitHub warns about a file and refuses it.",
        Found = n => Plural(n, "file over 50 MB", "files over 50 MB"),
        Title = rule => rule.Contains("100", StringComparison.Ordinal) ? "Files over 100 MB are committed" : "Files over 50 MB are committed",
        Problem = "The files below are tracked in the repository at this commit.",
        Why = "Git keeps every version of a file in every clone, so a large file slows down each checkout for as long as the repository exists, and some hosts refuse a push that contains one.",
        Suggestion = "Keep the files outside the repository, or in Git LFS. Removing them from the current commit does not shrink the history.",
    };

    private static readonly AxisText LargeFilesKorean = new()
    {
        Name = "큰 파일",
        Rule = "주의: 추적되는 파일이 50 MB를 넘는다. 이상: 100 MB를 넘는다. GitHub가 파일에 대해 경고하고 거부하는 크기다.",
        Found = n => $"50 MB를 넘는 파일 {n.ToString(CultureInfo.InvariantCulture)}개",
        Title = rule => rule.Contains("100", StringComparison.Ordinal) ? "100 MB를 넘는 파일이 커밋되어 있다" : "50 MB를 넘는 파일이 커밋되어 있다",
        Problem = "아래 파일이 이 커밋에서 리포에 추적되고 있다.",
        Why = "Git은 파일의 모든 판을 모든 복제본에 남긴다. 큰 파일은 리포가 있는 한 체크아웃마다 시간을 늘리고, 어떤 호스트는 그런 파일이 든 push를 거부한다.",
        Suggestion = "파일을 리포 밖이나 Git LFS에 둔다. 지금 커밋에서 지워도 이력은 줄지 않는다.",
    };

    private static readonly AxisText SecretsEnglish = new()
    {
        Name = "Committed secrets",
        Rule = "Watch: text that looks like a credential is in the checked-out files. The scanner cannot tell a live credential from an example, so this axis never says abnormal. Only the files of this commit are read, not the history.",
        Found = n => Plural(n, "place that looks like a credential", "places that look like credentials"),
        Title = rule => $"Text that looks like a credential is committed ({rule})",
        Problem = "The lines below match the scanner's pattern for a credential. This report does not show the values.",
        Why = "Whoever can read the repository can use a live credential in it, and removing it in a later commit leaves it in the history. Whether these are live, this checkup does not know: test data and documentation examples match as well.",
        Suggestion = "Look at each place. Revoke and replace a live credential first, then take it out of the files. Mark an example with `gitleaks:allow` on its line, or list it in `.gitleaksignore`, and later checkups leave it out.",
    };

    private static readonly AxisText SecretsKorean = new()
    {
        Name = "커밋된 비밀",
        Rule = "주의: 체크아웃한 파일에 자격 증명처럼 보이는 글자가 있다. 스캐너는 살아 있는 값과 예시를 가리지 못하므로 이 축은 «이상»을 내지 않는다. 이 커밋의 파일만 보고 이력은 보지 않는다.",
        Found = n => $"자격 증명처럼 보이는 곳 {n.ToString(CultureInfo.InvariantCulture)}군데",
        Title = rule => $"자격 증명처럼 보이는 글자가 커밋되어 있다({rule})",
        Problem = "아래 줄이 스캐너의 자격 증명 패턴에 맞는다. 값은 이 결과지에 싣지 않는다.",
        Why = "리포를 읽을 수 있는 사람은 거기 든 살아 있는 자격 증명을 쓸 수 있고, 나중 커밋에서 지워도 이력에 남는다. 이것이 살아 있는 값인지는 이 검진이 알지 못한다 — 시험용 값과 문서의 예시도 같은 패턴에 맞는다.",
        Suggestion = "한 곳씩 확인한다. 살아 있는 값이면 먼저 폐기하고 새로 발급한 뒤 파일에서 뺀다. 예시면 그 줄에 `gitleaks:allow`를 적거나 `.gitleaksignore`에 올린다 — 다음 검진부터 빠진다.",
    };
}
