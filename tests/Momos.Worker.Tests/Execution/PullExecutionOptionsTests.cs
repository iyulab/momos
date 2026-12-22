using Momos.Worker.Execution;

namespace Momos.Worker.Tests.Execution;

public class PullExecutionOptionsTests
{
    [Fact]
    public void TheDefaultHeartbeat_FitsThreeTimesInsideTheHostsDefaultReclaimTimeout()
    {
        // The Host default is duplicated here on purpose: the two processes cannot read each other's
        // settings, and this test is where drifting apart shows up.
        var hostReclaimDefault = TimeSpan.FromMinutes(20);
        Assert.True(new PullExecutionOptions().HeartbeatInterval * 3 < hostReclaimDefault);
    }
}
