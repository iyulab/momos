using System.Text.RegularExpressions;

namespace Momos.Worker.Analysis.Synthesis;

/// <summary>Finds what is not Korean in a Korean manual: Chinese and Japanese characters in the middle of a
/// sentence, and text written in English altogether. Language models slip into both, and being told not to
/// does not stop it.</summary>
internal static partial class ForeignScript
{
    /// <summary>The runs of such characters outside quotation marks and code, which repeat what the
    /// repository says.</summary>
    public static IReadOnlyList<string> In(string language, params string[] texts) =>
        language != "ko" ? [] : [.. texts.SelectMany(t => HanOrKana().Matches(Quoted().Replace(t, " "))).Select(m => m.Value).Distinct(StringComparer.Ordinal).Take(5)];

    /// <summary>Whether one of the texts is English prose. A name — of a type, a product, a command — is not.</summary>
    public static bool IsEnglish(string language, params string[] texts) =>
        language == "ko" && texts.Select(t => Quoted().Replace(t, " ")).Any(t => !Hangul().IsMatch(t) && EnglishWord().Count(t) > 1);

    [GeneratedRegex("[\\uAC00-\\uD7A3]", RegexOptions.CultureInvariant)]
    private static partial Regex Hangul();

    // Not part of a path, a dotted name or an identifier in camel case.
    [GeneratedRegex(@"(?<![\w./\\-])[A-Za-z][a-z]+(?![\w/\\]|\.\w)", RegexOptions.CultureInvariant)]
    private static partial Regex EnglishWord();

    [GeneratedRegex("[\\u3040-\\u30FF\\u3400-\\u4DBF\\u4E00-\\u9FFF\\uF900-\\uFAFF]+", RegexOptions.CultureInvariant)]
    private static partial Regex HanOrKana();

    [GeneratedRegex("`[^`]*`|\"[^\"]*\"|'[^']*'|«[^»]*»|“[^”]*”|‘[^’]*’|「[^」]*」", RegexOptions.CultureInvariant)]
    private static partial Regex Quoted();
}
