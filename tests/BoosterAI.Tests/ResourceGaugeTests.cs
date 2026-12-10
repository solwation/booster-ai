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
                ".gpu.own", ".gpu.unknown", ".busiest", ".name", ".hint" })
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
                    view.GetVisualDescendants().OfType<Sparkline>().Count());
            }
            finally { window.Close(); }
        });
        Assert.Equal(["ResourceCpuBrush", "ResourceMemoryBrush", "ResourceGpuBrush"], found.Item1);
        Assert.Equal(3, found.Item2);
    }
}
