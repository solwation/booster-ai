using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#730: the terminal shares the window's zoom gestures and transient indicator.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewZoomControlTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview-zoom").FullName;
    private readonly string _language = Loc.Language;

    public TerminalViewZoomControlTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("en");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TerminalZoomKeepsFocusAndUpdatesOneBadge(bool single) => UiSession.Run(() =>
    {
        var vm = new MainViewModel(new AppConfig
        {
            TerminalLayout = single ? TerminalLayout.SingleId : TerminalLayout.Grid2x2Id,
            Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true }],
        });
        var tab = vm.Tabs[0];
        tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        var window = new MainWindow(vm) { Width = 1800, Height = 1000 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var workspace = window.FindControl<Panel>("Workspace")!;
            Assert.Equal(new Size(1788, 988), workspace.Bounds.Size);
            var expected = new Size(1788, 972);
            Assert.Equal(expected, window.TerminalViewControl.AvailableSize());
            window.OpenTerminalView(tab);
            if (!single) vm.ShowSampleMonitor(compact: true);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var view = window.TerminalViewControl;
            Assert.Equal(expected, view.Bounds.Size);
            Assert.Null(view.FindControl<StackPanel>("TerminalZoomControl"));
            Assert.Equal(single ? 1 : 4, view.PaneViews.Count);
            var focus = window.FocusManager!.GetFocusedElement();
            Assert.NotNull(focus);
            var badge = window.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "ZoomBadge");
            Assert.False(badge.IsVisible);
            var at = new Point(200, 200);
            window.MouseWheel(at, new Vector(0, -1));
            Assert.False(badge.IsVisible);
            window.MouseWheel(at, new Vector(0, 1), RawInputModifiers.Control);
            Assert.True(badge.IsEffectivelyVisible);
            var label = Assert.IsType<TextBlock>(badge.Child);
            Assert.Equal("110 %", label.Text);
            window.MouseWheel(at, new Vector(0, -0.5), RawInputModifiers.Control);
            Assert.Equal("110 %", label.Text);
            window.MouseWheel(at, new Vector(0, -0.5), RawInputModifiers.Control);
            Assert.Equal("100 %", label.Text);
            window.KeyPress(Key.Subtract, RawInputModifiers.Control, PhysicalKey.NumPadSubtract, null);
            Assert.Equal("90 %", label.Text);
            window.KeyPress(Key.D0, RawInputModifiers.Control, PhysicalKey.Digit0, null);
            Assert.Equal("100 %", label.Text);
            Assert.Same(focus, window.FocusManager.GetFocusedElement());
            Assert.Equal(!single, vm.ShowMonitorStrip);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void TwoTouchPointsCanZoomOverTheTerminal() => UiSession.Run(() =>
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas" }] });
        var tab = vm.Tabs[0];
        tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
        tab.SetState(TabState.Running, null);
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            window.OpenTerminalView(tab);
            Dispatcher.UIThread.RunJobs();
            var canvas = window.TerminalViewControl.TerminalCanvas;
            void Pinch(int initial, int moved, int expected)
            {
                using var first = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, true);
                using var second = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, false);
                var down = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
                canvas.RaiseEvent(new PointerPressedEventArgs(canvas, first, window, new Point(100, 200), 1, down, KeyModifiers.None));
                canvas.RaiseEvent(new PointerPressedEventArgs(canvas, second, window, new Point(100 + initial, 200), 2, down, KeyModifiers.None));
                Assert.Same(window, second.Captured);
                var move = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other);
                for (var i = 0; i < 2; i++)
                {
                    window.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, window, second, window,
                        new Point(100 + moved, 200), 3, move, KeyModifiers.None));
                    Assert.Equal(expected, vm.MainZoomPercent);
                }
                var up = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
                window.RaiseEvent(new PointerReleasedEventArgs(window, second, window, new Point(100 + moved, 200),
                    4, up, KeyModifiers.None, MouseButton.Left));
                Assert.Null(first.Captured);
                Assert.Null(second.Captured);
            }
            Pinch(100, 150, 150);
            Pinch(200, 100, 75);
            Pinch(200, 10, 50);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ZoomBadgeTimerHidesTheBadgeAndStops() => UiSession.Run(() =>
    {
        var vm = new MainViewModel(new AppConfig());
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            window.ShowZoomBadge(forScreenshot: true);
            Assert.False(window.ZoomBadgeTimerRunning);
            // Real input always replaces the still preview with a timed indicator.
            window.KeyPress(Key.Add, RawInputModifiers.Control, PhysicalKey.NumPadAdd, null);
            var badge = window.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "ZoomBadge");
            Assert.True(badge.IsVisible);
            Assert.True(window.ZoomBadgeTimerRunning);
            window.HideZoomBadge();  // Invoke the timer tick directly on the headless dispatcher.
            Assert.False(window.ZoomBadgeTimerRunning);
            Assert.False(badge.IsVisible);
        }
        finally { window.Close(); }
    });
}
