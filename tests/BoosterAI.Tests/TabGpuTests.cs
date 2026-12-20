using BoosterAI;
using Xunit;

/// <summary>
/// GPU use per tab (#335) with injected readings: DRM fdinfo parsing and busy deltas (Linux), the WSL estimate from Windows' GPU
/// Engine samples and the GPU device held by a tab's processes (Windows), the hysteresis and the scans over a fake /proc.
/// </summary>
public sealed class TabGpuTests : IDisposable
{
    private readonly string _proc = Path.Combine(Path.GetTempPath(), "bs-gpu-" + Guid.NewGuid().ToString("N"));

    public TabGpuTests() => Directory.CreateDirectory(_proc);

    public void Dispose()
    {
        try { Directory.Delete(_proc, recursive: true); } catch (IOException) { }
    }

    /// <summary>Two tabs (shells 10 and 20) with a child each, plus an unrelated process 30 outside any tab.</summary>
    private static ProcSnapshot Procs(long uptime, long ticks = 0) => new(new Dictionary<int, ProcEntry>
    {
        [10] = new(1, "bash", 0, 100), [11] = new(10, "python3", ticks, 110),
        [20] = new(1, "bash", 0, 100), [21] = new(20, "node", ticks, 120),
        [30] = new(1, "game", ticks, 130),
    }, uptime);

    private static DrmClient Client(string key, long renderNs, int capacity = 1) =>
        new(key, new Dictionary<string, DrmEngine> { ["render"] = new(renderNs, null, capacity), ["copy"] = new(0, null, 1) });

    private static GpuProc Holds(params DrmClient[] drm) => new(110, 0, true, false, drm);

    [Fact]
    public void ParsesDrmFdinfoEnginesCyclesAndCapacity()
    {
        var c = TabGpu.ParseFdinfo("pos:\t0\nflags:\t02100002\ndrm-driver:\ti915\ndrm-pdev:\t0000:00:02.0\ndrm-client-id:\t7\n"
            + "drm-engine-render:\t123456789 ns\ndrm-engine-video:\t5 ns\ndrm-engine-capacity-video:\t2\n", "9/4")!;
        Assert.Equal("0000:00:02.0/7", c.Key);
        Assert.Equal(new DrmEngine(123456789, null, 1), c.Engines["render"]);
        Assert.Equal(new DrmEngine(5, null, 2), c.Engines["video"]);
        Assert.DoesNotContain("capacity-video", c.Engines.Keys);

        var cycles = TabGpu.ParseFdinfo("drm-cycles-gpu:\t500\ndrm-total-cycles-gpu:\t1000\n", "9/5")!;
        Assert.Equal("9/5", cycles.Key);
        Assert.Equal(new DrmEngine(500, 1000, 1), cycles.Engines["gpu"]);
        // WSL's /dev/dxg fdinfo: no engine counters, so no client.
        Assert.Null(TabGpu.ParseFdinfo("pos:\t0\nflags:\t02100002\nmnt_id:\t110\nino:\t138\n", "9/3"));
    }

    [Theory]
    [InlineData("/dev/dri/renderD128", TabGpu.GpuDevice.Drm)]
    [InlineData("/dev/dri/card0", TabGpu.GpuDevice.Drm)]
    [InlineData("/dev/dxg", TabGpu.GpuDevice.Unmeasured)]
    [InlineData("/dev/nvidia0", TabGpu.GpuDevice.Unmeasured)]
    [InlineData("/dev/nvidiactl", TabGpu.GpuDevice.Unmeasured)]
    [InlineData("/dev/null", null)]
    [InlineData("socket:[18102287]", null)]
    public void RecognisesGpuDevices(string target, TabGpu.GpuDevice? expected) => Assert.Equal(expected, TabGpu.DeviceOf(target));

    [Fact]
    public void MapsShowWslGpuUse()
    {
        Assert.True(TabGpu.MapsHoldGpu("7f00-7f10 r-xp 00000000 08:10 99 /usr/lib/wsl/lib/libdxcore.so\n"));
        Assert.True(TabGpu.MapsHoldGpu("7f00-7f10 r-xp 00000000 08:10 99 /usr/lib/wsl/drivers/nv.inf_amd64_1/libcuda.so.1.1\n"));
        Assert.True(TabGpu.MapsHoldGpu("7f00-7f10 rw-s 00000000 00:05 138 /dev/dxg\n"));
        Assert.False(TabGpu.MapsHoldGpu("7f00-7f10 r-xp 00000000 08:10 99 /usr/lib/x86_64-linux-gnu/libc.so.6\n"));
    }

    [Fact]
    public void WslShareCountsOnlyWslsVmProcessPerEngine()
    {
        string I(int pid, int eng, string type = "3d") => $"pid_{pid}_luid_0x00000000_0x14D3F09F_phys_0_eng_{eng}_engtype_{type}";
        var names = new Dictionary<int, string> { [18368] = "vmwp", [1912] = "dwm", [29384] = "chrome" };
        var asked = new List<int>();
        string? Name(int pid) { asked.Add(pid); return names.GetValueOrDefault(pid); }
        // WSL's two contexts on the 3D engine add up; the copy engine is another engine; Windows programs are left out.
        var share = TabGpu.WslShareOf([(I(18368, 0), 50), (I(18368, 0), 28), (I(18368, 3, "copy"), 10), (I(1912, 0), 15), (I(29384, 0), 90), (I(4, 0), 0)], Name);
        Assert.Equal(0.78, share, 3);
        Assert.DoesNotContain(4, asked); // an idle instance is never named
        Assert.Equal(1, asked.Count(p => p == 18368));
        // A loaded GPU with WSL idle reads zero for WSL; a sum over 100 % is capped.
        Assert.Equal(0, TabGpu.WslShareOf([(I(29384, 0), 99)], Name));
        Assert.Equal(1, TabGpu.WslShareOf([(I(18368, 0), 80), (I(18368, 0), 70)], Name));
        Assert.Equal(0, TabGpu.WslShareOf([("garbage", 50)], Name));
    }

    [Fact]
    public void WslEstimateGoesOnlyToTabsHoldingTheGpu()
    {
        var procs = Procs(1200);
        // Tab 10's python holds /dev/dxg; tab 20 does not; the unrelated process 30 holds it too but is in no tab.
        var gpu = new GpuSnapshot(GpuMode.Wsl, new Dictionary<int, GpuProc> { [11] = Holds(), [21] = new(120, 0, false, false, []), [30] = Holds() }, 1200, 0.78);
        Assert.Equal(new GpuReading(0.78, true), TabGpu.Measure(null, gpu, procs, 10));
        Assert.Equal(new GpuReading(0, true), TabGpu.Measure(null, gpu, procs, 20));
        // Several tabs holding the GPU all get the estimate.
        var both = new GpuSnapshot(GpuMode.Wsl, new Dictionary<int, GpuProc> { [11] = Holds(), [21] = Holds() }, 1200, 0.9);
        Assert.Equal(0.9, TabGpu.Measure(null, both, procs, 20)!.Share);
        // An idle GPU gives zero without a scan; an unreadable counter gives unknown.
        Assert.Equal(0, TabGpu.Measure(null, new GpuSnapshot(GpuMode.Wsl, new Dictionary<int, GpuProc>(), 1200, 0.1), procs, 10)!.Share);
        Assert.Null(TabGpu.Measure(null, new GpuSnapshot(GpuMode.Wsl, new Dictionary<int, GpuProc>(), 1200, null), procs, 10));
        Assert.Null(TabGpu.Measure(null, null, procs, 10));
    }

    [Fact]
    public void DrmShareIsTheTabsOwnBusyTimePerEngine()
    {
        var procs = Procs(1200);
        // 2 s between the scans (200 ticks). The python's client was busy 1.2 s on render; the same client shared by the shell
        // counts once; the unrelated process's 2 s are not the tab's.
        var before = new GpuSnapshot(GpuMode.Drm, new Dictionary<int, GpuProc> { [11] = Holds(Client("p/1", 1_000_000_000)), [10] = Holds(Client("p/1", 1_000_000_000)), [30] = Holds(Client("p/9", 0)) }, 1000);
        var after = new GpuSnapshot(GpuMode.Drm, new Dictionary<int, GpuProc> { [11] = Holds(Client("p/1", 2_200_000_000)), [10] = Holds(Client("p/1", 2_200_000_000)), [30] = Holds(Client("p/9", 2_000_000_000)), [21] = new(120, 0, false, false, []) }, 1200);
        Assert.Equal(0.6, TabGpu.Measure(before, after, procs, 10)!.Share, 3);
        Assert.False(TabGpu.Measure(before, after, procs, 10)!.WholeWsl);
        Assert.Equal(new GpuReading(0, false), TabGpu.Measure(before, after, procs, 20));
        // The first scan has no baseline; a client opened since the previous scan counts from the next one.
        Assert.Null(TabGpu.Measure(null, after, procs, 10));
        var fresh = new GpuSnapshot(GpuMode.Drm, new Dictionary<int, GpuProc> { [11] = Holds(Client("p/2", 5_000_000_000)) }, 1200);
        Assert.Equal(0, TabGpu.Measure(before, fresh, procs, 10)!.Share);
        // An engine with two units (capacity 2) busy 2 s in 2 s is half used.
        var cap0 = new GpuSnapshot(GpuMode.Drm, new Dictionary<int, GpuProc> { [11] = Holds(Client("p/3", 0, 2)) }, 1000);
        var cap1 = new GpuSnapshot(GpuMode.Drm, new Dictionary<int, GpuProc> { [11] = Holds(Client("p/3", 2_000_000_000, 2)) }, 1200);
        Assert.Equal(0.5, TabGpu.Measure(cap0, cap1, procs, 10)!.Share, 3);
        // A device whose use cannot be read per process (WSL's /dev/dxg seen from Linux, NVIDIA's nodes) is unknown, not zero.
        var dxg = new GpuSnapshot(GpuMode.Drm, new Dictionary<int, GpuProc> { [11] = new(110, 0, true, true, []) }, 1200);
        Assert.Null(TabGpu.Measure(before, dxg, procs, 10));
    }

    [Fact]
    public void GpuHeavyHasHysteresisWithInjectedReadings()
    {
        var a = new CpuActivity();
        var now = DateTime.UtcNow;
        bool High(double? share, bool wsl = true) { a.Update(new CpuSample(0.05, null, 0, 0, share is { } s ? new GpuReading(s, wsl) : null), now); return a.GpuHigh; }
        Assert.False(High(0.9)); // one busy reading moves the smoothed share to 0.36: not yet
        Assert.True(High(0.9));  // the second: 0.58
        Assert.True(a.GpuWholeWsl);
        Assert.True(High(0.3));  // 0.47
        Assert.True(High(0.2));  // 0.36, between the thresholds: stays
        Assert.True(High(0.2));  // 0.30
        Assert.False(High(0.1)); // 0.22, below 0.25
        Assert.False(High(0.38)); // 0.28: a tab that is not heavy needs 0.40 again
        // Unknown (no GPU measure, or a counter failure) clears it at once and is never shown as GPU use.
        Assert.True(High(0.95)); // 0.55
        Assert.False(High(null));
        Assert.Null(a.GpuSmoothed);
        Assert.False(High(0.95)); // and it starts from zero again
        Assert.True(High(0.95));
        a.Update(null, now);
        Assert.False(a.GpuHigh);
        Assert.True(TabGpu.High(0.40, false));
        Assert.False(TabGpu.High(0.399, false));
        Assert.True(TabGpu.High(0.25, true));
        Assert.False(TabGpu.High(0.249, true));
    }

    [Theory]
    [InlineData(CpuLevel.Low, false, true, TabResources.Gpu)]
    [InlineData(CpuLevel.High, false, true, TabResources.Cpu | TabResources.Gpu)]
    [InlineData(CpuLevel.Medium, true, true, TabResources.Cpu | TabResources.Memory | TabResources.Gpu)]
    [InlineData(null, false, true, TabResources.Gpu)]
    [InlineData(CpuLevel.High, true, false, TabResources.Cpu | TabResources.Memory)]
    public void ResourcesIncludeTheGpu(CpuLevel? level, bool memory, bool gpu, TabResources expected) =>
        Assert.Equal(expected, TabCpu.ResourcesOf(level, memory, gpu));

    private void Proc(int pid, string? maps = null, params (string Fd, string Target, string? Info)[] fds)
    {
        var dir = Path.Combine(_proc, pid.ToString());
        Directory.CreateDirectory(Path.Combine(dir, "fd"));
        Directory.CreateDirectory(Path.Combine(dir, "fdinfo"));
        if (maps is not null) File.WriteAllText(Path.Combine(dir, "maps"), maps);
        foreach (var (fd, target, info) in fds)
        {
            File.CreateSymbolicLink(Path.Combine(dir, "fd", fd), target);
            if (info is not null) File.WriteAllText(Path.Combine(dir, "fdinfo", fd), info);
        }
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void DrmScanReadsTheTabsDescriptorsOnly()
    {
        if (!OperatingSystem.IsLinux()) return; // symbolic links to device paths need a Linux file system
        Proc(10, null, ("0", "/dev/pts/3", null));
        Proc(11, null, ("0", "/dev/null", null), ("5", "/dev/dri/renderD128", "drm-pdev:\t0000:01:00.0\ndrm-client-id:\t4\ndrm-engine-gfx:\t1000000000 ns\n"),
            ("6", "/dev/dri/renderD128", "drm-pdev:\t0000:01:00.0\ndrm-client-id:\t4\ndrm-engine-gfx:\t1000000000 ns\n"));
        Proc(20, null);
        Proc(21, null, ("3", "/dev/dxg", "pos:\t0\n"));
        Proc(30, null, ("5", "/dev/dri/renderD128", "drm-client-id:\t9\ndrm-engine-gfx:\t5 ns\n"));
        var before = TabGpu.Scan(_proc, Procs(1000), [10, 20], null, GpuMode.Drm);
        Assert.False(before.Processes.ContainsKey(30)); // outside every tab: never read
        Assert.True(before.Processes[11].HoldsDevice);
        Assert.Single(before.Processes[11].Drm.DistinctBy(c => c.Key));
        Assert.True(before.Processes[21].Unmeasured);
        Assert.False(before.Processes[10].HoldsDevice);
        foreach (var fd in new[] { "5", "6" })
            File.WriteAllText(Path.Combine(_proc, "11", "fdinfo", fd), "drm-pdev:\t0000:01:00.0\ndrm-client-id:\t4\ndrm-engine-gfx:\t2600000000 ns\n");
        var after = TabGpu.Scan(_proc, Procs(1200), [10, 20], before, GpuMode.Drm);
        Assert.Equal(0.8, TabGpu.Measure(before, after, Procs(1200), 10)!.Share, 3);
        Assert.Null(TabGpu.Measure(before, after, Procs(1200), 20)); // /dev/dxg from Linux: not measurable
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void IdleDrmProcessesSkipDescriptorEnumerationButRefreshCountersUntilTheOriginalDeadline()
    {
        if (!OperatingSystem.IsLinux()) return;
        Proc(10, null, ("0", "/dev/null", null));
        Proc(11, null, ("5", "/dev/dri/renderD128", "drm-engine-gfx: 1 ns"));
        var first = TabGpu.Scan(_proc, Procs(1000), [10], null, GpuMode.Drm);

        // Any attempt to enumerate either fd directory would drop that process from the scan.
        foreach (var pid in new[] { "10", "11" })
            Directory.Delete(Path.Combine(_proc, pid, "fd"), recursive: true);
        File.WriteAllText(Path.Combine(_proc, "11", "fdinfo", "5"), "drm-engine-gfx: 42 ns");
        var next = TabGpu.Scan(_proc, Procs(1200), [10], first, GpuMode.Drm);
        Assert.False(next.Processes[10].HoldsDevice);
        Assert.Equal(42, Assert.Single(next.Processes[11].Drm).Engines["gfx"].Busy);
        Assert.Equal(1, Assert.Single(first.Processes[11].Drm).Engines["gfx"].Busy);

        var expired = TabGpu.Scan(_proc, Procs(1000 + TabGpu.RecheckTicks), [10], next, GpuMode.Drm);
        Assert.Empty(expired.Processes);
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void DrmRescansOnCpuActivityOrPidReuse()
    {
        if (!OperatingSystem.IsLinux()) return;
        Proc(11);
        var first = TabGpu.Scan(_proc, Procs(1000), [11], null, GpuMode.Drm);
        Assert.False(first.Processes[11].HoldsDevice);
        Proc(11, null, ("5", "/dev/dri/renderD128", "drm-engine-gfx: 42 ns"));
        var active = TabGpu.Scan(_proc, Procs(1200, ticks: 1), [11], first, GpuMode.Drm);
        Assert.Single(active.Processes[11].Drm);
        var reused = new ProcSnapshot(new Dictionary<int, ProcEntry> { [11] = new(10, "new", 0, 1150) }, 1200);
        Assert.Single(TabGpu.Scan(_proc, reused, [11], first, GpuMode.Drm).Processes[11].Drm);
    }

    [Fact]
    public void WslScanReadsMapsOnlyWhileTheGpuIsBusyAndReusesVerdicts()
    {
        Proc(10, "bash maps\n");
        Proc(11, "7f00-7f10 r-xp 00000000 08:10 99 /usr/lib/wsl/lib/libdxcore.so\n");
        Proc(20, "bash maps\n");
        Proc(21, "7f00-7f10 r-xp 00000000 08:10 99 /usr/lib/node\n");
        // An idle GPU: nothing is read.
        Assert.Empty(TabGpu.Scan(_proc, Procs(1000), [10, 20], null, GpuMode.Wsl, 0.05).Processes);
        var busy = TabGpu.Scan(_proc, Procs(1000, ticks: 5), [10, 20], null, GpuMode.Wsl, 0.8);
        Assert.True(busy.Processes[11].HoldsDevice);
        Assert.False(busy.Processes[21].HoldsDevice);
        Assert.Equal(new GpuReading(0.8, true), TabGpu.Measure(null, busy, Procs(1000), 10));
        Assert.Equal(new GpuReading(0, true), TabGpu.Measure(null, busy, Procs(1000), 20));
        // Next poll: the holder keeps its verdict and a process that used no CPU is not read again (its maps are gone here);
        // a process that ran is read again once its verdict is old.
        File.Delete(Path.Combine(_proc, "11", "maps"));
        File.Delete(Path.Combine(_proc, "20", "maps"));
        File.WriteAllText(Path.Combine(_proc, "21", "maps"), "7f00-7f10 r-xp 00000000 08:10 99 /usr/lib/wsl/lib/libcuda.so.1\n");
        var procs = new ProcSnapshot(new Dictionary<int, ProcEntry>
        {
            [10] = new(1, "bash", 0, 100), [11] = new(10, "python3", 50, 110), [20] = new(1, "bash", 0, 100), [21] = new(20, "node", 9, 120),
        }, 1200);
        // Within RecheckTicks a busy process keeps its verdict; after it, its maps are read again and it now holds the GPU.
        Assert.False(TabGpu.Scan(_proc, procs, [10, 20], busy, GpuMode.Wsl, 0.8).Processes[21].HoldsDevice);
        var later = new ProcSnapshot(procs.Processes, 1000 + TabGpu.RecheckTicks);
        var next = TabGpu.Scan(_proc, later, [10, 20], busy, GpuMode.Wsl, 0.8);
        Assert.True(next.Processes[11].HoldsDevice);
        Assert.False(next.Processes[20].HoldsDevice);
        Assert.True(next.Processes[21].HoldsDevice);
    }
}
