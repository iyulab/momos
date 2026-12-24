using System.Globalization;
using System.Text.RegularExpressions;

namespace Momos.Worker.Quality;

/// <summary>
/// What <c>dotnet test</c> says of the tests it ran, read from its text: VSTest ends with a line for each
/// assembly, Microsoft.Testing.Platform with one summary. The exit code says little: it is not zero as well when
/// every test passed and something around them went wrong.
/// </summary>
internal sealed partial record TestReport(int Failed, int Passed, int Skipped, IReadOnlyList<string> FailedTests, bool Aborted)
{
    /// <summary>The lines <see cref="Parse"/> looks at, for grep.</summary>
    public const string Lines =
        @"^(Passed|Failed|Skipped)! +- Failed: |^ +Failed .+ \[[^]]+\] *$|^failed .+ \([^)]+\) *$|^Test run summary: |^ +(failed|succeeded|skipped): +[0-9]+ *$|[Tt]est [Rr]un ([Ww]as )?[Aa]borted";

    public int Total => Failed + Passed + Skipped;

    public static TestReport Parse(string? output)
    {
        int failed = 0, passed = 0, skipped = 0;
        var names = new List<string>();
        var aborted = false;
        var inSummary = false;
        foreach (var line in (output ?? "").Split('\n').Select(l => l.TrimEnd()))
        {
            if (AssemblyLine().Match(line) is { Success: true } assembly)
            {
                failed += Number(assembly.Groups["failed"]);
                passed += Number(assembly.Groups["passed"]);
                skipped += Number(assembly.Groups["skipped"]);
            }
            else if (line.StartsWith("Test run summary: ", StringComparison.Ordinal))
            {
                inSummary = true;
            }
            else if (inSummary && SummaryLine().Match(line) is { Success: true } summary)
            {
                var n = Number(summary.Groups["n"]);
                _ = summary.Groups["what"].Value switch
                {
                    "failed" => failed += n,
                    "succeeded" => passed += n,
                    _ => skipped += n,
                };
            }
            else if (FailedTest().Match(line) is { Success: true } test)
            {
                names.Add(test.Groups["name"].Value);
            }
            else
            {
                aborted |= line.Contains("aborted", StringComparison.OrdinalIgnoreCase);
            }
        }

        return new(failed, passed, skipped, names, aborted);
    }

    private static int Number(Group digits) => int.TryParse(digits.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

    [GeneratedRegex(@"^(?:Passed|Failed|Skipped)! +- Failed: +(?<failed>\d+), Passed: +(?<passed>\d+), Skipped: +(?<skipped>\d+),", RegexOptions.CultureInvariant)]
    private static partial Regex AssemblyLine();

    [GeneratedRegex(@"^ +(?<what>failed|succeeded|skipped): +(?<n>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SummaryLine();

    [GeneratedRegex(@"^(?: +Failed (?<name>.+) \[[^\]]+\]|failed (?<name>.+) \([^)]+\))$", RegexOptions.CultureInvariant)]
    private static partial Regex FailedTest();
}
