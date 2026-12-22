using System.Security.Claims;
using Momos.Host.Domain;

namespace Momos.Host.Endpoints;

/// <summary>Whether the Worker that reports on a request still holds it.</summary>
internal static class WorkerClaims
{
    public static string WorkerName(this ClaimsPrincipal caller) => caller.FindFirstValue(ClaimTypes.NameIdentifier)!;

    /// <summary>
    /// Null when <paramref name="caller"/> holds <paramref name="request"/> by its claim number <paramref name="claim"/>,
    /// else the refusal. The number is needed next to the name: a Worker can lose a request and claim it again.
    /// </summary>
    public static IResult? RefuseUnlessHeldBy(this InspectionRequest request, ClaimsPrincipal caller, int claim) =>
        request.ClaimCount == claim && request.ClaimedBy == caller.WorkerName() ? null : Lost();

    public static IResult Lost() => Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "Claim lost.",
        detail: "The request was handed out again after this claim stopped being renewed.");
}
