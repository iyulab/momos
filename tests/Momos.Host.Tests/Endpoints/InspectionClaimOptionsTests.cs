using Momos.Host.Endpoints;

namespace Momos.Host.Tests.Endpoints;

public class InspectionClaimOptionsTests
{
    [Fact]
    public void TheDefaultReclaimTimeout_IsTwentyMinutes()
    {
        // Duplicated in the Worker's PullExecutionOptionsTests on purpose: the two processes cannot read
        // each other's settings, and these two tests are where the defaults drifting apart shows up.
        Assert.Equal(TimeSpan.FromMinutes(20), new InspectionClaimOptions().ReclaimTimeout);
    }
}
