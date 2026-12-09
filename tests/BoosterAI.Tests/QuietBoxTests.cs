using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#317, #406, #407: the main list's Agent, Model and Start command boxes, multi-pane terminal headers' tab switchers and the terminal view's agent/model buttons show only their value at rest; the frame and chevron appear on hover, focus and while open.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class QuietBoxTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-quiet-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;
    private readonly bool _focus = TerminalFocus.Supported, _hider = TerminalHider.Supported;

    public QuietBoxTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TerminalFocus.Supported = _focus;
        TerminalHider.Supported = _hider;
        TestFolder.Delete(_root);
    }

    [Fact]
    public void RowBoxesAreQuietAndOnlyTheirFrameAndChevronAppearWithoutMovingTheValue()
    {
        var r = UiSession.Run(() =>
        {
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "claude" }] });
            vm.ShowSampleCommands();
            var window = new MainWindow(vm) { Width = 1400, Height = 700 };
            window.Show();
            void Pump() { for (var i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Thread.Sleep(60); } }
            Pump();
            try
            {
                var boxes = window.GetVisualDescendants().OfType<ComboBox>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("field")).ToList();
                var quiet = boxes.Select(b => b.Classes.Contains("quiet")).ToList();
                var box = boxes.First(b => b.Classes.Contains("agent-choice"));
                var content = box.GetVisualDescendants().OfType<ContentControl>().Single(c => c.Name == "ContentPresenter");
                var frame = box.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Background");
                var glyph = box.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.TemplatedControl>().Single(g => g.Name == "DropDownGlyph");
                double X() => content.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var (x0, f0, g0) = (X(), frame.Opacity, glyph.Opacity);
                box.Classes.Add("hot");
                Pump();
                
                Pump();
                var (x1, f1, g1) = (X(), frame.Opacity, glyph.Opacity);
                return (quiet, x0, f0, g0, x1, f1, g1);
            }
            finally { window.Close(); }
        });
        Assert.Equal(3, r.quiet.Count);
        Assert.All(r.quiet, Assert.True);
        Assert.Equal(0, r.f0);
        Assert.Equal(0, r.g0);
        Assert.True(r.f1 > 0, "the frame starts to appear on hover");
        Assert.True(r.g1 > 0, "the chevron starts to appear on hover");
        Assert.Equal(r.x0, r.x1, 0.01);
    }

    [Fact]
    public void MultiPaneTabSwitcherIsQuietWhenOccupiedAndKeepsFrameWhenEmpty()
    {
        var r = UiSession.Run(() =>
        {
            TerminalFocus.Supported = true;
            TerminalHider.Supported = true;
            var session = TabSession.Open(Path.Combine(_root, "session"));
            foreach (var (id, output) in new[] { ("tab1", "atlas"), ("tab2", "boreal") })
            {
                File.WriteAllText(Path.Combine(session.Directory, id + ".log"), "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
                File.WriteAllText(Path.Combine(session.Directory, TabMirror.ScreenFile(id)),
                    new MirrorHeader("s-" + id, 0, 80, 24, false, null, 0).Format() + output);
            }
            var vm = new MainViewModel(new AppConfig
            {
                ShowWsl = false,
                TerminalLayout = TerminalLayout.ThreeId,
                Notifications = false,
                Tabs =
                [
                    new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true },
                    new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
                ],
            });
            vm.ShowNotification = (_, _, _) => { };
            vm.TerminalHider.Find = _ => 0;
            for (var i = 0; i < vm.Tabs.Count; i++)
            {
                var t = vm.Tabs[i];
                t.LaunchedAs = t.ToConfig(forLaunch: true);
                t.Session = session;
                t.Track = session.Track("tab" + (i + 1));
                t.SetState(TabState.Running, null, activity: Activity.Idle);
            }

            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            void Pump() { for (var i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Thread.Sleep(60); } }
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Pump();
                var panes = window.TerminalViewControl.PaneViews;
                var paneCount = panes.Count;
                var occupiedBox = panes[0].GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "TabSwitch");
                var emptyBox = panes[2].GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "TabSwitch");
                var occupiedQuiet = occupiedBox.Classes.Contains("quiet");
                var emptyQuiet = emptyBox.Classes.Contains("quiet");

                var content = occupiedBox.GetVisualDescendants().OfType<ContentControl>().Single(c => c.Name == "ContentPresenter");
                var frame = occupiedBox.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Background");
                var glyph = occupiedBox.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.TemplatedControl>().Single(g => g.Name == "DropDownGlyph");
                var emptyFrame = emptyBox.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Background");
                var emptyGlyph = emptyBox.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.TemplatedControl>().Single(g => g.Name == "DropDownGlyph");

                double X() => content.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var (x0, f0, g0) = (X(), frame.Opacity, glyph.Opacity);
                var (ef0, eg0) = (emptyFrame.Opacity, emptyGlyph.Opacity);

                occupiedBox.Classes.Add("hot");
                Pump();
                var (xHover, fHover, gHover) = (X(), frame.Opacity, glyph.Opacity);

                occupiedBox.Classes.Remove("hot");
                occupiedBox.Classes.Add("kbd");
                Pump();
                var (xFocus, fFocus, gFocus, focusBorder) = (X(), frame.Opacity, glyph.Opacity, frame.BorderThickness);

                // #438: the 1-pane view's tab switcher is its pane's, quiet at rest like a multi-pane pane's.
                window.SetTerminalLayout(TerminalLayout.SingleId);
                Pump();
                var singleBox = window.TerminalViewControl.GetVisualDescendants().OfType<ComboBox>()
                    .First(c => c.Name == "TabSwitch" && c.IsEffectivelyVisible);
                var singleQuiet = singleBox.Classes.Contains("quiet");

                return (paneCount, occupiedQuiet, emptyQuiet, x0, f0, g0, ef0, eg0, xHover, fHover, gHover, xFocus, fFocus, gFocus, focusBorder, singleQuiet);
            }
            finally { window.Close(); }
        });

        Assert.Equal(3, r.paneCount);
        Assert.True(r.occupiedQuiet, "an occupied pane tab switcher is quiet at rest");
        Assert.False(r.emptyQuiet, "an empty pane keeps the dropdown frame visible");
        Assert.Equal(0, r.f0);
        Assert.Equal(0, r.g0);
        Assert.Equal(1, r.ef0);
        Assert.Equal(1, r.eg0);
        Assert.True(r.fHover > 0, "the frame appears on hover");
        Assert.True(r.gHover > 0, "the chevron appears on hover");
        Assert.Equal(r.x0, r.xHover, 0.01);
        Assert.True(r.fFocus > 0, "the frame appears on keyboard focus");
        Assert.True(r.gFocus > 0, "the chevron appears on keyboard focus");
        Assert.Equal(new Thickness(2), r.focusBorder);
        Assert.Equal(r.x0, r.xFocus, 0.01);
        Assert.True(r.singleQuiet, "the 1-pane tab switcher is quiet like a pane's (#438)");
    }

    [Fact]
    public void TerminalAgentButtonIsQuietInSingleAndMultiPaneModes()
    {
        static (bool quiet, double x0, double f0, double c0, double xHover, double fHover, double cHover,
            double xFocus, double fFocus, double cFocus, Thickness focusBorder,
            bool openClass, double xOpen, double fOpen, double cOpen, bool closedClass)
            Probe(Window window, Button button, Action openMenu, Action pump)
        {
            var quiet = button.Classes.Contains("quiet");
            var content = button.GetVisualDescendants().OfType<ContentPresenter>().Single(c => c.Name == "PART_ContentPresenter");
            var frame = button.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Background");
            var chevron = button.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(p => p.Name == "AgentChevron");
            double X() => content.TranslatePoint(new Point(0, 0), window)!.Value.X;

            var (x0, f0, c0) = (X(), frame.Opacity, chevron.Opacity);

            button.Classes.Add("hot");
            pump();
            var (xHover, fHover, cHover) = (X(), frame.Opacity, chevron.Opacity);

            button.Classes.Remove("hot");
            button.Classes.Add("kbd");
            pump();
            var (xFocus, fFocus, cFocus, focusBorder) = (X(), frame.Opacity, chevron.Opacity, frame.BorderThickness);

            button.Classes.Remove("kbd");
            pump();
            openMenu();
            pump();
            var (openClass, xOpen, fOpen, cOpen) = (button.Classes.Contains("open"), X(), frame.Opacity, chevron.Opacity);

            button.Flyout?.Hide();
            pump();
            var closedClass = button.Classes.Contains("open");

            return (quiet, x0, f0, c0, xHover, fHover, cHover, xFocus, fFocus, cFocus, focusBorder, openClass, xOpen, fOpen, cOpen, closedClass);
        }

        var (single, multi) = UiSession.Run(() =>
        {
            TerminalFocus.Supported = true;
            TerminalHider.Supported = true;
            var session = TabSession.Open(Path.Combine(_root, "session-agent"));
            foreach (var (id, output) in new[] { ("tab1", "atlas"), ("tab2", "boreal") })
            {
                File.WriteAllText(Path.Combine(session.Directory, id + ".log"), "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
                File.WriteAllText(Path.Combine(session.Directory, TabMirror.ScreenFile(id)),
                    new MirrorHeader("s-" + id, 0, 80, 24, false, null, 0).Format() + output);
            }
            var vm = new MainViewModel(new AppConfig
            {
                ShowWsl = false,
                TerminalLayout = TerminalLayout.SingleId,
                Notifications = false,
                Tabs =
                [
                    new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5", Enabled = true },
                    new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
                ],
            });
            vm.ShowNotification = (_, _, _) => { };
            vm.TerminalHider.Find = _ => 0;
            for (var i = 0; i < vm.Tabs.Count; i++)
            {
                var t = vm.Tabs[i];
                t.LaunchedAs = t.ToConfig(forLaunch: true);
                t.Session = session;
                t.Track = session.Track("tab" + (i + 1));
                t.SetState(TabState.Running, null, activity: Activity.Idle);
            }

            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            void Pump() { for (var i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Thread.Sleep(60); } }
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Pump();
                var singleBtn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("AgentButton")!;
                var s = Probe(window, singleBtn, () => window.TerminalViewControl.OpenAgentMenu(), Pump);

                window.SetTerminalLayout(TerminalLayout.SplitHId);
                Pump();
                var pane = window.TerminalViewControl.PaneViews[0];
                var paneBtn = pane.FindControl<Button>("AgentButton")!;
                var m = Probe(window, paneBtn, () => pane.OpenAgentMenu(), Pump);
                return (s, m);
            }
            finally { window.Close(); }
        });

        foreach (var (mode, r) in new[] { ("1-pane", single), ("multi-pane", multi) })
        {
            Assert.True(r.quiet, $"{mode}: AgentButton has quiet class");
            Assert.Equal(0, r.f0);
            Assert.Equal(0, r.c0);
            Assert.True(r.fHover > 0, $"{mode}: frame appears on hover");
            Assert.True(r.cHover > 0, $"{mode}: chevron appears on hover");
            Assert.Equal(r.x0, r.xHover, 0.01);
            Assert.True(r.fFocus > 0, $"{mode}: frame appears on keyboard focus");
            Assert.True(r.cFocus > 0, $"{mode}: chevron appears on keyboard focus");
            Assert.Equal(new Thickness(2), r.focusBorder);
            Assert.Equal(r.x0, r.xFocus, 0.01);
            Assert.True(r.openClass, $"{mode}: open class set while menu is open");
            Assert.True(r.fOpen > 0, $"{mode}: frame stays visible while menu is open");
            Assert.True(r.cOpen > 0, $"{mode}: chevron stays visible while menu is open");
            Assert.Equal(r.x0, r.xOpen, 0.01);
            Assert.False(r.closedClass, $"{mode}: open class cleared when menu closes");
        }
    }
}
