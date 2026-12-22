using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Momos.Host.Security;

public sealed partial class WorkerAuthOptions
{
    public const string SectionName = "Momos:Host:WorkerAuth";

    /// <summary>
    /// The key of each Worker, by the Worker's name. A Worker sends its key as
    /// <c>Authorization: Bearer</c>; the name goes on every request it claims, and taking its entry out
    /// shuts out that Worker alone.
    /// </summary>
    public Dictionary<string, string> Keys { get; set; } = [];

    /// <summary>What is wrong with the configured keys; null when nothing is.</summary>
    internal string? Problem()
    {
        if (Keys.Count == 0)
        {
            return "Momos:Host:WorkerAuth:Keys가 비어 있습니다 — Worker마다 이름과 키를 Momos__Host__WorkerAuth__Keys__<이름> 환경 변수로 주입하세요(README.md '설정' 참고).";
        }

        if (Keys.Keys.FirstOrDefault(name => !WorkerName().IsMatch(name)) is { } badName)
        {
            return $"{SectionName}:Keys has a Worker named '{badName}' — a name is 1 to 64 letters, digits, dots, hyphens and underscores.";
        }

        if (Keys.FirstOrDefault(k => string.IsNullOrWhiteSpace(k.Value)) is { Key: { } empty })
        {
            return $"{SectionName}:Keys:{empty} is empty.";
        }

        return Keys.Values.Distinct(StringComparer.Ordinal).Count() == Keys.Count
            ? null
            : $"{SectionName}:Keys has the same key for two Workers — nobody could tell them apart.";
    }

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z")]
    private static partial Regex WorkerName();
}

internal sealed class WorkerAuthOptionsValidator : IValidateOptions<WorkerAuthOptions>
{
    public ValidateOptionsResult Validate(string? name, WorkerAuthOptions options) =>
        options.Problem() is { } problem ? ValidateOptionsResult.Fail(problem) : ValidateOptionsResult.Success;
}
