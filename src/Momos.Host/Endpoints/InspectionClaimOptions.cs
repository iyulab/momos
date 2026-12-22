namespace Momos.Host.Endpoints;

public sealed class InspectionClaimOptions
{
    public const string SectionName = "Momos:Host:InspectionClaim";

    /// <summary>
    /// How long a claimed (<see cref="Momos.Host.Domain.InspectionRequestStatus.Running"/>)
    /// inspection request is left alone before claim-next treats its worker as gone and
    /// reclaims it. A Worker renews its claim with the heartbeat route while it works (every five
    /// minutes by default), so this only has to outlast a few missed heartbeats, not the longest
    /// run; the default allows three. The Host cannot read the Worker's setting: a Worker with a
    /// longer <c>Momos:Worker:Pull:HeartbeatInterval</c>, or with heartbeats turned off, needs a
    /// longer timeout here. A request reclaimed too early can run twice, but the report/fail
    /// endpoints' Running-only guard stops the loser from corrupting the result, so the cost is
    /// wasted work, not a bad finding.
    /// </summary>
    public TimeSpan ReclaimTimeout { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>
    /// How many times one request may be handed to a Worker. A request whose Worker stops each
    /// time (an out-of-memory kill, a crash on that repository) is reclaimed after every
    /// <see cref="ReclaimTimeout"/>; without a limit it is reclaimed for ever and a checkup waiting
    /// on it never completes. Once a request has been claimed this many times and its latest
    /// claim has also gone stale, claim-next fails it with a reason, so the exam behind it ends
    /// as not run and the checkup still produces its report.
    /// </summary>
    public int MaxClaims { get; set; } = 3;
}
