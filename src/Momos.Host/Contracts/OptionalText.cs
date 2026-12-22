namespace Momos.Host.Contracts;

public static class OptionalText
{
    /// <summary>An optional value that holds only whitespace is one that was left out; stored as sent, it would be taken for a real one later.</summary>
    public static string? TrimmedOrNull(this string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
