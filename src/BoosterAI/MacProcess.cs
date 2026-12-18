using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>
/// A process's identity on macOS (#635), where there is no /proc: libproc's <c>proc_pidinfo(PROC_PIDTBSDINFO)</c> gives the
/// start time in epoch seconds, the value tab-lib.sh's <c>bs_pstat</c> (<see cref="Launcher.ProcShell"/>) records from
/// <c>ps -o lstart=</c> in the tab log's starttime and the tab-control scripts compare. <see cref="TabSession.Liveness"/> uses it.
/// </summary>
internal static partial class MacProcess
{
    /// <summary>PROC_PIDTBSDINFO and the size of struct proc_bsdinfo (sys/proc_info.h).</summary>
    internal const int BsdInfo = 3, BsdInfoSize = 136;

    /// <summary>Offsets in struct proc_bsdinfo: pbi_status, then pbi_start_tvsec after the names and counters.</summary>
    internal const int StatusOffset = 4, StartOffset = 120;

    /// <summary>pbi_status of a zombie (SZOMB), which counts as gone, as /proc's Z does.</summary>
    internal const uint Zombie = 5;

    /// <summary>
    /// proc_pidinfo lives in libSystem: modern macOS has no libproc.dylib file on disk (only in the dyld shared cache, under
    /// libSystem's umbrella), so loading "libproc" fails and every start time read as gone (#635, macOS CI).
    /// </summary>
    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "proc_pidinfo")]
    private static partial int ProcPidInfo(int pid, int flavor, ulong arg, Span<byte> buffer, int size);

    /// <summary>The start time (epoch seconds) of a live process, or null when there is none or it is a zombie.</summary>
    internal static long? StartTime(int pid)
    {
        if (!OperatingSystem.IsMacOS() || pid <= 0) return null;
        Span<byte> info = stackalloc byte[BsdInfoSize];
        try { return ParseStartTime(info[..Math.Max(0, ProcPidInfo(pid, BsdInfo, 0, info, BsdInfoSize))]); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    /// <summary>The start time from a filled proc_bsdinfo (little-endian), or null when it is short or a zombie's.</summary>
    internal static long? ParseStartTime(ReadOnlySpan<byte> info)
    {
        if (info.Length < BsdInfoSize) return null;
        if (BinaryPrimitives.ReadUInt32LittleEndian(info[StatusOffset..]) == Zombie) return null;
        return (long)BinaryPrimitives.ReadUInt64LittleEndian(info[StartOffset..]);
    }
}
