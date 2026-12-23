using System.Text.RegularExpressions;

namespace Momos.Worker.Analysis.Synthesis;

/// <summary>Finds Chinese and Japanese characters in Korean prose. Some language models slip into them in the
/// middle of a sentence, and being told not to does not stop it.</summary>
internal static partial class ForeignScript
{
    /// <summary>The runs of such characters outside quotation marks and code, which repeat what the
    /// repository says.</summary>
    public static IReadOnlyList<string> In(string language, params string[] texts) =>
        language != "ko" ? [] : [.. texts.SelectMany(t => HanOrKana().Matches(Quoted().Replace(t, " "))).Select(m => m.Value).Distinct(StringComparer.Ordinal).Take(5)];

    [GeneratedRegex("[\\u3040-\\u30FF\\u3400-\\u4DBF\\u4E00-\\u9FFF\\uF900-\\uFAFF]+", RegexOptions.CultureInvariant)]
    private static partial Regex HanOrKana();

    [GeneratedRegex("`[^`]*`|\"[^\"]*\"|'[^']*'|«[^»]*»|“[^”]*”|‘[^’]*’|「[^」]*」", RegexOptions.CultureInvariant)]
    private static partial Regex Quoted();
}
