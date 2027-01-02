using System.Text.RegularExpressions;

namespace Momos.Worker.Inspection;

/// <summary>
/// Tells whether two suspicions may be about the same defect, by the words of their titles. Two areas often
/// meet at the same code, and each then writes it down in words of its own. It is only good enough to ask whoever
/// wrote the second one: of the pairs it points at, some are two defects of one screen.
/// </summary>
public static partial class TitleOverlap
{
    private const int MinShared = 4;
    private const double MinShare = 0.45;

    private static readonly HashSet<string> Empty =
    [
        "a", "an", "the", "and", "or", "of", "to", "in", "on", "at", "by", "for", "from", "with", "without", "into", "is", "are", "was", "be", "been",
        "not", "no", "nothing", "when", "while", "that", "this", "it", "its", "they", "their", "them", "than", "then", "same", "two", "stored", "enforces",
        "can", "may", "does", "do", "has", "have", "shows", "show", "only", "after", "before", "any", "all", "as", "but", "so", "if", "user", "users",
    ];

    public static bool IsClose(string one, string other)
    {
        var (a, b) = (Words(one), Words(other));
        var fewer = Math.Min(a.Count, b.Count);
        var shared = a.Count(b.Contains);

        // A title as short as «Record allows duplicate (A, B)» has few words to share, and shares all of them.
        return shared >= MinShared ? shared >= MinShare * fewer : shared == MinShared - 1 && shared == fewer;
    }

    private static HashSet<string> Words(string title) =>
        [.. Word().Matches(title.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length > 1 && !Empty.Contains(w))
            .Select(w => w.Length > 4 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal) ? w[..^1] : w)];

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();
}
