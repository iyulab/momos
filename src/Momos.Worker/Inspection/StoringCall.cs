using System.Text.RegularExpressions;

namespace Momos.Worker.Inspection;

/// <summary>What a tester names as the part of the project that stored a record.</summary>
public static partial class StoringCall
{
    /// <summary>Whether it is the test's own write: SQL, or the project's data context.</summary>
    public static bool WritesItself(string storedBy) => OwnWrite().IsMatch(storedBy);

    /// <summary>Whether <paramref name="script"/> writes <paramref name="record"/> itself, through SQL or the project's data context, and
    /// sends no request that could have stored it.</summary>
    public static bool OnlyWritesItself(string script, string record) =>
        LastName().Match(record).Groups[1].Value is { Length: > 0 } name && !Request().IsMatch(script) && Regex.IsMatch(
            script, $@"\bINSERT\s+INTO\s+[^\s(]*?\b{name}\b|\b{name}(?:s|es)?\s*\.\s*Add(?:Range)?(?:Async)?\s*\(|\.Add(?:Range)?(?:Async)?\s*\(\s*new\s+{name}\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// The part of it that stands in a test: "POST /orders (the intake endpoint)" is written there as a method call and
    /// "/orders". Compared whole, the usual way to name a request refused findings that showed the project storing it.
    /// </summary>
    public static string InTest(string storedBy) => Address().Match(Host().Replace(storedBy, string.Empty)) is { Success: true } address ? address.Value.TrimEnd('.', ';', ':') : storedBy.Trim();

    /// <summary>Whether <paramref name="output"/> shows the records named as stored: each of them, and two if a second one is the defect.
    /// On a screen two that are alike have no ids; then what tells them stands there twice. A row is read cell by cell, with the
    /// browser's own marks between them, so words are looked for and not the row as somebody writes it down.</summary>
    public static bool Shows(string output, IEnumerable<string> records, bool twice)
    {
        var times = Word().Matches(output).CountBy(m => m.Value).ToDictionary();
        var named = records.Select(r => Word().Matches(r).Select(m => m.Value).ToList()).Where(r => r.Count > 0).DistinctBy(r => string.Join(' ', r)).ToList();
        var least = twice && named.Count == 1 ? 2 : 1;
        return named.Count > 0 && named.TrueForAll(r => r.TrueForAll(w => times.GetValueOrDefault(w) >= least));
    }

    [GeneratedRegex(@"-?\w+(?:[-.]\w+)*", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    // The table of "dbo.Order".
    [GeneratedRegex(@"(?:\w+\.)*(\w+)", RegexOptions.CultureInvariant)]
    private static partial Regex LastName();

    [GeneratedRegex(@"\b(?:Post|Put|Patch)(?:AsJson)?Async\b|\bSendAsync\b|HttpMethod\.|\bcurl\b|\bfetch\s*\(|\brequests\.", RegexOptions.CultureInvariant)]
    private static partial Regex Request();

    // A script may put the address together from the host and the rest.
    [GeneratedRegex(@"https?://[^\s/""'`]+(?=/)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Host();

    [GeneratedRegex(@"\bINSERT\s+INTO\b|SaveChanges|ExecuteSql|\.Add(?:Range)?(?:Async)?\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnWrite();

    [GeneratedRegex(@"(?<![^\s""'`(])/[^\s""'`(){},?]+", RegexOptions.CultureInvariant)]
    private static partial Regex Address();
}
