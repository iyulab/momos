using Momos.Worker.Analysis.Synthesis;
using Momos.Worker.Execution;

namespace Momos.Worker.Quality;

internal static class Locations
{
    public const int Max = 20;

    /// <summary>The first places that can be shown: a path the Host takes, and one that does not itself look
    /// like a credential.</summary>
    public static IReadOnlyList<FollowUpLocationPayload> Shown(IEnumerable<FollowUpLocationPayload> all) =>
        [.. all.Where(l => CanShow(l.Path)).Take(Max)];

    private static bool CanShow(string path) =>
        path.Length is > 0 and <= 2000 && !path.StartsWith('/') && !path.Contains('\\') && !path.Any(char.IsControl)
        && !path.Split('/').Any(part => part is "" or "." or "..") && !SecretLikeText.Matches(path);
}
