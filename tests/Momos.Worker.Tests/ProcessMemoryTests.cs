using Momos.Worker;

namespace Momos.Worker.Tests;

public class ProcessMemoryTests
{
    [Fact]
    public void OnLinux_TheKernelAcceptsThatTheProcessIsNotDumped() =>
        Assert.Equal(OperatingSystem.IsLinux(), ProcessMemory.KeepFromDumps());
}
