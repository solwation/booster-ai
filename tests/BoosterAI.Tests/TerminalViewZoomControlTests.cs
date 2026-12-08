using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The window zoom control (− 100 % +) in the terminal view's multi-pane header (#413):
/// sits right after the layout title (e.g. "4 panes (2×2)") and drives the same <see cref="MainViewModel"/> zoom level as the main page.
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

    [Fact]
    public void MultiPaneHeaderShowsZoomControlAfterLayoutTitleAndControlsWindowZoom()
    {
        var (visible, indexOrder, initialText, afterIn, afterInText, afterReset, afterOut) = UiSession.Run(() =>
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
                var view = window.TerminalViewControl;
                var header = view.FindControl<StackPanel>("MultiHeader")!;
                var title = view.FindControl<TextBlock>("MultiLayoutTitle")!;
                var zoom = view.FindControl<StackPanel>("TerminalZoomControl")!;
                var text = view.FindControl<TextBlock>("TerminalZoomText")!;
                var zoomIn = view.FindControl<Button>("TerminalZoomInButton")!;
                var zoomReset = view.FindControl<Button>("TerminalZoomResetButton")!;
                var zoomOut = view.FindControl<Button>("TerminalZoomOutButton")!;

                var vis = header.IsVisible && zoom.IsVisible;
                var order = header.Children.IndexOf(title) < header.Children.IndexOf(zoom);
                var init = text.Text;

                Click(zoomIn);
                var pIn = vm.MainZoomPercent;
                var tIn = text.Text;

                Click(zoomReset);
                var pReset = vm.MainZoomPercent;

                Click(zoomOut);
                var pOut = vm.MainZoomPercent;

                return (vis, order, init, pIn, tIn, pReset, pOut);
            }
            finally { window.Close(); }
        });

        Assert.True(visible);
        Assert.True(indexOrder);
        Assert.Equal("100 %", initialText);
        Assert.True(afterIn > 100);
        Assert.Equal($"{afterIn} %", afterInText);
        Assert.Equal(100, afterReset);
        Assert.True(afterOut < 100);
    }
}
