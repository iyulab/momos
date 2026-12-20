using System.Runtime.InteropServices;

namespace Momos.Worker;

/// <summary>Keeps the keys the Worker holds in memory off the disk when it crashes.</summary>
internal static class ProcessMemory
{
    private const int SetDumpable = 4; // PR_SET_DUMPABLE

    /// <summary>
    /// Tells the kernel to make no core dump of this process, and to refuse its memory to other
    /// processes of the same account. A core-size limit does not do this: where <c>core_pattern</c>
    /// hands dumps to a program, the limit is not asked. Programs the Worker starts are not
    /// affected. Linux only; elsewhere nothing happens. Returns whether the process is now so.
    /// </summary>
    internal static bool KeepFromDumps() => OperatingSystem.IsLinux() && Prctl(SetDumpable, 0, 0, 0, 0) == 0;

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int Prctl(int option, nuint argument2, nuint argument3, nuint argument4, nuint argument5);
}
