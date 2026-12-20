using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>
/// A tab's GPU use at one poll (#335), as a share of the busiest GPU engine (0.78 = 78 %). <paramref name="WholeWsl"/>: the figure
/// is all of WSL's GPU use (Windows), which the tab only gets because its processes hold the GPU device open; otherwise it is the
/// tab's own use from DRM fdinfo (Linux).
/// </summary>
public sealed record GpuReading(double Share, bool WholeWsl);

/// <summary>One DRM engine's counter of a DRM client (Linux fdinfo): busy nanoseconds, or busy cycles with their total.</summary>
public readonly record struct DrmEngine(long Busy, long? Total, int Capacity);

/// <summary>One DRM client (a GPU context a process opened), by <c>drm-pdev</c> and <c>drm-client-id</c>, with its engines.</summary>
public sealed record DrmClient(string Key, IReadOnlyDictionary<string, DrmEngine> Engines);

/// <summary>
/// What one process of a tab holds of the GPU: whether it has a GPU device open (or, on Windows, mapped a GPU library) and its
/// DRM clients. <paramref name="Unmeasured"/>: it holds a GPU device whose use cannot be read per process (WSL's /dev/dxg,
/// NVIDIA's /dev/nvidia*, a DRM node without engine counters). <paramref name="CheckedAt"/>: when its maps (Windows) or descriptor links
/// (Linux) were last read, on the scan's clock.
/// </summary>
public sealed record GpuProc(long StartTime, long Ticks, bool HoldsDevice, bool Unmeasured, IReadOnlyList<DrmClient> Drm, long CheckedAt = 0)
{
    internal IReadOnlyList<string> DrmFds { get; init; } = [];
}

/// <summary>Which GPU measure a poll uses (#335): DRM fdinfo per process on Linux, the WSL estimate on Windows.</summary>
public enum GpuMode { Drm, Wsl }

/// <summary>
/// The GPU part of one status poll (#335): per process of the running tabs what <see cref="TabGpu.Scan"/> read, the poll's clock
/// and, on Windows, WSL's share of the busiest GPU engine.
/// </summary>
public sealed class GpuSnapshot(GpuMode mode, IReadOnlyDictionary<int, GpuProc> processes, long uptime, double? wslShare = null)
{
    public GpuMode Mode { get; } = mode;
    public IReadOnlyDictionary<int, GpuProc> Processes { get; } = processes;
    /// <summary>The /proc scan's clock, in clock ticks after boot (ProcSnapshot.Uptime).</summary>
    public long Uptime { get; } = uptime;
    /// <summary>Windows: WSL's share of the busiest GPU engine (Windows' GPU Engine counters); null in <see cref="GpuMode.Drm"/>.</summary>
    public double? WslShare { get; } = wslShare;
}

/// <summary>
/// GPU use per tab (#335). Linux: a tab's processes' DRM clients (<c>/proc/&lt;pid&gt;/fdinfo</c> of their <c>/dev/dri</c> file
/// descriptors), busy time per engine between two polls. Windows + WSL: no per-process GPU use exists (see DETAILS), so a tab
/// counts as using the GPU when its processes hold the GPU open and WSL as a whole keeps the GPU busy; the figure is WSL's, not
/// the tab's own, and says so.
/// </summary>
public static class TabGpu
{
    /// <summary>Weight of a new reading in the smoothed GPU share, as for the CPU (<see cref="TabCpu.Smoothing"/>).</summary>
    public const double Smoothing = TabCpu.Smoothing;

    /// <summary>
    /// The smoothed share of the busiest GPU engine from which a tab counts as GPU-heavy, and below which it is left again: the
    /// CPU's Medium thresholds, so a GPU that is at least 40 % busy is "heavy" and a tab hovering near the line does not flicker.
    /// </summary>
    public const double Up = 0.40, Down = 0.25;

    /// <summary>
    /// Linux: maximum age of an idle process's descriptor list.
    /// Windows: how long a process found without the GPU keeps that verdict while it uses the CPU, in clock ticks (10 s, five polls),
    /// so a busy build's dozens of processes do not have their maps read at every poll; a new process is always read at once.
    /// </summary>
    public const long RecheckTicks = 10 * ProcSnapshot.TicksPerSecond;

    /// <summary>Whether a smoothed GPU share is heavy, given the current verdict (hysteresis like <see cref="TabCpu.LevelOf"/>).</summary>
    public static bool High(double share, bool current) => share >= Up || current && share >= Down;

    /// <summary>
    /// The tab's GPU reading at this poll; null when it cannot be known (no GPU measure on this system, the first poll of DRM, or
    /// the tab's processes hold a GPU device whose use cannot be read per process and no measured client). Windows: WSL's share
    /// when a process of the tab holds the GPU, 0 otherwise. Linux: the busiest engine's share summed over the tab's DRM clients,
    /// each client counted once even when several of its processes or descriptors share it.
    /// </summary>
    public static GpuReading? Measure(GpuSnapshot? previous, GpuSnapshot? current, ProcSnapshot procs, int rootPid)
    {
        if (current is null) return null;
        var tree = procs.Subtree(rootPid);
        if (current.Mode == GpuMode.Wsl)
        {
            if (current.WslShare is not { } whole) return null;
            var holds = whole >= Down && tree.Any(pid => current.Processes.TryGetValue(pid, out var p) && p.HoldsDevice);
            return new GpuReading(holds ? whole : 0, true);
        }
        var clients = new Dictionary<string, DrmClient>(StringComparer.Ordinal);
        var unmeasured = false;
        foreach (var pid in tree)
        {
            if (!current.Processes.TryGetValue(pid, out var p)) continue;
            unmeasured |= p.Unmeasured;
            foreach (var c in p.Drm) clients.TryAdd(c.Key, c);
        }
        if (clients.Count == 0) return unmeasured ? null : new GpuReading(0, false);
        if (previous is null || current.Uptime - previous.Uptime is var elapsed && elapsed <= 0) return null;
        var before = new Dictionary<string, DrmClient>(StringComparer.Ordinal);
        foreach (var p in previous.Processes.Values) foreach (var c in p.Drm) before.TryAdd(c.Key, c);
        var engines = new Dictionary<string, double>(StringComparer.Ordinal);
        var elapsedNs = elapsed * (1_000_000_000.0 / ProcSnapshot.TicksPerSecond);
        foreach (var c in clients.Values)
        {
            // A client opened since the previous poll has no baseline; it counts from the next poll.
            if (!before.TryGetValue(c.Key, out var old)) continue;
            foreach (var (name, e) in c.Engines)
            {
                if (!old.Engines.TryGetValue(name, out var o) || e.Busy < o.Busy) continue;
                double share;
                if (e.Total is { } total)
                {
                    if (o.Total is not { } oldTotal || total <= oldTotal) continue;
                    share = (e.Busy - o.Busy) / (double)(total - oldTotal);
                }
                else share = (e.Busy - o.Busy) / elapsedNs;
                engines[name] = engines.GetValueOrDefault(name) + share / Math.Max(1, e.Capacity);
            }
        }
        return new GpuReading(Math.Clamp(engines.Count == 0 ? 0 : engines.Values.Max(), 0, 1), false);
    }

    /// <summary>
    /// The GPU part of a status poll: on Windows WSL's GPU share from the Windows counters and, only while it is busy enough to make
    /// a tab heavy, which tab processes hold the GPU; on Linux every running tab process's DRM clients. Null: no GPU measure here.
    /// </summary>
    public static GpuSnapshot? ScanForPoll(string proc, ProcSnapshot procs, IEnumerable<int> roots, GpuSnapshot? previous)
    {
        if (OperatingSystem.IsWindows())
            return WslGpuCounter.Shared.Read() is { } whole ? Scan(proc, procs, roots, previous, GpuMode.Wsl, whole) : null;
        // Without a DRM device no process can have a DRM client: Linux in WSL (only /dev/dxg) or NVIDIA without its DRM module.
        return Directory.Exists("/dev/dri") ? Scan(proc, procs, roots, previous, GpuMode.Drm) : null;
    }

    /// <summary>
    /// Reads what the processes under <paramref name="roots"/> hold of the GPU. <see cref="GpuMode.Wsl"/> reads nothing while
    /// <paramref name="wslShare"/> is below <see cref="Down"/> (no tab can be heavy then); otherwise each process's
    /// <c>/proc/&lt;pid&gt;/maps</c>, since \\wsl.localhost cannot resolve the <c>fd</c> links, reusing the previous poll's verdict
    /// for a process that held the GPU, used no CPU since, or was read less than <see cref="RecheckTicks"/> ago.
    /// <see cref="GpuMode.Drm"/> reuses recent descriptor links while CPU ticks stay unchanged, but always reads DRM
    /// <c>fdinfo</c>: the GPU may still be busy while the process sleeps.
    /// </summary>
    public static GpuSnapshot Scan(string proc, ProcSnapshot procs, IEnumerable<int> roots, GpuSnapshot? previous, GpuMode mode, double? wslShare = null)
    {
        var found = new Dictionary<int, GpuProc>();
        if (mode == GpuMode.Wsl && wslShare is not >= Down) return new GpuSnapshot(mode, found, procs.Uptime, wslShare);
        var pids = roots.SelectMany(procs.Subtree).Distinct().ToList();
        var results = new GpuProc?[pids.Count];
        Parallel.For(0, pids.Count, new ParallelOptions { MaxDegreeOfParallelism = OperatingSystem.IsWindows() ? 8 : 1 }, i =>
        {
            var pid = pids[i];
            var entry = procs.Processes[pid];
            var dir = Path.Combine(proc, pid.ToString(CultureInfo.InvariantCulture));
            var old = previous?.Mode == mode ? previous.Processes.GetValueOrDefault(pid) : null;
            if (old?.StartTime != entry.StartTime) old = null;
            if (mode == GpuMode.Wsl)
            {
                if (old is not null
                    && (old.HoldsDevice || old.Ticks == entry.Ticks || procs.Uptime - old.CheckedAt < RecheckTicks))
                    results[i] = old with { Ticks = entry.Ticks };
                else if (ReadText(Path.Combine(dir, "maps")) is { } maps)
                    results[i] = new GpuProc(entry.StartTime, entry.Ticks, MapsHoldGpu(maps), false, [], procs.Uptime);
            }
            else
            {
                var devices = old is not null && old.Ticks == entry.Ticks && procs.Uptime - old.CheckedAt is >= 0 and < RecheckTicks
                    ? old : ReadFds(dir, entry, procs.Uptime);
                results[i] = devices is { DrmFds.Count: > 0 } ? ReadCounters(dir, pid, devices) : devices;
            }
        });
        for (var i = 0; i < pids.Count; i++) if (results[i] is { } r) found[pids[i]] = r;
        return new GpuSnapshot(mode, found, procs.Uptime, wslShare);
    }

    private static string? ReadText(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception) { return null; } // ended during the scan, or not ours to read
    }

    /// <summary>One process's GPU descriptors on Linux: one readlink per descriptor.</summary>
    private static GpuProc? ReadFds(string dir, ProcEntry entry, long uptime)
    {
        try
        {
            var holds = false;
            List<string>? fds = null;
            foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd")))
            {
                string? target;
                try { target = new FileInfo(fd).LinkTarget; }
                catch (Exception) { continue; }
                if (target is null || DeviceOf(target) is not { } device) continue;
                holds = true;
                if (device == GpuDevice.Drm) (fds ??= []).Add(Path.GetFileName(fd));
            }
            return new GpuProc(entry.StartTime, entry.Ticks, holds, holds, [], uptime) { DrmFds = fds ?? [] };
        }
        catch (Exception) { return null; }
    }

    private static GpuProc ReadCounters(string dir, int pid, GpuProc devices)
    {
        var drm = new List<DrmClient>(devices.DrmFds.Count);
        foreach (var fd in devices.DrmFds)
            if (ReadText(Path.Combine(dir, "fdinfo", fd)) is { } info && ParseFdinfo(info, $"{pid}/{fd}") is { } client)
                drm.Add(client);
        return devices with { Drm = drm, Unmeasured = drm.Count == 0 };
    }

    public enum GpuDevice { Drm, Unmeasured }

    /// <summary>The kind of GPU device a descriptor link points at: a DRM node, WSL's /dev/dxg or an NVIDIA node; null for anything else.</summary>
    public static GpuDevice? DeviceOf(string linkTarget) =>
        linkTarget.StartsWith("/dev/dri/", StringComparison.Ordinal) ? GpuDevice.Drm
        : linkTarget == "/dev/dxg" || linkTarget.StartsWith("/dev/nvidia", StringComparison.Ordinal) ? GpuDevice.Unmeasured
        : null;

    /// <summary>
    /// Whether a process's memory map shows it uses the GPU in WSL: the /dev/dxg device or WSL's GPU user-mode libraries
    /// (<c>libdxcore</c>, which D3D12, Mesa's d3d12/dozen and CUDA all load to reach /dev/dxg, and <c>libcuda</c>), or an NVIDIA node.
    /// </summary>
    public static bool MapsHoldGpu(string maps) =>
        maps.Contains("/dev/dxg", StringComparison.Ordinal) || maps.Contains("/libdxcore.so", StringComparison.Ordinal)
        || maps.Contains("/libcuda.so", StringComparison.Ordinal) || maps.Contains("/dev/nvidia", StringComparison.Ordinal);

    /// <summary>
    /// The DRM client in one fdinfo file (the kernel's drm-usage-stats): <c>drm-engine-&lt;e&gt;: &lt;n&gt; ns</c>, or
    /// <c>drm-cycles-&lt;e&gt;</c> with <c>drm-total-cycles-&lt;e&gt;</c>, and <c>drm-engine-capacity-&lt;e&gt;</c>; null when the
    /// file has no engine counters (not a DRM descriptor, or a driver that reports none).
    /// </summary>
    public static DrmClient? ParseFdinfo(string text, string fallbackKey)
    {
        string? pdev = null, id = null;
        var busy = new Dictionary<string, long>(StringComparer.Ordinal);
        var cycles = new Dictionary<string, long>(StringComparer.Ordinal);
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        var capacity = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            var number = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n);
            if (key == "drm-pdev") pdev = value;
            else if (key == "drm-client-id") id = value;
            else if (key.StartsWith("drm-engine-capacity-", StringComparison.Ordinal)) capacity[key[20..]] = (int)Math.Clamp(n, 1, 1024);
            else if (key.StartsWith("drm-engine-", StringComparison.Ordinal) && number is not null) busy[key[11..]] = n;
            else if (key.StartsWith("drm-total-cycles-", StringComparison.Ordinal)) totals[key[17..]] = n;
            else if (key.StartsWith("drm-cycles-", StringComparison.Ordinal)) cycles[key[11..]] = n;
        }
        var engines = new Dictionary<string, DrmEngine>(StringComparer.Ordinal);
        foreach (var (e, ns) in busy) engines[e] = new DrmEngine(ns, null, capacity.GetValueOrDefault(e, 1));
        foreach (var (e, c) in cycles)
            if (!engines.ContainsKey(e) && totals.TryGetValue(e, out var total)) engines[e] = new DrmEngine(c, total, capacity.GetValueOrDefault(e, 1));
        if (engines.Count == 0) return null;
        return new DrmClient(id is null ? fallbackKey : (pdev ?? "") + "/" + id, engines);
    }

    private static readonly Regex Instance = new(@"^pid_(\d+)_luid_(0x[0-9a-f]+_0x[0-9a-f]+)_phys_(\d+)_eng_(\d+)_engtype_",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The Windows processes that run WSL 2's virtual machine; its GPU work is attributed to one of them.</summary>
    public static readonly IReadOnlySet<string> WslProcesses = new HashSet<string>(["vmwp", "vmmem", "vmmemWSL"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// WSL's share of the busiest GPU engine from Windows' <c>\GPU Engine(*)\Utilization Percentage</c> samples (instance names
    /// <c>pid_&lt;pid&gt;_luid_&lt;luid&gt;_phys_&lt;n&gt;_eng_&lt;n&gt;_engtype_&lt;type&gt;</c>): the samples of WSL's VM process
    /// (<see cref="WslProcesses"/>) summed per engine, the busiest engine's sum, as Task Manager shows a GPU's load. Windows
    /// programs' own GPU use is left out. Only processes with a non-zero sample are named, so <paramref name="processName"/> runs rarely.
    /// </summary>
    public static double WslShareOf(IEnumerable<(string Instance, double Percent)> samples, Func<int, string?> processName)
    {
        var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<int, bool>();
        foreach (var (instance, percent) in samples)
        {
            if (!(percent > 0) || Instance.Match(instance) is not { Success: true } m
                || !int.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var pid)) continue;
            if (!names.TryGetValue(pid, out var wsl)) names[pid] = wsl = processName(pid) is { } name && WslProcesses.Contains(name);
            if (!wsl) continue;
            var engine = $"{m.Groups[2].Value}/{m.Groups[3].Value}/{m.Groups[4].Value}";
            engines[engine] = engines.GetValueOrDefault(engine) + percent;
        }
        return Math.Clamp(engines.Count == 0 ? 0 : engines.Values.Max() / 100, 0, 1);
    }
}

/// <summary>
/// Windows' GPU Engine utilization counters, read in BoosterAI's own process through PDH (#335): one query opened on first use,
/// one collection per status poll (about 1–2 ms), no process started. A rate counter needs two collections, so the first read is
/// unknown; any failure makes it unknown for good (never a guessed 0).
/// </summary>
public sealed class WslGpuCounter
{
    public static WslGpuCounter Shared { get; } = new();

    private readonly object _gate = new();
    private IntPtr _query, _counter;
    private bool _failed, _primed;
    private readonly Dictionary<int, string?> _names = [];
    private DateTime _namesAt;

    /// <summary>WSL's share of the busiest GPU engine since the previous read; null when unknown (not Windows, first read, failure).</summary>
    public double? Read()
    {
        if (!OperatingSystem.IsWindows()) return null;
        lock (_gate)
        {
            if (_failed) return null;
            try
            {
                if (_query == IntPtr.Zero)
                {
                    if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0
                        || PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _counter) != 0)
                    { _failed = true; return null; }
                }
                if (PdhCollectQueryData(_query) != 0) return null;
                if (!_primed) { _primed = true; return null; }
                if (Samples() is not { } samples) return null;
                // Process names are cached, and dropped once a minute so a reused PID is not taken for WSL's VM.
                if (DateTime.UtcNow - _namesAt > TimeSpan.FromMinutes(1)) { _names.Clear(); _namesAt = DateTime.UtcNow; }
                return TabGpu.WslShareOf(samples, NameOf);
            }
            catch (Exception) { _failed = true; return null; }
        }
    }

    private string? NameOf(int pid)
    {
        if (_names.TryGetValue(pid, out var name)) return name;
        try { using var p = Process.GetProcessById(pid); name = p.ProcessName; }
        catch (Exception) { name = null; }
        return _names[pid] = name;
    }

    private List<(string, double)>? Samples()
    {
        const uint format = 0x00000200 | 0x00008000; // PDH_FMT_DOUBLE | PDH_FMT_NOCAP100
        const int moreData = unchecked((int)0x800007D2);
        var size = 0;
        if (PdhGetFormattedCounterArrayW(_counter, format, ref size, out _, IntPtr.Zero) != moreData || size <= 0) return null;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (PdhGetFormattedCounterArrayW(_counter, format, ref size, out var count, buffer) != 0) return null;
            // PDH_FMT_COUNTERVALUE_ITEM_W: the name pointer, then PDH_FMT_COUNTERVALUE (CStatus, then the 8-byte-aligned double).
            var valueOffset = IntPtr.Size == 8 ? 16 : 8;
            var stride = valueOffset + 8;
            var result = new List<(string, double)>(count);
            for (var i = 0; i < count; i++)
            {
                var item = buffer + i * stride;
                var status = Marshal.ReadInt32(item + IntPtr.Size);
                if (status is not (0 or 1)) continue; // PDH_CSTATUS_VALID_DATA, PDH_CSTATUS_NEW_DATA
                if (Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) is { } name)
                    result.Add((name, BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + valueOffset))));
            }
            return result;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref int size, out int count, IntPtr buffer);
}
