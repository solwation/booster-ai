using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The usage detail view's Prestanda section (#352): measured values to ring fractions and texts, unknown never 0, live history, the view.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ResourceGaugeTests : IDisposable
{
    private readonly string _language = Loc.Language;

    public ResourceGaugeTests() => Loc.Use("en");

    public void Dispose() => Loc.Use(_language);

    [Fact]
    public void Cpu_number_and_ring_are_the_same_share_of_all_cores()
    {
        var r = ResourceGauges.Cpu(0.9, 16);
        Assert.Equal(0.9 / 16, r.Fraction!.Value, 6);
        Assert.Equal("6%", r.Value);
        Assert.Contains("90% of one core", r.Note);
        Assert.Contains("16 cores", r.Note);
        foreach (var (share, cores) in new[] { (2.8, 16), (0.05, 8), (40.0, 4), (1.0, 1) })
        {
            var x = ResourceGauges.Cpu(share, cores);
            Assert.Equal(Math.Round(x.Fraction!.Value * 100) + "%", x.Value);
        }
        Assert.Equal("100%", ResourceGauges.Cpu(40, 4).Value);
        Assert.Equal(0, ResourceGauges.Cpu(0, 4).Fraction);
        Assert.Equal("the machine's only core", ResourceGauges.Cpu(0.5, 1).Note);
    }

    [Fact]
    public void Memory_is_gigabytes_on_the_known_scale()
    {
        var r = ResourceGauges.Memory((long)(6.1 * (1L << 30)), new(24L << 30, ResourceGauges.MemorySource.WslCap));
        Assert.Equal("6.1 GB", r.Value);
        Assert.Equal(6.1 / 24, r.Fraction!.Value, 3);
        Assert.Contains("WSL's memory limit, 24 GB", r.Note);
        Assert.Equal(1, ResourceGauges.Memory(40L << 30, new(24L << 30, ResourceGauges.MemorySource.Machine)).Fraction);
        Assert.Contains("half the machine's memory, 32 GB", ResourceGauges.Memory(1L << 30, new(32L << 30, ResourceGauges.MemorySource.WslDefault)).Note);
        Assert.Contains("the machine's memory, 64 GB", ResourceGauges.Memory(1L << 30, new(64L << 30, ResourceGauges.MemorySource.Machine)).Note);
    }

    [Fact]
    public void Memory_falls_back_to_the_fixed_scale_and_says_so_when_the_machine_is_unknown()
    {
        var r = ResourceGauges.Memory((long)(6.1 * (1L << 30)));
        Assert.Equal("6.1 GB", r.Value);
        Assert.Equal(6.1 / 8, r.Fraction!.Value, 3);
        Assert.Contains("full at 8 GB", r.Note);
        Assert.Contains("could not be read", r.Note);
        Assert.Equal(1, ResourceGauges.Memory(20L << 30).Fraction);
        Assert.Equal(r.Fraction, ResourceGauges.Memory((long)(6.1 * (1L << 30)), new(0, ResourceGauges.MemorySource.Machine)).Fraction);
    }

    [Fact]
    public void Gpu_says_whether_it_is_the_whole_wsl_or_the_tabs_own()
    {
        var wsl = ResourceGauges.Gpu(0.78, true);
        Assert.Equal(0.78, wsl.Fraction);
        Assert.Equal("78%", wsl.Value);
        Assert.Contains("WSL", wsl.Note);
        var own = ResourceGauges.Gpu(0.55, false);
        Assert.DoesNotContain("WSL", own.Note);
        Assert.Contains("own", own.Note);
    }

    [Fact]
    public void Unknown_values_are_unknown_never_zero()
    {
        foreach (var r in new[] { ResourceGauges.Cpu(null, 8), ResourceGauges.Memory(null), ResourceGauges.Gpu(null, false), ResourceGauges.Gpu(null, true) })
        {
            Assert.Null(r.Fraction);
            Assert.Equal("Unknown", r.Value);
        }
        Assert.Equal(0, ResourceGauges.Gpu(0, false).Fraction);
        Loc.Use("sv");
        Assert.Equal("Okänt", ResourceGauges.Cpu(null, 8).Value);
        Assert.Equal("78 %", ResourceGauges.Gpu(0.78, false).Value);
    }

    [Fact]
    public void Every_performance_string_exists_in_both_languages()
    {
        foreach (var lang in new[] { "sv", "en" })
        {
            Loc.Use(lang);
            foreach (var key in new[] { "", ".cpu", ".memory", ".gpu", ".percent", ".gb", ".unknown", ".unknown.note", ".cpu.note", ".cpu.note.single", ".memory.note", ".memory.note.cap", ".memory.note.default", ".memory.note.machine", ".gpu.wsl",
                ".gpu.own", ".gpu.unknown", ".busiest", ".name", ".hint", ".range", ".range.none" })
                Assert.NotEqual("usage.detail.performance" + key, Loc.Get("usage.detail.performance" + key));
        }
    }

    private static TabViewModel Tab() => new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true }] }).Tabs[0];

    [Fact]
    public void History_grows_with_each_reading_while_the_model_lives_and_keeps_unknown_gaps()
    {
        var tab = Tab();
        var model = new UsageDetailViewModel(new MainViewModel(new AppConfig { Tabs = [] }), tab, showResourceHistory: true) { Cores = 4, MemoryScaleInfo = new(6L << 30, ResourceGauges.MemorySource.WslCap) };
        var gauges = model.Gauges;
        Assert.All(gauges, g => Assert.True(g.IsUnknown));
        tab.SetCpuLevel(CpuLevel.Medium, 1.0, 2L << 30);
        tab.SetCpuLevel(CpuLevel.Medium, 2.0, 3L << 30, gpuShare: 0.5, gpuWholeWsl: true);
        Assert.Equal(3, gauges[0].History.Count);
        Assert.Equal([null, 0.25, 0.5], gauges[0].History);
        Assert.Equal([null, 2.0 / 6, 0.5], gauges[1].History);
        Assert.Equal([null, null, 0.5], gauges[2].History);
        Assert.Equal("50%", gauges[0].Value);
        Assert.Equal("3.0 GB", gauges[1].Value);
        model.Dispose();
        tab.SetCpuLevel(CpuLevel.Low, 0.1);
        Assert.Equal(3, gauges[0].History.Count);
    }

    [Fact]
    public void History_is_capped()
    {
        var g = new ResourceGauge("cpu", "CPU", "ResourceCpuBrush");
        for (var i = 0; i < Sparkline.Capacity + 20; i++) g.Update(new(0.5, "", ""), "");
        Assert.Equal(Sparkline.Capacity, g.History.Count);
    }

    /// <summary>#534: the gauge shows the reading itself, not the status dot's smoothed share, with the last five minutes' low and high.</summary>
    [Fact]
    public void Gauges_show_the_raw_reading_and_the_range_of_the_last_five_minutes()
    {
        var tab = Tab();
        var start = DateTime.UtcNow; // the view drops readings older than 30 minutes by the real clock
        void Poll(int seconds, double cpu, double gb, double? gpu) =>
            tab.ApplyResourcePoll(new(cpu, "dotnet", cpu, (long)(gb * (1L << 30)), gpu is { } g ? new GpuReading(g, false) : null), null, start.AddSeconds(seconds), start.AddSeconds(seconds));
        Poll(0, 4.0, 5, null); // older than five minutes at the end: not in the range
        using var model = new UsageDetailViewModel(new MainViewModel(new AppConfig { Tabs = [] }), tab, showResourceHistory: true) { Cores = 4, MemoryScaleInfo = new(8L << 30, ResourceGauges.MemorySource.WslCap) };
        var (cpu, memory, gpu) = (model.Gauges[0], model.Gauges[1], model.Gauges[2]);
        Assert.Equal("Last 1 min: low 100%, high 100%", cpu.RangeText);
        Assert.Equal("No readings in the last 5 minutes", gpu.RangeText);
        Assert.Null(gpu.Low);
        Poll(100, 0.4, 1, 0.2);
        Poll(220, 3.2, 3, 0.6);
        Poll(310, 1.0, 2, null);
        Assert.Equal("25%", cpu.Value); // smoothed it would still be well above half
        Assert.Equal((0.1, 0.8), (Math.Round(cpu.Low!.Value, 6), Math.Round(cpu.High!.Value, 6)));
        Assert.Equal("Last 4 min: low 10%, high 80%", cpu.RangeText);
        Assert.Equal("2.0 GB", memory.Value);
        Assert.Equal("Last 4 min: low 1.0 GB, high 3.0 GB", memory.RangeText);
        Assert.True(gpu.IsUnknown);
        Assert.Equal((0.2, 0.6), (gpu.Low, gpu.High));
        Assert.Contains(cpu.RangeText, cpu.AccessibleName);
        Assert.Equal(start.AddSeconds(310), cpu.ReadAt);
        // The tab stopped: unknown at once, never the last value.
        tab.ApplyResourcePoll(null, null, start.AddSeconds(312), start.AddSeconds(312));
        Assert.True(cpu.IsUnknown);
    }

    [Fact]
    public void The_arc_glides_to_a_new_reading_and_then_rests()
    {
        var was = ResourceRing.Animate;
        try
        {
            UiSession.Run(() =>
            {
                ResourceRing.Animate = true;
                var now = TimeSpan.Zero;
                var ring = new ResourceRing { Now = () => now, Fraction = 0.2 };
                var window = new Window { Width = 200, Height = 200, Content = ring };
                window.Show();
                try
                {
                    Assert.Equal(0, ring.Shown); // runs up from zero when the page opens
                    now = ResourceRing.Glide;
                    Assert.Equal(0.2, ring.Shown, 6);
                    Assert.False(ring.Moving);
                    ring.Fraction = 0.8;
                    ring.ReadAt = DateTime.UtcNow;
                    Assert.True(ring.Moving);
                    Assert.Equal(0.2, ring.Shown, 6);
                    now += ResourceRing.Glide / 2;
                    Assert.InRange(ring.Shown, 0.5, 0.79);
                    now += ResourceRing.Ripple;
                    Assert.Equal(0.8, ring.Shown, 6);
                    Assert.False(ring.Moving);
                    ResourceRing.Animate = false;
                    ring.Fraction = 0.3;
                    ring.ReadAt = DateTime.UtcNow.AddSeconds(2);
                    Assert.Equal(0.3, ring.Shown, 6);
                    Assert.False(ring.Moving);
                    ResourceRing.Animate = true;
                    ring.IsVisible = false;
                    ring.Fraction = 0.9;
                    Assert.Equal(0.9, ring.Shown, 6);
                    Assert.False(ring.Moving);
                }
                finally { window.Close(); }
            });
        }
        finally { ResourceRing.Animate = was; }
        Assert.Equal(135, ResourceRing.AngleOf(-1));
        Assert.Equal(270, ResourceRing.AngleOf(0.5));
        Assert.Equal(405, ResourceRing.AngleOf(2));
    }

    /// <summary>#542: three boxes of one size, with the ring in the middle of each, in a wide and in the narrowest window.</summary>
    [Theory]
    [InlineData(1800)]
    [InlineData(844)]
    public void Each_gauge_is_centred_in_a_box_of_its_own(int width) => UiSession.Run(() =>
    {
        var tab = Tab();
        tab.SetCpuLevel(CpuLevel.High, 2.8, 5L << 30, memoryHigh: true, gpuShare: 0.7, gpuHigh: true, gpuWholeWsl: true);
        using var model = new UsageDetailViewModel(new MainViewModel(new AppConfig { Tabs = [] }), tab, showResourceHistory: true);
        var view = new UsageDetailView { DataContext = model };
        var window = new Window { Width = width, Height = 900, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var boxes = view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("gauge-box")).ToList();
            Assert.Equal(3, boxes.Count);
            Assert.All(boxes, b => Assert.Equal(boxes[0].Bounds.Height, b.Bounds.Height, 1));
            Assert.All(boxes, b => Assert.Equal(boxes[0].Bounds.Width, b.Bounds.Width, 1.5));
            foreach (var box in boxes)
            {
                var ring = box.GetVisualDescendants().OfType<ResourceRing>().Single();
                Assert.Equal(box.Bounds.Width / 2, ring.TranslatePoint(new(ring.Bounds.Width / 2, 0), box)!.Value.X, 1.0);
            }
            Assert.Single(boxes.Select(b => Math.Round(b.GetVisualDescendants().OfType<Sparkline>().Single().TranslatePoint(default, window)!.Value.Y)).Distinct());
        }
        finally { window.Close(); }
    });

    [Fact]
    public void The_view_shows_three_rings_in_the_arc_colours()
    {
        var found = UiSession.Run(() =>
        {
            Loc.Use("en");
            var tab = Tab();
            tab.SetCpuLevel(CpuLevel.High, 2.8, 5L << 30, memoryHigh: true, gpuShare: 0.7, gpuHigh: true, gpuWholeWsl: true);
            var model = new UsageDetailViewModel(new MainViewModel(new AppConfig { Tabs = [] }), tab, showResourceHistory: true) { MemoryScaleInfo = null };
            var view = new UsageDetailView { DataContext = model };
            var window = new Window { Width = 900, Height = 900, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                return (view.GetVisualDescendants().OfType<ResourceRing>().Select(r => r.BrushKey).ToList(),
                    view.GetVisualDescendants().OfType<Sparkline>().Count(),
                    // #534: above the graphs and in view without scrolling.
                    view.GetVisualDescendants().OfType<ResourceRing>().Max(r => r.TranslatePoint(new(0, r.Bounds.Height), window)!.Value.Y),
                    view.GetVisualDescendants().OfType<ResourceHistogram>().Min(h => h.TranslatePoint(default, window)!.Value.Y));
            }
            finally { window.Close(); }
        });
        Assert.Equal(["ResourceCpuBrush", "ResourceMemoryBrush", "ResourceGpuBrush"], found.Item1);
        Assert.Equal(3, found.Item2);
        Assert.True(found.Item3 < found.Item4);
        Assert.True(found.Item3 < 500);
    }
}
