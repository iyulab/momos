using System.Text.RegularExpressions;

namespace Momos.Worker.Inspection;

/// <summary>What a tester names as the part of the project that stored a record.</summary>
public static partial class StoringCall
{
    /// <summary>Whether it is the test's own write: SQL, or the project's data context.</summary>
    public static bool WritesItself(string storedBy) => OwnWrite().IsMatch(storedBy);

    /// <summary>
    /// The part of it that stands in a test: "POST /orders (the intake endpoint)" is written there as a method call and
    /// "/orders". Compared whole, the usual way to name a request refused findings that showed the project storing it.
    /// </summary>
    public static string InTest(string storedBy) => Address().Match(Host().Replace(storedBy, string.Empty)) is { Success: true } address ? address.Value.TrimEnd('.', ';', ':') : storedBy.Trim();

    /// <summary>Whether <paramref name="output"/> shows the records named as stored: each of them, and two if a second one is the defect.
    /// On a screen two that are alike have no ids; then what tells them stands there twice.</summary>
    public static bool Shows(string output, IEnumerable<string> records, bool twice)
    {
        var text = Normalize(output);
        var named = records.Select(Normalize).Where(r => r.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return named.Count > 0 && named.TrueForAll(r => text.Contains(r, StringComparison.Ordinal))
            && (!twice || named.Count > 1 || text.IndexOf(named[0], StringComparison.Ordinal) != text.LastIndexOf(named[0], StringComparison.Ordinal));
    }

    private static string Normalize(string text) => Whitespace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    // A script may put the address together from the host and the rest.
    [GeneratedRegex(@"https?://[^\s/""'`]+(?=/)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Host();

    [GeneratedRegex(@"\bINSERT\s+INTO\b|SaveChanges|ExecuteSql|\.Add(?:Range)?(?:Async)?\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnWrite();

    [GeneratedRegex(@"(?<![^\s""'`(])/[^\s""'`(){},?]+", RegexOptions.CultureInvariant)]
    private static partial Regex Address();
}
