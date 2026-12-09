using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #434: Start, Close all and Restart all must not move while the bottom-left status line changes, or a click whose press
/// and release straddle the change lands outside the button and is lost (it then takes a second click).
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class BottomActionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-bottomactions-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public BottomActionsTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static Rect Bounds(Window window, Control control) =>
        new(control.TranslatePoint(new Point(0, 0), window) ?? default, control.Bounds.Size);

    [Fact]
    public void TheBottomButtonsKeepTheirPlaceWhenTheStatusLineChanges()
    {
        UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig
            {
                Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }, new() { Name = "Boreal", Directory = "/srv/boreal", Enabled = true }],
            });
            var window = new MainWindow(vm) { Width = 1100, Height = 720 };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var launch = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "LaunchButton");
                var close = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("main-action") && b.IsVisible && b.Content is string);
                var before = Bounds(window, launch);
                var closeBefore = Bounds(window, close);

                // A long acknowledgement wraps to several lines beside the buttons.
                vm.ShowStatus(string.Join(" ", Enumerable.Repeat("Fliken Atlas startades om och fortsätter där den slutade.", 4)));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Equal(before, Bounds(window, launch));
                Assert.Equal(closeBefore, Bounds(window, close));

                vm.ShowStatus("");
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Equal(before, Bounds(window, launch));
            }
            finally { window.Close(); }
        });
    }
}
