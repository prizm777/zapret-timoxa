using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Zapret2UI.Services.Platform;

/// <summary>
/// The memory figure Task Manager shows for a process: its <b>private working set</b> — the RAM that is
/// the process's alone.
///
/// <para>The RAM widget used <see cref="Process.WorkingSet64"/>, which also counts shared pages. For this
/// app that is mostly the exe itself: the single-file bundle is uncompressed (see the csproj), so its
/// assemblies are mapped from the file and every page touched is in the working set — measured
/// (2026-12-13) ~166 MB working set against ~52 MB private with the window open. Those pages belong to
/// the file and Windows can drop them at any time; the widget showed «≈200 MB» while Task Manager
/// showed a third of that.</para>
///
/// <para>Also cheaper: <c>Process.WorkingSet64</c> after <c>Refresh()</c> snapshots EVERY process on the
/// machine (NtQuerySystemInformation) and allocates for each, once a second while the window is open;
/// <c>GetProcessMemoryInfo</c> asks about one handle and allocates nothing.</para>
/// </summary>
internal static class ProcessMemory
{
    /// <summary>Private working set of the process behind <paramref name="handle"/>, in bytes, or 0 if
    /// the query fails. Falls back to the whole working set on Windows older than 10 1809, which do not
    /// report the private part.</summary>
    public static long PrivateWorkingSet(IntPtr handle)
    {
        var c = new Counters { cb = (uint)Marshal.SizeOf<Counters>() };
        if (K32GetProcessMemoryInfo(handle, ref c, c.cb))
            return (long)(c.PrivateWorkingSetSize != 0 ? c.PrivateWorkingSetSize : c.WorkingSetSize);
        return 0;
    }

    /// <summary>This process.</summary>
    public static long Self() => PrivateWorkingSet(GetCurrentProcess());

    // PROCESS_MEMORY_COUNTERS_EX2
    [StructLayout(LayoutKind.Sequential)]
    private struct Counters
    {
        public uint cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
        public nuint PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32GetProcessMemoryInfo(IntPtr process, ref Counters counters, uint cb);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}
