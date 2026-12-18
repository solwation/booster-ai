using System.Collections.Concurrent;
using System.Globalization;

namespace BoosterAI;

/// <summary>One process from /proc/&lt;pid&gt;/stat: its parent, program name (comm, no arguments), own CPU time and start time.</summary>
/// <param name="Ticks">utime + stime in clock ticks: the process's own CPU time, without its waited-for children.</param>
/// <param name="StartTime">Clock ticks after boot when it started (field 22), which tells a reused PID apart.</param>
/// <param name="RssPages">Resident set size in pages (field 24, the same number as the second field of statm); 0 when the line has no such field.</param>
/// <param name="Nice">The priority of its first thread (field 19): 0 is normal, lower is ahead of others (#525).</param>
public readonly record struct ProcEntry(int PPid, string Name, long Ticks, long StartTime, long RssPages = 0, int Nice = 0);

/// <summary>The whole Linux system's processor time since boot (/proc/stat, #525), in clock ticks over all cores.</summary>
public readonly record struct MachineCpu(long Busy, long Total, int Cores);

/// <summary>How long processes have waited for a processor since boot (/proc/pressure/cpu, #536), in microseconds in which at least one waited, and when it was read.</summary>
public readonly record struct CpuWait(long Micros, TimeSpan At);

/// <summary>
/// All processes of the tabs' Linux at one moment (#215): one scan of /proc per status poll, shared by every tab, with
/// /proc/uptime as the scan's own clock. On Windows the scan reads <c>\\wsl.localhost\&lt;distro&gt;\proc</c>, as the Lost check does.
/// </summary>
public sealed class ProcSnapshot
{
    /// <summary>USER_HZ, the unit of /proc's CPU and start times; 100 on every Linux ABI WSL and desktops run.</summary>
    public const int TicksPerSecond = 100;
    /// <summary>The unit of the rss field; 4 KiB on x86-64 and on the arm64 kernels WSL and desktops ship.</summary>
    public const int PageSize = 4096;

    public IReadOnlyDictionary<int, ProcEntry> Processes { get; }
    /// <summary>When the scan began, in clock ticks after boot (/proc/uptime).</summary>
    public long Uptime { get; }

    /// <summary>The whole machine's processor time at the scan (#525); null when /proc/stat could not be read.</summary>
    public MachineCpu? Machine { get; }

    /// <summary>The waiting for a processor at the scan (#536); null where the kernel does not measure it.</summary>
    public CpuWait? Wait { get; }

    private Dictionary<int, List<int>>? _children;

    public ProcSnapshot(IReadOnlyDictionary<int, ProcEntry> processes, long uptime, MachineCpu? machine = null, CpuWait? wait = null)
    {
        Machine = machine;
        Wait = wait;
        Processes = processes;
        Uptime = uptime;
    }

    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Where the tabs' /proc is: the distribution's share on Windows, the local one on Linux.</summary>
    public static string Root(string wslDistro) => OperatingSystem.IsWindows() ? $@"\\wsl.localhost\{wslDistro}\proc" : "/proc";

    /// <summary>Fields of /proc/&lt;pid&gt;/stat; the program name sits in parentheses and may itself hold spaces and parentheses.</summary>
    public static ProcEntry? ParseStat(string stat)
    {
        var open = stat.IndexOf('(');
        var close = stat.LastIndexOf(')');
        if (open < 0 || close < open) return null;
        var f = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // f[0] is field 3 (state): ppid is field 4, utime/stime fields 14/15, starttime field 22.
        if (f.Length <= 19) return null;
        static long? L(string s) => long.TryParse(s, CultureInfo.InvariantCulture, out var v) ? v : null;
        if (!int.TryParse(f[1], CultureInfo.InvariantCulture, out var ppid) || L(f[11]) is not { } utime || L(f[12]) is not { } stime
            || L(f[19]) is not { } start) return null;
        // Field 24 (rss, pages) is f[21]: read from the same line, so memory costs no extra file read.
        var rss = f.Length > 21 && L(f[21]) is { } pages and >= 0 ? pages : 0;
        var nice = L(f[16]) is { } n and >= -20 and <= 19 ? (int)n : 0;
        return new ProcEntry(ppid, stat[(open + 1)..close], utime + stime, start, rss, nice);
    }

    /// <summary>/proc/stat's first line (all cores: busy is everything but idle and iowait) and its number of cpuN lines.</summary>
    public static MachineCpu? ParseMachine(string text)
    {
        long busy = 0, total = 0;
        var cores = 0;
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith("cpu", StringComparison.Ordinal)) break;
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f[0] != "cpu") { cores++; continue; }
            // user nice system idle iowait irq softirq steal; guest time is already part of user.
            for (var i = 1; i < Math.Min(f.Length, 9); i++)
            {
                if (!long.TryParse(f[i], CultureInfo.InvariantCulture, out var ticks)) return null;
                total += ticks;
                if (i is not (4 or 5)) busy += ticks;
            }
        }
        return cores > 0 && total > 0 ? new MachineCpu(busy, total, cores) : null;
    }

    /// <summary>The total of /proc/pressure/cpu's "some" line: "some avg10=0.00 avg60=0.01 avg300=0.98 total=47727841".</summary>
    public static long? ParseWait(string text)
    {
        var line = text.Split('\n').FirstOrDefault(l => l.StartsWith("some ", StringComparison.Ordinal));
        var total = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(f => f.StartsWith("total=", StringComparison.Ordinal));
        return total is not null && long.TryParse(total.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var micros) ? micros : null;
    }

    /// <summary>The first number of /proc/uptime (seconds since boot) in clock ticks.</summary>
    public static long? ParseUptime(string text)
    {
        var first = text.Split(' ', '\n').FirstOrDefault();
        return double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
            ? (long)Math.Round(seconds * TicksPerSecond) : null;
    }

    /// <summary>
    /// Reads every process under <paramref name="proc"/> once; null when /proc cannot be read at all. A process that ends
    /// during the scan is left out. Over \\wsl.localhost each read is a round trip, so there several run at once.
    /// </summary>
    public static ProcSnapshot? Read(string proc)
    {
        try
        {
            if (ParseUptime(File.ReadAllText(Path.Combine(proc, "uptime"))) is not { } uptime) return null;
            var pids = new List<int>();
            foreach (var dir in Directory.EnumerateDirectories(proc))
                if (Path.GetFileName(dir) is { Length: > 0 } name && name.All(char.IsAsciiDigit)
                    && int.TryParse(name, CultureInfo.InvariantCulture, out var pid)) pids.Add(pid);
            var found = new ConcurrentDictionary<int, ProcEntry>();
            Parallel.ForEach(pids, new ParallelOptions { MaxDegreeOfParallelism = OperatingSystem.IsWindows() ? 8 : 1 }, pid =>
            {
                try
                {
                    if (ParseStat(File.ReadAllText(Path.Combine(proc, pid.ToString(CultureInfo.InvariantCulture), "stat"))) is { } entry)
                        found[pid] = entry;
                }
                catch (Exception) { /* ended during the scan */ }
            });
            MachineCpu? machine = null;
            try { machine = ParseMachine(File.ReadAllText(Path.Combine(proc, "stat"))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* only the boost offer needs it */ }
            CpuWait? wait = null;
            try { if (ParseWait(File.ReadAllText(Path.Combine(proc, "pressure", "cpu"))) is { } micros) wait = new(micros, Clock.Elapsed); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a kernel without PSI */ }
            return new ProcSnapshot(found, uptime, machine, wait);
        }
        catch (Exception) { return null; }
    }

    /// <summary><paramref name="root"/> and all its live descendants (by parent PID); empty when it is not there.</summary>
    public IReadOnlyList<int> Subtree(int root)
    {
        if (!Processes.ContainsKey(root)) return [];
        if (_children is null)
        {
            var children = new Dictionary<int, List<int>>();
            foreach (var (pid, p) in Processes)
            {
                if (!children.TryGetValue(p.PPid, out var list)) children[p.PPid] = list = [];
                list.Add(pid);
            }
            _children = children;
        }
        var result = new List<int>();
        var stack = new Stack<int>([root]);
        var seen = new HashSet<int>();
        while (stack.Count > 0)
        {
            var pid = stack.Pop();
            if (!seen.Add(pid)) continue;
            result.Add(pid);
            if (_children.TryGetValue(pid, out var kids)) foreach (var kid in kids) stack.Push(kid);
        }
        return result;
    }
}

/// <summary>
/// How hard a working tab's processes work (#286), from the smoothed CPU share: Low (an agent's turn, a light helper),
/// Medium (about one busy core) and High (a parallel build or test run on several cores).
/// </summary>
public enum CpuLevel { Low, Medium, High }

/// <summary>
/// A tab's CPU use between two scans, as a share of one core (0.5 = half a core), its busiest process and (#322) the resident
/// memory of the tab's whole process tree at the later scan, in bytes, and (#335) its GPU reading (null: not measurable here).
/// </summary>
public sealed record CpuSample(double Share, string? Busiest, double BusiestShare, long MemoryBytes = 0, GpuReading? Gpu = null);

/// <summary>The resources a working tab loads heavily (#322, GPU #335); the working arc takes a colour per resource, a segment each when several.</summary>
[Flags]
public enum TabResources { None = 0, Cpu = 1, Memory = 2, Gpu = 4 }

/// <summary>
/// CPU activity per tab (#215): a tab whose process tree uses the CPU counts as working even when its agent's hooks or
/// its quiet output say idle, e.g. while the agent waits for a build or test run that prints nothing.
/// </summary>
public static class TabCpu
{
    /// <summary>
    /// Above this share of one core a reading counts as active. Idle tabs measured 0–6.5 % per 2 s reading (an idle codex
    /// up to 6.5 %, rarely one reading near 11 %; idle claude and agy and the tab's own helper loops 0–2 %); builds and test
    /// runs 30–300 %.
    /// </summary>
    public const double Threshold = 0.10;

    /// <summary>Consecutive readings above the threshold before a tab counts as working, and below it before it is idle again.</summary>
    public const int Readings = 2;

    /// <summary>
    /// The CPU the tab's shell <paramref name="rootPid"/> and all its descendants used between the two scans (null: no
    /// earlier scan, or the shell is gone or is another process now). Counted is each live process's own CPU time:
    /// the growth since the earlier scan, or all of it for a process started since then. A process that started and
    /// ended between two scans is not seen; its parent's children time is not counted, because that also grows with the
    /// tab's own short helper commands (stty, sleep) and would count again what the scans already saw.
    /// </summary>
    public static CpuSample? Measure(ProcSnapshot? previous, ProcSnapshot current, int rootPid, long? rootStartTime)
    {
        if (previous is null || current.Uptime - previous.Uptime is var elapsed && elapsed <= 0) return null;
        if (!current.Processes.TryGetValue(rootPid, out var root) || rootStartTime is { } start && root.StartTime != start) return null;
        long total = 0, best = -1, pages = 0;
        string? busiest = null;
        foreach (var pid in current.Subtree(rootPid))
        {
            var p = current.Processes[pid];
            pages += p.RssPages;
            var delta = previous.Processes.TryGetValue(pid, out var before) && before.StartTime == p.StartTime ? p.Ticks - before.Ticks
                : p.StartTime >= previous.Uptime ? p.Ticks : 0;
            if (delta <= 0) continue;
            total += delta;
            if (delta > best) (best, busiest) = (delta, p.Name);
        }
        return new CpuSample(total / (double)elapsed, busiest, busiest is null ? 0 : best / (double)elapsed, pages * ProcSnapshot.PageSize);
    }

    /// <summary>Weight of a new reading in the smoothed share (#286): a spike moves it less than half way, two readings most of the way.</summary>
    public const double Smoothing = 0.4;

    /// <summary>The smoothed share (of one core) from which a tab works at Medium, and below which Medium drops back to Low.</summary>
    public const double MediumUp = 0.40, MediumDown = 0.25;

    /// <summary>The smoothed share from which a tab works at High (more than one core), and below which High drops back.</summary>
    public const double HighUp = 1.50, HighDown = 1.10;

    /// <summary>
    /// The level for a smoothed share, given the current one (#286): a level is entered at its up threshold and kept down to its
    /// lower down threshold, so a share near a boundary does not switch the dot at every reading.
    /// </summary>
    public static CpuLevel LevelOf(double share, CpuLevel current) =>
        share >= HighUp || current == CpuLevel.High && share >= HighDown ? CpuLevel.High
        : share >= MediumUp || current >= CpuLevel.Medium && share >= MediumDown ? CpuLevel.Medium
        : CpuLevel.Low;

    /// <summary>
    /// The tab's process tree counts as memory-heavy from this resident size (#322) and is left again below the lower one. An idle
    /// agent tab (the CLI, its MCP servers and helpers) measured well under 1.5 GiB; builds, test runs, browsers and local models
    /// reach several GiB. Resident sizes of shared libraries are counted once per process, so the sum slightly overstates; the 3 GiB
    /// entry keeps that out of the way, and the 2.5 GiB exit stops a tab hovering near the line from flickering.
    /// </summary>
    public const long MemoryUp = 3L << 30, MemoryDown = 5L << 29;

    /// <summary>Whether a tab's resident size is heavy, given the current verdict (hysteresis like <see cref="LevelOf"/>).</summary>
    public static bool MemoryHigh(long bytes, bool current) => bytes >= MemoryUp || current && bytes >= MemoryDown;

    /// <summary>
    /// The resources the working arc colours (#322): CPU from Medium up (Low is an agent's turn waiting on its model, which keeps
    /// the plain working colour), memory when <paramref name="memoryHigh"/>, GPU when <paramref name="gpuHigh"/> (#335).
    /// </summary>
    public static TabResources ResourcesOf(CpuLevel? level, bool memoryHigh, bool gpuHigh = false) =>
        (level >= CpuLevel.Medium ? TabResources.Cpu : 0) | (memoryHigh ? TabResources.Memory : 0) | (gpuHigh ? TabResources.Gpu : 0);

    /// <summary>A tab its hooks or output call idle (or unknown) but whose processes work is Working; other states stay.</summary>
    public static Activity Combine(Activity activity, bool cpuActive) =>
        cpuActive && activity is Activity.Idle or Activity.Unknown ? Activity.Working : activity;
}

/// <summary>
/// One tab's CPU activity with hysteresis: working after <see cref="TabCpu.Readings"/> readings in a row above the
/// threshold, idle again after as many below it, so one spike does not flip the status and one dip does not end it.
/// </summary>
public sealed class CpuActivity
{
    private int _above, _below;

    public bool Active { get; private set; }
    /// <summary>The last reading above the threshold, for the tooltip's process name.</summary>
    public CpuSample? Busy { get; private set; }
    /// <summary>The smoothed CPU share of one core (#286); null without readings (not running, no scan).</summary>
    public double? Smoothed { get; private set; }
    /// <summary>How hard the tab's processes work (#286), from <see cref="Smoothed"/> with hysteresis; null without readings.</summary>
    public CpuLevel? Level { get; private set; }
    /// <summary>The resident memory of the tab's process tree at the last reading (#322); null without readings.</summary>
    public long? MemoryBytes { get; private set; }
    /// <summary>Whether the tab's memory counts as heavy (#322, <see cref="TabCpu.MemoryHigh"/>), with hysteresis.</summary>
    public bool MemoryHigh { get; private set; }
    /// <summary>The smoothed GPU share (#335, of the busiest engine); null while the GPU is not measurable for the tab.</summary>
    public double? GpuSmoothed { get; private set; }
    /// <summary>Whether the tab counts as GPU-heavy (#335, <see cref="TabGpu.High"/>), with hysteresis.</summary>
    public bool GpuHigh { get; private set; }
    /// <summary>Whether <see cref="GpuSmoothed"/> is all of WSL's GPU use rather than the tab's own (#335, Windows).</summary>
    public bool GpuWholeWsl { get; private set; }
    /// <summary>The last poll at which the tab was active (UTC); auto-clear counts its idle time from it.</summary>
    public DateTime? ActiveAt { get; private set; }

    /// <summary>Takes the poll's reading (null: none, e.g. the first scan or a tab not running) and returns whether the tab is active.</summary>
    public bool Update(CpuSample? sample, DateTime nowUtc)
    {
        if (sample is null)
        {
            _above = _below = 0;
            Active = false;
            Smoothed = null;
            Level = null;
            MemoryBytes = null;
            MemoryHigh = false;
            UpdateGpu(null);
        }
        else if (sample.Share > TabCpu.Threshold)
        {
            Busy = sample;
            _below = 0;
            if (++_above >= TabCpu.Readings) Active = true;
        }
        else
        {
            _above = 0;
            if (++_below >= TabCpu.Readings) Active = false;
        }
        if (sample is not null)
        {
            MemoryBytes = sample.MemoryBytes;
            MemoryHigh = TabCpu.MemoryHigh(sample.MemoryBytes, MemoryHigh);
            UpdateGpu(sample.Gpu);
            // The first reading starts from zero, so one spike right after the start does not jump to High either.
            var before = Smoothed ?? 0;
            Smoothed = before + TabCpu.Smoothing * (sample.Share - before);
            Level = TabCpu.LevelOf(Smoothed.Value, Level ?? CpuLevel.Low);
        }
        if (Active) ActiveAt = nowUtc;
        return Active;
    }

    /// <summary>
    /// The GPU reading (#335) smoothed like the CPU share, from zero, so one busy moment does not mark the tab; heavy with
    /// hysteresis. No reading (not measurable) clears it: unknown is never shown as GPU use.
    /// </summary>
    private void UpdateGpu(GpuReading? gpu)
    {
        if (gpu is null)
        {
            GpuSmoothed = null;
            GpuHigh = false;
            return;
        }
        var before = GpuSmoothed ?? 0;
        GpuSmoothed = before + TabGpu.Smoothing * (gpu.Share - before);
        GpuHigh = TabGpu.High(GpuSmoothed.Value, GpuHigh);
        GpuWholeWsl = gpu.WholeWsl;
    }
}
