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
        ("en", ExamAxis.Vulnerable) => VulnerableEnglish,
        ("ko", ExamAxis.Vulnerable) => VulnerableKorean,
        ("en", ExamAxis.Deprecated) => DeprecatedEnglish,
        ("ko", ExamAxis.Deprecated) => DeprecatedKorean,
        ("en", ExamAxis.Build) => BuildEnglish,
        ("ko", ExamAxis.Build) => BuildKorean,
        ("en", ExamAxis.Tests) => TestsEnglish,
        ("ko", ExamAxis.Tests) => TestsKorean,
        ("en", ExamAxis.Security) => SecurityEnglish,
        ("ko", ExamAxis.Security) => SecurityKorean,
        _ => throw new ArgumentOutOfRangeException(nameof(axisKey), $"{language}/{axisKey}", "No report text for this axis."),
    };

    private static string Plural(int n, string one, string many) => $"{n.ToString(CultureInfo.InvariantCulture)} {(n == 1 ? one : many)}";

    private static readonly AxisText SecurityEnglish = new()
    {
        Name = "Security rules",
        Rule = "Watch: a security rule of the .NET analyzers reports a place outside the test projects. This axis never says abnormal: the rules follow a value through the code and do not know what it can hold. They read C# and Visual Basic, and miss what they do not know, so normal does not mean safe.",
        Found = n => Plural(n, "place a security rule reports", "places a security rule reports"),
        Title = rule => $"A security rule reports {rule}",
        Problem = "The .NET analyzers, run with all their security rules on, report this rule at the places below.",
        Why = "The rule names a pattern that is a weakness when the value comes from outside. Whether it does here, this checkup does not know.",
        Suggestion = "Follow the value at each place. If someone else can choose it, pass it as a parameter, check it or use the safe call the rule names. If not, suppress the rule there with the reason, and the next checkup leaves it out.",
    };

    private static readonly AxisText SecurityKorean = new()
    {
        Name = "보안 규칙",
        Rule = "주의: .NET 분석기의 보안 규칙이 시험 프로젝트 밖의 자리를 지적한다. 규칙은 값이 코드를 따라 흐르는 길만 보고 그 값에 무엇이 들 수 있는지는 모르므로 이 축은 «이상»을 내지 않는다. C#과 Visual Basic만 읽고, 규칙이 모르는 꼴은 놓친다 — 정상이 안전하다는 뜻은 아니다.",
        Found = n => $"보안 규칙이 지적한 곳 {n.ToString(CultureInfo.InvariantCulture)}군데",
        Title = rule => $"보안 규칙 {rule}에 걸리는 곳이 있다",
        Problem = "보안 규칙을 모두 켠 .NET 분석기가 아래 자리에서 이 규칙을 지적한다.",
        Why = "규칙은 값이 밖에서 올 때 약점이 되는 꼴을 가리킨다. 여기서 그런지는 이 검진이 알지 못한다.",
        Suggestion = "한 곳씩 값이 어디서 오는지 따라간다. 남이 정할 수 있는 값이면 매개변수로 넘기거나 검사하거나 규칙이 권하는 안전한 호출로 바꾼다. 아니면 까닭을 적어 그 자리에서만 규칙을 끈다 — 다음 검진부터 빠진다.",
    };

    private static readonly AxisText TestsEnglish = new()
    {
        Name = "Tests",
        Rule = "Watch: a test fails in the sandbox. This axis never says abnormal and has no follow-ups: a test that needs a database or another service the sandbox does not have fails as well, and this checkup cannot tell the two apart. A repository without tests is not examined.",
        Found = n => Plural(n, "test that fails here", "tests that fail here"),
        Title = rule => $"A test fails ({rule})",
        Problem = "The repository's own tests were run in the sandbox, and some of them failed.",
        Why = "A failing test is either a defect or a test that asks for something the sandbox does not have.",
        Suggestion = "Compare the failed tests with the project's own test run at this commit.",
    };

    private static readonly AxisText TestsKorean = new()
    {
        Name = "시험",
        Rule = "주의: 샌드박스에서 실패하는 시험이 있다. 이 축은 «이상»도 재검 권고도 내지 않는다 — DB처럼 샌드박스에 없는 것이 필요한 시험도 실패하고, 이 검진은 그 둘을 가리지 못한다. 시험이 없는 리포는 미시행이다.",
        Found = n => $"여기서 실패하는 시험 {n.ToString(CultureInfo.InvariantCulture)}건",
        Title = rule => $"시험이 실패한다({rule})",
        Problem = "리포 자신의 시험을 샌드박스에서 돌렸고 일부가 실패했다.",
        Why = "실패한 시험은 결함이거나, 샌드박스에 없는 것을 필요로 하는 시험이다.",
        Suggestion = "이 커밋에서 프로젝트가 스스로 돌린 시험 결과와 견준다.",
    };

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

    private static readonly AxisText VulnerableEnglish = new()
    {
        Name = "Known vulnerabilities",
        Rule = "Watch: a package with a known vulnerability of low or moderate severity. Abnormal: of high or critical severity. The severity is the advisory's own. Packages brought in by other packages count.",
        Found = n => Plural(n, "vulnerable package", "vulnerable packages"),
        Title = rule => $"{rule} has a known vulnerability",
        Problem = "The version of this package that the projects below resolve to is one a published advisory names.",
        Why = "The advisory is public, so whoever wants to use the weakness can read how. Whether this code reaches the weak part, this checkup does not know.",
        Suggestion = "Move to a version the advisory calls fixed. Where the package is marked transitive, update the package that brings it in, or reference a fixed version directly.",
    };

    private static readonly AxisText VulnerableKorean = new()
    {
        Name = "알려진 취약점",
        Rule = "주의: 낮음 · 보통 등급의 취약점이 알려진 패키지가 있다. 이상: 높음 · 심각 등급이 있다. 등급은 권고 자신의 것이다. 다른 패키지가 끌어온 패키지도 센다.",
        Found = n => $"취약점이 알려진 패키지 {n.ToString(CultureInfo.InvariantCulture)}개",
        Title = rule => $"{rule} 패키지에 알려진 취약점이 있다",
        Problem = "아래 프로젝트가 쓰는 이 패키지의 판은 공개된 보안 권고에 올라 있다.",
        Why = "권고는 공개되어 있어 약점을 쓰려는 사람도 방법을 읽을 수 있다. 이 코드가 약한 부분에 닿는지는 이 검진이 알지 못한다.",
        Suggestion = "권고가 고쳐졌다고 적은 판으로 올린다. transitive로 표시된 곳은 그것을 끌어온 패키지를 올리거나, 고쳐진 판을 직접 참조한다.",
    };

    private static readonly AxisText DeprecatedEnglish = new()
    {
        Name = "Deprecated packages",
        Rule = "Watch: a package its authors have marked as deprecated is referenced directly. This axis never says abnormal: the package still works.",
        Found = n => Plural(n, "deprecated package", "deprecated packages"),
        Title = rule => $"{rule} is deprecated",
        Problem = "The projects below reference this package, which its authors have marked as deprecated.",
        Why = "A deprecated package gets no more fixes, so the next defect or vulnerability in it stays.",
        Suggestion = "Move to the alternative the authors name, if there is one, or to a package that is maintained.",
    };

    private static readonly AxisText DeprecatedKorean = new()
    {
        Name = "폐기된 패키지",
        Rule = "주의: 만든 쪽이 폐기했다고 표시한 패키지를 직접 참조한다. 패키지는 아직 작동하므로 이 축은 «이상»을 내지 않는다.",
        Found = n => $"폐기된 패키지 {n.ToString(CultureInfo.InvariantCulture)}개",
        Title = rule => $"{rule} 패키지가 폐기되었다",
        Problem = "아래 프로젝트가 만든 쪽이 폐기했다고 표시한 이 패키지를 참조한다.",
        Why = "폐기된 패키지는 더 고쳐지지 않는다. 다음에 나올 결함이나 취약점이 그대로 남는다.",
        Suggestion = "만든 쪽이 적어 둔 대안이 있으면 그것으로, 없으면 관리되는 다른 패키지로 옮긴다.",
    };

    private static readonly AxisText BuildEnglish = new()
    {
        Name = "Build",
        Rule = "Watch: the build succeeds with warnings. Abnormal: the compiler or an analyzer reports an error. A build that fails for any other reason, such as packages the sandbox cannot restore, is not examined.",
        Found = n => Plural(n, "place the build complains about", "places the build complains about"),
        Title = rule => $"The build reports {rule}",
        Problem = "The compiler or an analyzer reports this rule at the places below.",
        Why = "An error means that the commit does not build as it is. A warning is what the compiler takes for a likely mistake, and one that stays hides the new ones among it.",
        Suggestion = "Fix each place. Where the rule does not apply, suppress it there with the reason, so that the build is quiet again.",
    };

    private static readonly AxisText BuildKorean = new()
    {
        Name = "빌드",
        Rule = "주의: 빌드는 되지만 경고가 있다. 이상: 컴파일러나 분석기가 오류를 낸다. 샌드박스가 패키지를 복원하지 못한 것처럼 다른 까닭으로 실패한 빌드는 미시행이다.",
        Found = n => $"빌드가 지적한 곳 {n.ToString(CultureInfo.InvariantCulture)}군데",
        Title = rule => $"빌드가 {rule} 규칙을 지적한다",
        Problem = "컴파일러나 분석기가 아래 자리에서 이 규칙을 지적한다.",
        Why = "오류는 이 커밋이 그대로는 빌드되지 않는다는 뜻이다. 경고는 컴파일러가 실수로 보는 곳이고, 남겨 둔 경고는 새로 생긴 경고를 가린다.",
        Suggestion = "한 곳씩 고친다. 규칙이 맞지 않는 곳은 까닭을 적어 그 자리에서만 끈다 — 빌드가 다시 조용해진다.",
    };
}
