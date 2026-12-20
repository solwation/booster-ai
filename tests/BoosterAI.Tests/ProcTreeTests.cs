using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The status poll reads only the tab shells' process trees (#683): /proc/&lt;pid&gt;/task/&lt;tid&gt;/children from each process,
/// a full scan where the kernel has no children files, and each shell's liveness at most once per poll. A fake /proc counts the reads.
/// </summary>
[Collection(ConfigFileCollection.Name)] // the poll test points the config at a temporary file
public sealed class ProcTreeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("booster-proc-tree").FullName;

    public void Dispose() => TestFolder.Delete(_root);

    /// <summary>Counts every read of the fake /proc, by path relative to its root.</summary>
    private sealed class CountingFiles : ProcFiles
    {
        private readonly string _root;
        public CountingFiles(string root) => _root = root;
        public List<string> Reads { get; } = [];
        public override string ReadAllText(string path) { lock (Reads) Reads.Add(Rel(path)); return base.ReadAllText(path); }
        public override IEnumerable<string> EnumerateDirectories(string path) { lock (Reads) Reads.Add(Rel(path) + "/"); return base.EnumerateDirectories(path); }
        public override bool Exists(string path) { lock (Reads) Reads.Add("?" + Rel(path)); return base.Exists(path); }
        private string Rel(string path) => Path.GetRelativePath(_root, path).Replace('\\', '/');
        public int Stats(int pid) => Reads.Count(r => r == $"{pid}/stat");
        public IEnumerable<int> StatPids => Reads.Where(r => r.EndsWith("/stat", StringComparison.Ordinal)).Select(r => int.Parse(r.Split('/')[0]));
    }

    private static string Stat(int pid, string name, int ppid, long ticks, long start, int threads = 1) =>
        $"{pid} ({name}) S {ppid} {pid} {pid} 34816 {pid} 4194560 100 0 0 0 {ticks} 0 0 0 20 0 {threads} 0 {start} 1000 100 18446744073709551615";

    private void Uptime(double seconds) => File.WriteAllText(Path.Combine(_root, "uptime"), FormattableString.Invariant($"{seconds:0.00} 1.00\n"));

    /// <summary>A process with its stat and, unless <paramref name="noChildrenFiles"/>, a children file per thread.</summary>
    private void Add(int pid, string name, int ppid, long ticks = 0, long start = 4_000_000_000, int[]? tids = null,
        Dictionary<int, int[]>? children = null, bool noChildrenFiles = false)
    {
        tids ??= [pid];
        var dir = Path.Combine(_root, pid.ToString());
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "stat"), Stat(pid, name, ppid, ticks, start, tids.Length));
        foreach (var tid in tids)
        {
            var task = Path.Combine(dir, "task", tid.ToString());
            Directory.CreateDirectory(task);
            if (!noChildrenFiles)
                File.WriteAllText(Path.Combine(task, "children"), string.Concat((children?.GetValueOrDefault(tid) ?? []).Select(c => c + " ")));
        }
    }

    /// <summary>
    /// init 1; tab shell 300 → claude 301 (threads 301, 305, 306: its child 302 was started by thread 305) → bash 302 → dotnet 303;
    /// tab shell 400 alone; an unrelated busy process 500, and <paramref name="others"/> more idle ones (700 on). 301's thread 306
    /// lists 307, a PID since reused by a process of 500's. Walking both tabs' trees takes 14 reads (13 without a gone root).
    /// </summary>
    private void TwoTabs(bool noChildrenFiles = false, int others = 30)
    {
        for (var i = 0; i < others; i++) Add(700 + i, "sleep", 1, noChildrenFiles: noChildrenFiles);
        Uptime(50_000_000);
        File.WriteAllText(Path.Combine(_root, "stat"), "cpu  100 0 50 800 50 0 0 0 0 0\ncpu0 1 1\ncpu1 1 1\nintr 5\n");
        Add(1, "init", 0, children: new() { [1] = [300, 400, 500] }, noChildrenFiles: noChildrenFiles);
        Add(300, "bash", 1, ticks: 5, children: new() { [300] = [301] }, noChildrenFiles: noChildrenFiles);
        Add(301, "claude", 300, ticks: 300, tids: [301, 305, 306], children: new() { [305] = [302], [306] = [307] }, noChildrenFiles: noChildrenFiles);
        Add(302, "bash", 301, ticks: 2, children: new() { [302] = [303] }, noChildrenFiles: noChildrenFiles);
        Add(303, "dotnet", 302, ticks: 1000, noChildrenFiles: noChildrenFiles);
        Add(307, "sleep", 500, noChildrenFiles: noChildrenFiles);
        Add(400, "bash", 1, ticks: 1, noChildrenFiles: noChildrenFiles);
        Add(500, "yes", 1, ticks: 9000, children: new() { [500] = [307] }, noChildrenFiles: noChildrenFiles);
    }

    [Fact]
    public void ReadsOnlyTheShellsTreesThroughAllThreadsChildren()
    {
        TwoTabs();
        var files = new CountingFiles(_root);
        // The first poll has no estimate of the walk: it reads every process, and from then on only the trees.
        var first = ProcSnapshot.ReadTrees(_root, [300, 400, 999], null, files)!;
        Assert.Null(first.Roots);
        Assert.Equal(38, first.Processes.Count);
        Assert.Equal(14, first.WalkReads([300, 400, 999]));
        files.Reads.Clear();
        var snap = ProcSnapshot.ReadTrees(_root, [300, 400, 999], first, files)!;

        Assert.Equal(5_000_000_000, snap.Uptime);
        Assert.Equal([300, 301, 302, 303, 400], snap.Processes.Keys.Order());
        Assert.Equal([300, 301, 302, 303, 307, 400, 999], files.StatPids.Order()); // 307 is read, but its parent is 500 now; 999 is gone
        Assert.All(files.StatPids.GroupBy(p => p), g => Assert.Single(g));
        Assert.DoesNotContain("1/stat", files.Reads);
        Assert.DoesNotContain("500/stat", files.Reads);
        // Single-threaded processes need no task listing; the three-threaded claude does.
        Assert.Contains("301/task/", files.Reads);
        Assert.DoesNotContain("300/task/", files.Reads);
        Assert.Equal([300, 301, 302, 303], snap.Subtree(300).Order());
        Assert.NotNull(snap.Machine);
        Assert.True(snap.Covers(300) && snap.Covers(302) && snap.Covers(999));
        Assert.False(snap.Covers(500));
        Assert.Equal(14, snap.WalkReads([300, 400, 999]));
        // A shell the walk did not read makes the next scan a full one.
        Assert.Null(snap.WalkReads([300, 500]));
        Assert.Null(ProcSnapshot.ReadTrees(_root, [300, 500], snap)!.Roots);
    }

    [Fact]
    public void ScansInFullWhenTheWalkWouldReadMore()
    {
        // Few other processes, as in a WSL that runs little besides the tabs: the threads' children files would cost more reads.
        TwoTabs(others: 0);
        var files = new CountingFiles(_root);
        var first = ProcSnapshot.ReadTrees(_root, [300, 400], null, files)!;
        var second = ProcSnapshot.ReadTrees(_root, [300, 400], first, files)!;
        Assert.Null(second.Roots);
        Assert.DoesNotContain(files.Reads, r => r.EndsWith("children", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadsEveryChildOfALongChildrenList()
    {
        Uptime(100);
        var kids = Enumerable.Range(601, 12).ToArray();
        Add(600, "make", 1, children: new() { [600] = kids });
        foreach (var kid in kids) Add(kid, "cc1", 600);
        for (var i = 0; i < 30; i++) Add(700 + i, "sleep", 1);
        var snap = ProcSnapshot.ReadTrees(_root, [600], ProcSnapshot.ReadTrees(_root, [600], null))!;
        Assert.NotNull(snap.Roots);
        Assert.Equal(13, snap.Processes.Count);
    }

    [Fact]
    public void FallsBackToTheFullScanWithoutChildrenFiles()
    {
        TwoTabs(noChildrenFiles: true);
        var files = new CountingFiles(_root);
        // The walk finds no children file, init has none either: every process is read in the same scan, and in later ones at once.
        var snap = ProcSnapshot.ReadTrees(_root, [300, 400], ProcSnapshot.ReadTrees(_root, [300, 400], null), files)!;
        Assert.Contains("300/task/300/children", files.Reads);
        Assert.Contains("?1/task/1/children", files.Reads);
        Assert.Null(snap.Roots);
        Assert.True(snap.NoChildrenFiles);
        Assert.Equal(38, snap.Processes.Count);
        Assert.Equal([300, 301, 302, 303], snap.Subtree(300).Order());
        Assert.True(snap.Covers(500));
        files.Reads.Clear();
        Assert.True(ProcSnapshot.ReadTrees(_root, [300, 400], snap, files)!.NoChildrenFiles);
        Assert.DoesNotContain(files.Reads, r => r.EndsWith("children", StringComparison.Ordinal));
        Assert.Null(ProcSnapshot.ReadTrees(Path.Combine(_root, "missing"), [300], snap, files));
    }

    [Fact]
    public void AThreadThatEndsBetweenListingAndReadingLosesNoChildren()
    {
        TwoTabs();
        // Thread 305 has ended: its children file is gone, its child 302 now belongs to thread 301, which was read before.
        File.Delete(Path.Combine(_root, "301", "task", "305", "children"));
        var files = new ThreadEnds(_root);
        var snap = ProcSnapshot.ReadTrees(_root, [300], ProcSnapshot.ReadTrees(_root, [300], null), files)!;
        Assert.NotNull(snap.Roots);
        Assert.Equal([300, 301, 302, 303], snap.Processes.Keys.Order());
        Assert.Equal(2, files.Reads.Count(r => r == "301/task/"));
    }

    /// <summary>301's task listing still shows the ended thread 305 the first time, and its children are with 301 the second time.</summary>
    private sealed class ThreadEnds(string root) : ProcFiles
    {
        public List<string> Reads { get; } = [];
        private int _listings;
        public override IEnumerable<string> EnumerateDirectories(string path)
        {
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            Reads.Add(rel + "/");
            if (rel != "301/task") return base.EnumerateDirectories(path);
            if (++_listings == 1) return new[] { "301", "305", "306" }.Select(t => Path.Combine(path, t));
            File.WriteAllText(Path.Combine(path, "301", "children"), "302 ");
            Directory.Delete(Path.Combine(path, "305"), true);
            return base.EnumerateDirectories(path);
        }
    }

    [Fact]
    public void AnEarlierScanWithoutTheShellsTreeIsNoBaseline()
    {
        ProcSnapshot Partial(long uptime, int root, long ticks) => new(new Dictionary<int, ProcEntry>
        {
            [root] = new(1, "bash", ticks, 100),
        }, uptime, roots: new HashSet<int> { root });
        // The earlier scan read only tab 400's tree: tab 300's processes there are unknown, not new.
        Assert.Null(TabCpu.Measure(Partial(1000, 400, 0), Partial(1200, 300, 50), 300, 100));
        Assert.Equal(0.25, TabCpu.Measure(Partial(1000, 300, 0), Partial(1200, 300, 50), 300, 100)!.Share);
        // A full scan covers every tree.
        var full = new ProcSnapshot(new Dictionary<int, ProcEntry> { [300] = new(1, "bash", 0, 100) }, 1000);
        Assert.Equal(0.25, TabCpu.Measure(full, Partial(1200, 300, 50), 300, 100)!.Share);
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public async Task ThePollReadsOnlyTheTabTreesAndEachShellOnce()
    {
        TwoTabs();
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        using var main = new MainViewModel(new AppConfig
        {
            Notifications = false,
            Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true },
                new() { Name = "Borealis", Directory = "/srv/borealis", Llm = "claude", Enabled = true }],
        });
        var files = new CountingFiles(_root);
        main.PollProcRoot = _root;
        main.PollProcFiles = files;
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        foreach (var (tab, shell) in main.Tabs.Zip([300, 400]))
        {
            tab.Session = session;
            var track = session.NewTrack()!;
            tab.Track = track;
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.LaunchedAt = DateTime.UtcNow;
            File.WriteAllText(Path.Combine(session.Directory, track.Id + ".log"), $"1 start pid={shell} starttime=4000000000\n2 cli-start\n3 idle\n");
        }

        // The first poll has no estimate of the walk: it reads each process once, each shell's liveness included.
        main.Poll();
        await main.PollTask;
        Assert.All(main.Tabs, t => Assert.Equal(TabState.Running, t.CurrentState));
        Assert.Equal(38, files.StatPids.Count());
        Assert.Equal(38, files.StatPids.Distinct().Count());
        Assert.DoesNotContain(files.Reads, r => r.StartsWith('?'));

        // The second poll measures the tree's growth: 303 used 100 ticks of 200 (one core for two seconds).
        files.Reads.Clear();
        Uptime(50_000_002);
        File.WriteAllText(Path.Combine(_root, "303", "stat"), Stat(303, "dotnet", 302, 1100, 4_000_000_000));
        main.Poll();
        await main.PollTask;
        // Then only the trees: each shell once (the liveness check included), its tree's processes once, nothing outside the trees
        // but 307 (a reused PID), and no separate liveness reads.
        Assert.Equal([300, 301, 302, 303, 307, 400], files.StatPids.Order());
        Assert.DoesNotContain(files.Reads, r => r.StartsWith('?'));
        Assert.Equal(0.5, main.Tabs[0].Cpu.Busy!.Share);
        Assert.Equal(0, main.Tabs[1].Cpu.Smoothed);
    }
}
