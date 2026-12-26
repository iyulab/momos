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

    // A script may put the address together from the host and the rest.
    [GeneratedRegex(@"https?://[^\s/""'`]+(?=/)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Host();

    [GeneratedRegex(@"\bINSERT\s+INTO\b|SaveChanges|ExecuteSql|\.Add(?:Range)?(?:Async)?\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnWrite();

    [GeneratedRegex(@"(?<![^\s""'`(])/[^\s""'`(){},?]+", RegexOptions.CultureInvariant)]
    private static partial Regex Address();
}
