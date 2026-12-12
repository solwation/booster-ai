using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#509, #510: hovering the status dot shows only performance, hovering the usage meters only usage, on the main page and in the panes.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class PeekPartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-peekpart-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;
    private readonly bool _focus = TerminalFocus.Supported, _hider = TerminalHider.Supported;

    public PeekPartTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
        TerminalFocus.Supported = true;
        TerminalHider.Supported = false;
    }

    public void Dispose()
    {
        Loc.Use(_language);
        (TerminalFocus.Supported, TerminalHider.Supported) = (_focus, _hider);
        TestFolder.Delete(_root);
    }

    private static MainViewModel Sample(string layout = TerminalLayout.SingleId)
    {
        var vm = new MainViewModel(new AppConfig
        {
            ShowWsl = true, Notifications = false, TerminalLayout = layout,
            Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }, new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true }],
        });
        vm.ShowNotification = (_, _, _) => { };
        vm.ShowSampleLimitsForAll();
        for (var i = 0; i < vm.Tabs.Count; i++)
        {
            var tab = vm.Tabs[i];
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + (i + 1));
            tab.SetState(TabState.Running, null, activity: Activity.Working);
            var now = DateTime.UtcNow;
            GpuReading? gpu = i == 0 ? null : new GpuReading(0.25, WholeWsl: true);
            tab.ApplyResourcePoll(new(i + 1, "compiler", i + 1, 1L << 30, gpu), gpu, now.AddMinutes(-2), now);
            tab.SetCpuLevel(CpuLevel.High, 2.8, 1024L * 1024 * 1024);
        }
        return vm;
    }

    private static bool Shows(StatusPeekView view, string name) => view.FindControl<Control>(name)!.IsVisible;

    private static void AssertPerformanceOnly(StatusPeekView view)
    {
        Assert.Equal(PeekPart.Performance, view.Part);
        Assert.True(Shows(view, "PeekStatusChip"));
        Assert.True(Shows(view, "PeekLoadBar"));
        Assert.True(Shows(view, "PeekResourceBlock"));
        var charts = view.GetVisualDescendants().OfType<ResourceHistogram>().Select(chart => chart.Data!).ToArray();
        var atlas = ((TabViewModel)view.DataContext!).Name == "Atlas";
        Assert.Equal(atlas ? new[] { "cpu", "memory" } : ["cpu", "memory", "wsl"], charts.Select(chart => chart.Key));
        Assert.Equal(atlas ? 100d : 200d, charts[0].Peaks.Max());
        Assert.Equal(TimeSpan.FromMinutes(5), charts[0].End - charts[0].Start);
        Assert.Contains(null, charts[0].Peaks);
        foreach (var usage in new[] { "PeekAgentRow", "PeekLimitsBlock", "PeekUsageBlock", "PeekUsagePendingText", "PeekLimitMissingText", "PeekPartMissingText" })
            Assert.False(Shows(view, usage), usage);
    }

    private static void AssertUsageOnly(StatusPeekView view)
    {
        Assert.Equal(PeekPart.Usage, view.Part);
        Assert.True(Shows(view, "PeekAgentRow"));
        Assert.True(Shows(view, "PeekLimitsBlock"));
        foreach (var performance in new[] { "PeekStatusChip", "PeekLoadBar", "PeekResourceBlock", "ProblemRow", "PeekPartMissingText" })
            Assert.False(Shows(view, performance), performance);
    }

    /// <summary>The preview a pointer resting on <paramref name="target"/> opens.</summary>
    private static StatusPeekView Open(Control target)
    {
        ToolTip.SetIsOpen(target, true);
        Dispatcher.UIThread.RunJobs();
        var view = Assert.IsType<StatusPeekView>(Assert.IsType<ToolTip>(ToolTip.GetTip(target)).Content);
        Assert.IsType<TabViewModel>(view.DataContext);
        return view;
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
    }

    [Fact]
    public void TheMainPagesColumnsPreviewOnlyTheirOwnPart() => UiSession.Run(() =>
    {
        var vm = Sample();
        var window = new MainWindow(vm) { Width = 1400, Height = 800 };
        window.Show();
        try
        {
            Settle(window);
            foreach (var tab in vm.Tabs)
            {
                var cells = window.GetVisualDescendants().OfType<StatusPeekButton>().Where(b => b.DataContext == tab && b.IsEffectivelyVisible).ToList();
                var status = cells.Single(b => !b.Classes.Contains("usage-cell"));
                var performance = Open(status);
                AssertPerformanceOnly(performance);
                var cpu = performance.GetVisualDescendants().OfType<ResourceHistogram>().First();
                cpu.SetHover(0.5);
                var now = DateTime.UtcNow;
                tab.ApplyResourcePoll(new(9, "compiler", 9, 1L << 30, null), null, now, now);
                Dispatcher.UIThread.RunJobs();
                Assert.Same(cpu, performance.GetVisualDescendants().OfType<ResourceHistogram>().First());
                Assert.Equal(900d, cpu.Data!.Peaks.Max());
                Assert.NotNull(cpu.HoverIndex);
                var memory = performance.GetVisualDescendants().OfType<ResourceHistogram>().Single(chart => chart.Data?.Key == "memory");
                cpu.SetHover(1);
                Assert.Equal(cpu.Data.Peaks.Count - 1, memory.LinkedBucket);
                Assert.Empty(memory.HoverText);
                ToolTip.SetIsOpen(status, false);
                Dispatcher.UIThread.RunJobs();
                Assert.Null(cpu.HoverIndex);
                Assert.Null(memory.LinkedBucket);
                var usage = cells.Single(b => b.Classes.Contains("usage-cell"));
                AssertUsageOnly(Open(usage));
                ToolTip.SetIsOpen(usage, false);
                var box = window.GetVisualDescendants().OfType<ComboBox>().Single(b => b.Classes.Contains("agent-choice") && b.DataContext == tab);
                AssertUsageOnly(Open((Control)box.GetVisualParent()!));
                ToolTip.SetIsOpen((Control)box.GetVisualParent()!, false);
            }
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(TerminalLayout.SingleId, 1)]
    [InlineData(TerminalLayout.SplitHId, 2)]
    public void ThePanesHeadersPreviewOnlyTheirOwnPart(string layout, int panes) => UiSession.Run(() =>
    {
        var vm = Sample(layout);
        var window = new MainWindow(vm) { Width = 1900, Height = 900 };
        window.Show();
        try
        {
            Settle(window);
            window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            var views = window.TerminalViewControl.PaneViews.Where(p => p.Model?.Tab is not null).ToList();
            Assert.Equal(panes, views.Count);
            foreach (var pane in views)
            {
                foreach (var (name, check) in new (string, Action<StatusPeekView>)[] { ("StatusDotHost", AssertPerformanceOnly), ("UsageCell", AssertUsageOnly) })
                {
                    var target = pane.FindControl<StatusPeekButton>(name)!;
                    var view = Open(target);
                    Assert.Same(pane.Model!.Tab, view.DataContext);
                    check(view);
                    ToolTip.SetIsOpen(target, false);
                }
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void TheClickablePopupStillShowsEverythingAndAnEmptyPartSaysSo() => UiSession.Run(() =>
    {
        var tab = Sample().Tabs[0];
        var all = new StatusPeekView { DataContext = tab, ShowsActions = true };
        foreach (var name in new[] { "PeekStatusChip", "PeekLoadBar", "PeekAgentRow", "PeekLimitsBlock" }) Assert.True(Shows(all, name), name);
        Assert.Equal(tab.PeekHeader, AutomationProperties.GetName(all.FindControl<Control>("PeekHeaderGrid")!));

        var performance = new StatusPeekView { DataContext = tab, Part = PeekPart.Performance };
        string Line() => performance.FindControl<TextBlock>("PeekLoadText")!.Text!;
        tab.SetCpuLevel(CpuLevel.Low, 0.15, 1L << 29, gpuShare: 0.1); // nothing heavy: every reading shows anyway, live
        Assert.Equal("Belastning: låg · CPU 15 % av en kärna, minne 0,5 GB, GPU 10 %", Line());
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Equal("CPU 15 % av en kärna, minne 0,5 GB, GPU 10 %", Line());
        tab.SetCpuLevel(null, null);
        Assert.False(Shows(performance, "PeekLoadBar"));
        Assert.Equal(Loc.Get("peek.performance.missing"), performance.FindControl<TextBlock>("PeekPartMissingText")!.Text);

        var shell = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Cirrus", Directory = "/srv/cirrus", Llm = "aider" }] }).Tabs[0];
        var usage = new StatusPeekView { DataContext = shell, Part = PeekPart.Usage };
        Assert.Equal(Loc.Get("peek.usage.missing"), usage.FindControl<TextBlock>("PeekPartMissingText")!.Text);
        Assert.True(Shows(usage, "PeekPartMissingText"));
    });
}
