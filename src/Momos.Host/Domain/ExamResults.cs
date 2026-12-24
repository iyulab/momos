namespace Momos.Host.Domain;

/// <summary>What an exam says about one axis. <see cref="NotExamined"/> always carries a reason and
/// never counts as a pass.</summary>
public enum ExamVerdict
{
    Normal,
    Watch,
    Abnormal,
    NotExamined,
}

public enum FollowUpSeverity
{
    Critical,
    Major,
    Minor,
    Trivial,
}

/// <summary><see cref="Reproduced"/>: shown by running the target. <see cref="Observed"/>: read from
/// its files or from a tool's output.</summary>
public enum FollowUpGrade
{
    Reproduced,
    Observed,
}

/// <summary>The axes an exam program judges. A result for an axis that is not listed is refused, and the
/// report has text for every one that is.</summary>
public static class ExamAxis
{
    /// <summary>Files too large for a git repository to carry well.</summary>
    public const string LargeFiles = "repository.large-files";

    /// <summary>Text in the checked-out files that looks like a credential.</summary>
    public const string Secrets = "repository.secrets";

    /// <summary>Packages with a known vulnerability, those brought in by others included.</summary>
    public const string Vulnerable = "dependencies.vulnerable";

    /// <summary>Packages their authors have deprecated.</summary>
    public const string Deprecated = "dependencies.deprecated";

    /// <summary>What the compiler and the analyzers say.</summary>
    public const string Build = "build";

    /// <summary>What the repository's own tests say when they run in the sandbox.</summary>
    public const string Tests = "tests";

    /// <summary>What the security rules of the SDK's analyzers say of the code.</summary>
    public const string Security = "security.code";

    public static IReadOnlyList<string> Of(string program) =>
        program == ExamProgram.StaticQuality ? [Build, Tests, Security, Vulnerable, Deprecated, Secrets, LargeFiles] : [];
}

/// <summary>A command a verdict rests on, and as much of its answer as shows why.</summary>
public sealed record ExamEvidence(string Command, string Excerpt);

/// <summary>Something an exam measured without judging it.</summary>
public sealed record ExamMeasurement(string Name, string Value);

/// <summary>Where a follow-up applies, relative to the repository root. <see cref="Note"/> is what the
/// tool says of this place only, such as a file's size.</summary>
public sealed record FollowUpLocation(string Path, int? StartLine = null, int? EndLine = null, string? Note = null);

public sealed class ExamResult
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid ExamRunId { get; init; }
    public required string AxisKey { get; init; }
    public required ExamVerdict Verdict { get; init; }

    /// <summary>How many things the verdict is about; zero when it is normal or the axis was not examined.</summary>
    public required int Count { get; init; }

    /// <summary>Why the axis was not examined, or, beside something that was found, why there may be more.</summary>
    public string? Reason { get; init; }

    public List<ExamEvidence> Evidence { get; init; } = [];
}

/// <summary>One thing to look at again. The same cause in many places is one follow-up with many
/// locations.</summary>
public sealed class FollowUp
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid ExamRunId { get; init; }

    /// <summary>The same for the same cause in every checkup of a project: it is made of the program,
    /// the axis and the rule, not of where the code is or how the finding is worded.</summary>
    public required string Key { get; init; }

    public required string AxisKey { get; init; }
    public required string RuleId { get; init; }
    public required FollowUpSeverity Severity { get; init; }
    public required FollowUpGrade Grade { get; init; }

    /// <summary>The tool's own words about the rule, untranslated.</summary>
    public string? Statement { get; init; }

    public List<FollowUpLocation> Locations { get; init; } = [];

    /// <summary>How many places there are; <see cref="Locations"/> may hold only the first of them.</summary>
    public required int LocationCount { get; init; }

    public static string KeyOf(string program, string axisKey, string ruleId) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"v1|{program}|{axisKey}|{ruleId}")))[..12];
}
