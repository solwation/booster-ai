using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The start page's keyboard shortcut hints (#533): which one shows when, the room it uses, the setting and the moving colours.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ShortcutHintTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-hints").FullName;
    private readonly string _language = Loc.Language;

    public ShortcutHintTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    [Fact]
    public void HintsTakeTurnsAndTheConsolesHintNeedsATerminal()
    {
        var hints = new ShortcutHints();
        var t = new DateTime(2026, 12, 14, 8, 0, 0, DateTimeKind.Utc);
        Assert.True(hints.Step(true, t));
        Assert.Equal(ShortcutHints.Consoles, hints.Current);
        Assert.False(hints.Step(true, t.AddSeconds(2)));
        Assert.True(hints.Step(true, t + ShortcutHints.SweepEvery));
        Assert.Equal(ShortcutHints.Consoles, hints.Current);
        Assert.True(hints.Step(true, t + ShortcutHints.ShowTime));
        Assert.Equal(ShortcutHints.FullScreen, hints.Current);
        Assert.True(hints.Step(true, t + 2 * ShortcutHints.ShowTime));
        Assert.Equal(ShortcutHints.Zoom, hints.Current);
        Assert.True(hints.Step(true, t + 3 * ShortcutHints.ShowTime));
        Assert.Equal(ShortcutHints.Consoles, hints.Current);
        // The last terminal closed: the hint goes at once.
        Assert.True(hints.Step(false, t + 3 * ShortcutHints.ShowTime + TimeSpan.FromSeconds(2)));
        Assert.Equal(ShortcutHints.FullScreen, hints.Current);
        Assert.DoesNotContain(ShortcutHints.Consoles, ShortcutHints.Available(false));
        // And comes at once when one opens.
        Assert.True(hints.Step(true, t + 3 * ShortcutHints.ShowTime + TimeSpan.FromSeconds(4)));
        Assert.Equal(ShortcutHints.Consoles, hints.Current);
    }

    private static MainViewModel Sample(bool running = true, int more = 0)
    {
        var vm = new MainViewModel(new AppConfig
        {
            Notifications = false,
            Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }, new() { Name = "Boreal", Directory = "/srv/boreal", Enabled = true }],
        });
        for (var i = 0; i < more; i++) vm.Tabs.Add(new TabViewModel(new TabConfig { Name = "Tab " + i, Directory = "/srv/tab" + i }, vm, vm.Tabs.Count));
        if (running)
        {
            vm.Tabs[0].Track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
            vm.Tabs[0].SetState(TabState.Running, null, activity: Activity.Idle);
        }
        return vm;
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void TheHintLiesUnderTheLastTabNameWithoutTakingRoomAndTheSettingHidesIt() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = Sample();
        var window = new MainWindow(vm) { Width = 1200, Height = 760 };
        window.Show();
        try
        {
            Settle(window);
            var dock = window.GetVisualDescendants().OfType<GaugeDock>().Single();
            var hint = window.HintText;
            Assert.True(dock.HintShown);
            Assert.Equal("Tryck Ctrl+Tab för att se konsolerna", hint.Text);
            var name = window.GetVisualDescendants().OfType<TextBlock>().Single(b => b.Classes.Contains("name") && b.Text == "Boreal" && b.IsEffectivelyVisible);
            var (hintAt, nameAt) = (hint.TranslatePoint(default, window)!.Value, name.TranslatePoint(default, window)!.Value);
            Assert.True(hintAt.Y >= nameAt.Y + name.Bounds.Height);
            Assert.InRange(hintAt.X, nameAt.X - 2, nameAt.X + 2);
            Assert.False(hint.IsHitTestVisible);
            var list = window.FindControl<ScrollViewer>("ListScroll")!.Bounds;

            vm.ShowShortcutHints = false;
            Settle(window);
            Assert.False(hint.IsVisible);
            Assert.False(dock.HintShown);
            Assert.Equal(list, window.FindControl<ScrollViewer>("ListScroll")!.Bounds);
            vm.ShowShortcutHints = true;
            Settle(window);
            Assert.True(dock.HintShown);

            // Nothing is counted in a hidden window or behind another page.
            var text = hint.Text;
            window.HintsVisible = () => false;
            window.HintTick(DateTime.UtcNow.AddHours(1));
            Assert.Equal(text, hint.Text);
            window.HintsVisible = () => true;
            window.MainPage.IsVisible = false;
            window.HintTick(DateTime.UtcNow.AddHours(1));
            Assert.Equal(text, hint.Text);
            window.MainPage.IsVisible = true;
            window.HintTick(DateTime.UtcNow.AddHours(1));
            Assert.Equal("Tryck F11 för helskärm", hint.Text);
        }
        finally { window.Close(); }
    });

    /// <summary>No room under the names: the footer shows the hint, clear of the buttons, and a screen reader skips the line in the list.</summary>
    [Fact]
    public void ALongListMovesTheHintToTheFooter() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var window = new MainWindow(Sample(more: 20)) { Width = 900, Height = 600 };
        window.Show();
        try
        {
            Settle(window);
            var dock = window.GetVisualDescendants().OfType<GaugeDock>().Single();
            Assert.False(dock.HintShown);
            Assert.Equal(AccessibilityView.Raw, AutomationProperties.GetAccessibilityView(window.FindControl<ShimmerText>("ShortcutHint")!));
            var footer = window.FindControl<ShimmerText>("FooterHint")!;
            Assert.Same(footer, window.HintText);
            Assert.True(footer.IsEffectivelyVisible);
            Assert.Equal("Tryck Ctrl+Tab för att se konsolerna", footer.Text);
            Assert.True(footer.Bounds.Width > 0);
            var button = window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("main-action") && b.IsEffectivelyVisible)
                .Select(b => b.TranslatePoint(default, window)!.Value).Where(p => p.Y > 400).Min(p => p.X);
            Assert.True(footer.TranslatePoint(new Point(footer.Bounds.Width, 0), window)!.Value.X <= button);
            window.Height = 1600;
            Settle(window);
            Assert.True(dock.HintShown);
            Assert.False(footer.IsVisible);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void WithoutATerminalOrTabsTheConsolesHintStaysAway() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var window = new MainWindow(Sample(running: false)) { Width = 1200, Height = 760 };
        window.Show();
        try { Settle(window); Assert.Equal("Tryck F11 för helskärm", window.HintText.Text); }
        finally { window.Close(); }
        var empty = new MainWindow(new MainViewModel(new AppConfig { Tabs = [] })) { Width = 1200, Height = 760 };
        empty.Show();
        try { Settle(empty); Assert.False(empty.HintText.IsVisible); }
        finally { empty.Close(); }
    });

    [Fact]
    public void TheBandColoursTheTextOnlyWhileItSweeps() => UiSession.Run(() =>
    {
        var text = new ShimmerText { Text = "Tips" };
        var plain = text.Foreground;
        text.Phase = 0.5;
        var band = Assert.IsType<LinearGradientBrush>(text.Foreground);
        Assert.Equal(0.25, band.StartPoint.Point.X, 3);
        Assert.Equal(0.75, band.EndPoint.Point.X, 3);
        text.Phase = ShimmerText.Rest;
        Assert.Equal(plain, text.Foreground);
    });

    [Fact]
    public void TheSettingIsOnByDefaultAndSaved()
    {
        Assert.True(new AppConfig().ShowShortcutHints);
        new MainViewModel(ConfigStore.Load()) { ShowShortcutHints = false }.Save();
        Assert.False(ConfigStore.Load().ShowShortcutHints);
    }
}
