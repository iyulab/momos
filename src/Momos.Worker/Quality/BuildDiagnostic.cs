using System.Globalization;
using System.Text.RegularExpressions;

namespace Momos.Worker.Quality;

/// <summary>One line of a build's output that names an error or a warning. The text is read rather than a SARIF
/// log: the log's path is shared by every target framework of a project, and the F# compiler writes none.</summary>
internal sealed partial record BuildDiagnostic(string Path, int? Line, bool IsError, string Rule, string Message, string Project)
{
    // "<file>(<line>,<column>): warning CS0169: <message> [<project>::TargetFramework=net10.0]"; without a place
    // when it is about a whole project, and without a project when it is about the build itself.
    [GeneratedRegex(@"^\s*(?<path>.+?)(?:\((?<line>\d+)(?:,\d+)*\))?\s*: (?<level>error|warning) (?<rule>[A-Za-z]+[0-9]+): (?<message>.*?)(?: \[(?<project>[^\[\]]+?)(?:::[^\]]*)?\])?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Format();

    /// <summary>The distinct diagnostics: a build prints each twice, and once more per target framework.</summary>
    public static IReadOnlyList<BuildDiagnostic> Parse(string? output) =>
        [.. (output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => Format().Match(line)).Where(m => m.Success).Select(Read).Distinct()];

    /// <summary>Whether it is the compiler or an analyzer that speaks, and not the build around them, which
    /// also fails for reasons that lie outside the repository.</summary>
    public bool IsAboutCode => !Rule.StartsWith("MSB", StringComparison.Ordinal) && !Rule.StartsWith("NETSDK", StringComparison.Ordinal) && !Rule.StartsWith("NU", StringComparison.Ordinal);

    private static BuildDiagnostic Read(Match m)
    {
        var path = m.Groups["path"].Value;
        return new BuildDiagnostic(
            path,
            int.TryParse(m.Groups["line"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var line) && line > 0 ? line : null,
            m.Groups["level"].Value == "error",
            m.Groups["rule"].Value,
            m.Groups["message"].Value,
            m.Groups["project"].Success ? m.Groups["project"].Value : path);
    }
}
