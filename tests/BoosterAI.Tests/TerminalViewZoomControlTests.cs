using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The window zoom control (− 100 % +) in the terminal view's title row (#413, #418; also in 1-pane mode since #438):
/// sits horizontally centred in the top bar (between the Back button on the left and the layout/help controls on the right)
/// and drives the same <see cref="MainViewModel"/> zoom level as the main page.
/// </summary>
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

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static Rect BoundsIn(Control control, Visual ancestor)
    {
        var origin = control.TranslatePoint(new Point(0, 0), ancestor) ?? default;
        return new Rect(origin, control.Bounds.Size);
    }

    [Fact]
    public void MultiPaneHeaderCentersZoomControlInTopRowAndControlsWindowZoom()
    {
        var (visible, centered, noOverlap, singleShown, initialText, afterIn, afterInText, afterReset, afterOut) = UiSession.Run(() =>
        {
            var vm = new MainViewModel(new AppConfig
            {
                TerminalLayout = "split-h",
                Tabs =
                [
                    new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true },
                    new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
                ],
            });
            foreach (var tab in vm.Tabs)
            {
                tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Name);
                tab.LaunchedAs = tab.ToConfig(forLaunch: true);
                tab.SetState(TabState.Running, null, activity: Activity.Idle);
            }

            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var view = window.TerminalViewControl;
                var topRow = view.FindControl<Grid>("TopRow")!;
                var back = view.FindControl<Button>("BackButton")!;
                Assert.Null(view.FindControl<TextBlock>("LayoutTitle"));
                Assert.Null(view.FindControl<TextBlock>("AdaptedNote"));
                var zoom = view.FindControl<StackPanel>("TerminalZoomControl")!;
                var rightControls = view.FindControl<StackPanel>("TopRightControls")!;
                var text = view.FindControl<TextBlock>("TerminalZoomText")!;
                var zoomIn = view.FindControl<Button>("TerminalZoomInButton")!;
                var zoomReset = view.FindControl<Button>("TerminalZoomResetButton")!;
                var zoomOut = view.FindControl<Button>("TerminalZoomOutButton")!;

                var vis = back.IsVisible && zoom.IsVisible;
                var titleRect = BoundsIn(back, topRow);
                var zoomRect = BoundsIn(zoom, topRow);
                var rightRect = BoundsIn(rightControls, topRow);
                var isCentered = zoomRect.Width > 0 && Math.Abs(zoomRect.Center.X - topRow.Bounds.Width / 2.0) <= 1.0;
                var clearOfNeighbours = titleRect.Right < zoomRect.Left && zoomRect.Right < rightRect.Left;
                var init = text.Text;

                Click(zoomIn);
                var pIn = vm.MainZoomPercent;
                var tIn = text.Text;

                Click(zoomReset);
                var pReset = vm.MainZoomPercent;

                Click(zoomOut);
                var pOut = vm.MainZoomPercent;

                // #438: 1-pane mode keeps the same title row: Back button and centred zoom control.
                window.SetTerminalLayout(TerminalLayout.SingleId);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var shownInSingle = zoom.IsVisible && back.IsVisible
                    && Math.Abs(BoundsIn(zoom, topRow).Center.X - topRow.Bounds.Width / 2.0) <= 1.0;

                return (vis, isCentered, clearOfNeighbours, shownInSingle, init, pIn, tIn, pReset, pOut);
            }
            finally { window.Close(); }
        });

        Assert.True(visible);
        Assert.True(centered);
        Assert.True(noOverlap);
        Assert.True(singleShown);
        Assert.Equal("100 %", initialText);
        Assert.True(afterIn > 100);
        Assert.Equal($"{afterIn} %", afterInText);
        Assert.Equal(100, afterReset);
        Assert.True(afterOut < 100);
    }
}
