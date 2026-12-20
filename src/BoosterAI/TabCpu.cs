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

/// <summary>The file reads of a /proc tree (#683); tests count them.</summary>
public class ProcFiles
{
    public static readonly ProcFiles Real = new();
    public virtual string ReadAllText(string path) => File.ReadAllText(path);
    public virtual IEnumerable<string> EnumerateDirectories(string path) => Directory.EnumerateDirectories(path);
    public virtual bool Exists(string path) => File.Exists(path);
}

/// <summary>
/// The processes of the tabs' Linux at one moment (#215): one scan of /proc per status poll, shared by every tab, with
/// /proc/uptime as the scan's own clock. On Windows the scan reads <c>\\wsl.localhost\&lt;distro&gt;\proc</c>, as the Lost check does.
/// The status poll reads only the tab shells' process trees where that takes fewer reads (#683, <see cref="ReadTrees"/>).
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

    /// <summary>The shells whose whole process trees the snapshot holds (#683); null: it holds every process (a full scan).</summary>
    public IReadOnlySet<int>? Roots { get; }

    private Dictionary<int, List<int>>? _children;

    public ProcSnapshot(IReadOnlyDictionary<int, ProcEntry> processes, long uptime, MachineCpu? machine = null, CpuWait? wait = null,
        IReadOnlySet<int>? roots = null)
    {
        Machine = machine;
        Wait = wait;
        Processes = processes;
        Uptime = uptime;
        Roots = roots;
    }

    /// <summary>
    /// Whether the snapshot read <paramref name="pid"/>'s whole process tree (#683), so that a process of that tree missing here
    /// did not run at the scan: always for a full scan, and for a tree walk when the PID was one of its roots or found in one.
    /// </summary>
    public bool Covers(int pid) => Roots is null || Roots.Contains(pid) || Processes.ContainsKey(pid);

    /// <summary>Each read process's number of threads (stat field 20), from which the next poll estimates a tree walk's reads (#683).</summary>
    internal IReadOnlyDictionary<int, int>? Threads { get; init; }

    /// <summary>Set when a tree walk could read no children file (#683): the kernel has none, so later polls scan in full at once.</summary>
    internal bool NoChildrenFiles { get; init; }

    /// <summary>
    /// The reads a tree walk of <paramref name="roots"/> would take (#683), estimated from this snapshot: a stat per process, and a
    /// children file per thread with a task listing for a process with more than one. Null when this snapshot did not read a root's
    /// tree (or kept no thread counts), so it cannot tell.
    /// </summary>
    internal int? WalkReads(IEnumerable<int> roots)
    {
        if (Threads is null) return null;
        var reads = 0;
        var seen = new HashSet<int>();
        foreach (var root in roots)
        {
            if (!Covers(root)) return null;
            if (!Processes.ContainsKey(root)) { reads++; continue; } // gone: its stat is tried
            foreach (var pid in Subtree(root))
                if (seen.Add(pid)) reads += Threads.GetValueOrDefault(pid) is var t && t == 1 ? 2 : t + 2;
        }
        return reads;
    }

    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Where the tabs' /proc is: the distribution's share on Windows, the local one on Linux.</summary>
    public static string Root(string wslDistro) => OperatingSystem.IsWindows() ? $@"\\wsl.localhost\{wslDistro}\proc" : "/proc";

    /// <summary>Fields of /proc/&lt;pid&gt;/stat; the program name sits in parentheses and may itself hold spaces and parentheses.</summary>
    public static ProcEntry? ParseStat(string stat) => ParseStat(stat, out _);

    /// <summary>As <see cref="ParseStat(string)"/>, with the number of threads (field 20; 0 when it is not a number).</summary>
    internal static ProcEntry? ParseStat(string stat, out int threads)
    {
        threads = 0;
        var open = stat.IndexOf('(');
        var close = stat.LastIndexOf(')');
        if (open < 0 || close < open) return null;
        var f = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // f[0] is field 3 (state): ppid is field 4, utime/stime fields 14/15, num_threads field 20, starttime field 22.
        if (f.Length <= 19) return null;
        static long? L(string s) => long.TryParse(s, CultureInfo.InvariantCulture, out var v) ? v : null;
        if (!int.TryParse(f[1], CultureInfo.InvariantCulture, out var ppid) || L(f[11]) is not { } utime || L(f[12]) is not { } stime
            || L(f[19]) is not { } start) return null;
        if (int.TryParse(f[17], CultureInfo.InvariantCulture, out var count) && count > 0) threads = count;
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
    /// Reads every process under <paramref name="proc"/> once (the maintenance restart's check); null when /proc cannot be read at
    /// all. A process that ends during the scan is left out. Over \\wsl.localhost each read is a round trip, so there several run at once.
    /// </summary>
    public static ProcSnapshot? Read(string proc, ProcFiles? files = null) => Scan(proc, null, null, files ?? ProcFiles.Real);

    /// <summary>
    /// The status poll's scan (#683): only the process trees of <paramref name="roots"/>, the tab shells, when that takes fewer reads
    /// than reading every process. The tree walk reads from each process its threads' <c>task/&lt;tid&gt;/children</c> files (a child
    /// belongs to the thread that started it), then each child's stat, kept only while its parent is still the process that listed it
    /// (a PID reused in between is not). A root that is gone is simply missing, as in a full scan. Its cost is estimated from
    /// <paramref name="previous"/>, the previous poll's scan: without one, with a root it did not read, or when the walk would take
    /// as many reads as there are processes (many-threaded trees, or a WSL with little else running), every process is read, as is
    /// on a kernel without children files (CONFIG_PROC_CHILDREN). Null when /proc cannot be read at all.
    /// </summary>
    public static ProcSnapshot? ReadTrees(string proc, IReadOnlyCollection<int> roots, ProcSnapshot? previous, ProcFiles? files = null) =>
        Scan(proc, roots, previous, files ?? ProcFiles.Real);

    private static ProcSnapshot? Scan(string proc, IReadOnlyCollection<int>? roots, ProcSnapshot? previous, ProcFiles files)
    {
        try
        {
            if (ParseUptime(files.ReadAllText(Path.Combine(proc, "uptime"))) is not { } uptime) return null;
            var pids = new List<int>();
            foreach (var dir in files.EnumerateDirectories(proc))
                if (Pid(dir) is { } pid) pids.Add(pid);
            var found = new ConcurrentDictionary<int, ProcEntry>();
            var threads = new ConcurrentDictionary<int, int>();
            var noChildren = previous?.NoChildrenFiles == true;
            if (roots is not null && !noChildren && previous?.WalkReads(roots) is { } walk && walk < pids.Count)
            {
                if (Walk(proc, roots, files, found, threads)) return WithMachine(proc, files, found, uptime, roots.ToHashSet(), threads, false);
                found.Clear();
                threads.Clear();
                // Init's own children file tells a kernel without them from roots that all ended during the walk.
                noChildren = !files.Exists(Path.Combine(PidPath(proc, 1, "task"), "1", "children"));
            }
            Parallel.ForEach(pids, Parallelism, pid =>
            {
                try
                {
                    if (ParseStat(files.ReadAllText(PidPath(proc, pid, "stat")), out var count) is { } entry)
                        (found[pid], threads[pid]) = (entry, count);
                }
                catch (Exception) { /* ended during the scan */ }
            });
            return WithMachine(proc, files, found, uptime, null, threads, noChildren);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Walks the trees of <paramref name="roots"/> into <paramref name="found"/>; false when no children file could be read.</summary>
    private static bool Walk(string proc, IReadOnlyCollection<int> roots, ProcFiles files, ConcurrentDictionary<int, ProcEntry> found,
        ConcurrentDictionary<int, int> threadCounts)
    {
        var reads = new ChildReads();
        var level = roots.Distinct().Select(pid => (Pid: pid, Parent: (int?)null)).ToList();
        while (level.Count > 0)
        {
            // Each process's stat, and the threads to ask for its children.
            var threads = new ConcurrentBag<(int Pid, int Tid)>();
            Parallel.ForEach(level, Parallelism, item =>
            {
                // A root inside another root's tree is read once.
                if (found.ContainsKey(item.Pid)) return;
                ProcEntry? read;
                int count;
                try { read = ParseStat(files.ReadAllText(PidPath(proc, item.Pid, "stat")), out count); }
                catch (Exception) { return; } // ended during the scan
                if (read is not { } entry || item.Parent is { } parent && entry.PPid != parent || !found.TryAdd(item.Pid, entry)) return;
                threadCounts[item.Pid] = count;
                foreach (var tid in ThreadsOf(proc, item.Pid, count, files)) threads.Add((item.Pid, tid));
            });
            // All threads' children files at once: over \\wsl.localhost each is a round trip.
            var next = new ConcurrentBag<(int Pid, int? Parent)>();
            var missed = new ConcurrentDictionary<int, bool>();
            Parallel.ForEach(threads, Parallelism, t =>
            {
                if (ReadChildren(proc, t.Pid, t.Tid, files, reads) is { } kids) foreach (var kid in kids) next.Add((kid, t.Pid));
                else missed[t.Pid] = true;
            });
            // A kernel without children files fails every read.
            if (reads.Answered == 0 && reads.Failed > 0) return false;
            // A thread that ended between the listing and its read handed its children to another thread of the process, maybe one
            // already read: such a process's threads are read once more.
            Parallel.ForEach(missed.Keys, Parallelism, pid =>
            {
                foreach (var tid in ThreadsOf(proc, pid, 0, files))
                    if (ReadChildren(proc, pid, tid, files, reads) is { } kids) foreach (var kid in kids) next.Add((kid, pid));
            });
            level = next.Distinct().ToList();
        }
        return true;
    }

    /// <summary>How many children files a tree walk read and could not read; none read means the kernel has none.</summary>
    private sealed class ChildReads
    {
        public int Answered, Failed;
    }

    /// <summary>The threads of <paramref name="pid"/>: no listing for a single-threaded process (<paramref name="count"/> 1); none once it ended.</summary>
    private static IReadOnlyList<int> ThreadsOf(string proc, int pid, int count, ProcFiles files)
    {
        if (count == 1) return [pid];
        try { return files.EnumerateDirectories(PidPath(proc, pid, "task")).Select(Pid).OfType<int>().ToList(); }
        catch (Exception) { return []; }
    }

    /// <summary>The children one thread started (<c>task/&lt;tid&gt;/children</c>); null when the file cannot be read.</summary>
    private static List<int>? ReadChildren(string proc, int pid, int tid, ProcFiles files, ChildReads reads)
    {
        string text;
        try { text = files.ReadAllText(Path.Combine(PidPath(proc, pid, "task"), tid.ToString(CultureInfo.InvariantCulture), "children")); }
        catch (Exception)
        {
            Interlocked.Increment(ref reads.Failed);
            return null;
        }
        Interlocked.Increment(ref reads.Answered);
        var kids = new List<int>();
        foreach (var field in text.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var kid)) kids.Add(kid);
        return kids;
    }

    private static readonly ParallelOptions Parallelism = new() { MaxDegreeOfParallelism = OperatingSystem.IsWindows() ? 8 : 1 };

    private static int? Pid(string dir) =>
        Path.GetFileName(dir) is { Length: > 0 } name && name.All(char.IsAsciiDigit)
        && int.TryParse(name, CultureInfo.InvariantCulture, out var pid) ? pid : null;

    private static string PidPath(string proc, int pid, string file) => Path.Combine(proc, pid.ToString(CultureInfo.InvariantCulture), file);

    /// <summary>The snapshot with the whole machine's processor time and waiting, which the boost offer reads (#525, #536).</summary>
    private static ProcSnapshot WithMachine(string proc, ProcFiles files, IReadOnlyDictionary<int, ProcEntry> found, long uptime, IReadOnlySet<int>? roots,
        IReadOnlyDictionary<int, int> threads, bool noChildren)
    {
        MachineCpu? machine = null;
        try { machine = ParseMachine(files.ReadAllText(Path.Combine(proc, "stat"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* only the boost offer needs it */ }
        CpuWait? wait = null;
        try { if (ParseWait(files.ReadAllText(Path.Combine(proc, "pressure", "cpu"))) is { } micros) wait = new(micros, Clock.Elapsed); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a kernel without PSI */ }
        return new ProcSnapshot(found, uptime, machine, wait, roots) { Threads = threads, NoChildrenFiles = noChildren };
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
    /// tab's own short helper commands (stty, sleep) and would count again what the scans already saw. An earlier scan that did not
    /// read this shell's tree (#683: it read only other tabs' trees) is no baseline either.
    /// </summary>
    public static CpuSample? Measure(ProcSnapshot? previous, ProcSnapshot current, int rootPid, long? rootStartTime)
    {
        if (previous is null || current.Uptime - previous.Uptime is var elapsed && elapsed <= 0 || !previous.Covers(rootPid)) return null;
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
