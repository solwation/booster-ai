using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The keyboard shortcut hints (#533, #537): which one shows when and where, the room it uses, the setting and the moving colours.</summary>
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
        bool Step(bool terminal, DateTime now) => hints.Step("start", ShortcutHints.StartPage(terminal, false), now);
        Assert.True(Step(true, t));
        Assert.Equal(ShortcutHints.Consoles, hints.Current);
        Assert.False(Step(true, t.AddSeconds(2)));
        Assert.True(Step(true, t + ShortcutHints.SweepEvery));
        Assert.Equal(ShortcutHints.Consoles, hints.Current);
        Assert.True(Step(true, t + ShortcutHints.ShowTime));
        Assert.Equal(ShortcutHints.FullScreen, hints.Current);
        Assert.True(Step(true, t + 2 * ShortcutHints.ShowTime));
        Assert.Equal(ShortcutHints.Zoom, hints.Current);
        Assert.True(Step(true, t + 3 * ShortcutHints.ShowTime));
        Assert.Equal(ShortcutHints.Consoles, hints.Current);
        // The last terminal closed: the hint goes at once.
        var later = t + 3 * ShortcutHints.ShowTime + TimeSpan.FromSeconds(2);
        Assert.True(Step(false, later));
        Assert.Equal(ShortcutHints.FullScreen, hints.Current);
        Assert.DoesNotContain(ShortcutHints.Consoles, ShortcutHints.StartPage(false, false));
        // And comes at once when one opens.
        Assert.True(Step(true, later.AddSeconds(2)));
        Assert.Equal(ShortcutHints.Consoles, hints.Current);
        // Another page starts with its own first hint.
        Assert.True(hints.Step("usage", ShortcutHints.DetailPage(false), later.AddSeconds(4)));
        Assert.Equal(ShortcutHints.Back, hints.Current);
    }

    [Fact]
    public void OnlyWhatWorksHereAndNowIsOffered()
    {
        Assert.DoesNotContain(ShortcutHints.Maximize, ShortcutHints.TerminalPage(multi: false, maximized: false, fullScreen: false));
        Assert.Contains(ShortcutHints.NextTab, ShortcutHints.TerminalPage(false, false, false));
        var multi = ShortcutHints.TerminalPage(true, false, true);
        Assert.Contains(ShortcutHints.Maximize, multi);
        Assert.Contains(ShortcutHints.NextPane, multi);
        Assert.Contains(ShortcutHints.LeaveFullScreen, multi);
        Assert.DoesNotContain(ShortcutHints.FullScreen, multi);
        Assert.Contains(ShortcutHints.Restore, ShortcutHints.TerminalPage(true, true, false));
        foreach (var lang in new[] { "sv", "en" })
        {
            using var _ = TestLanguage.Use(lang);
            foreach (var hint in multi.Concat(ShortcutHints.TerminalPage(true, true, false)).Concat(ShortcutHints.TerminalPage(false, false, false))
                .Concat(ShortcutHints.StartPage(true, false)).Concat(ShortcutHints.DetailPage(false)))
                Assert.NotEqual(hint.TextKey, hint.Text);
        }
    }

    [Fact]
    public void AHintTakesTheGapNearestItsButtonOrNone()
    {
        // Back 0-32, zoom 500-600, the right-hand buttons 900-1000 in a row of 1000.
        (double, double)[] row = [(0, 32), (500, 600), (900, 1000)];
        Assert.Equal(48, HintPlacer.Left(200, 1000, (0, 32), row));
        Assert.Equal(884 - 200, HintPlacer.Left(200, 1000, (900, 1000), row));
        Assert.Equal(484 - 200, HintPlacer.Left(200, 1000, (500, 600), row)); // both sides are as near: the first
        Assert.Null(HintPlacer.Left(200, 1000, (0, 32), [(0, 32), (200, 600), (700, 1000)]));
        Assert.Equal(116, HintPlacer.Left(200, 1000, (20, 100), [(0, 32), (20, 100)])); // overlapping things count once
        Assert.Equal(300, HintPlacer.Left(200, 1000, (300, 500), [(0, 32)])); // a target in a free stretch: over its own place
    }

    /// <summary>#560: a gap farther than <see cref="HintPlacer.Space"/> from the button is not beside it, however near it is otherwise.</summary>
    [Fact]
    public void AGapFartherThanTheLimitIsNotBesideTheButton()
    {
        // Back 0-100, then a title 118-300 and the model line up to 700: the first gap after Back is too narrow.
        Assert.Null(HintPlacer.Left(200, 1000, (0, 100), [(0, 100), (118, 300), (300, 700)]));
        Assert.Null(HintPlacer.Left(260, 1000, (0, 32), [(0, 32), (300, 600), (900, 1000)])); // the next gap is too far
        Assert.Equal(116, HintPlacer.Left(200, 1000, (0, 100), [(0, 100), (332, 700)])); // exactly the limit away
        Assert.Null(HintPlacer.Left(200, 1000, (0, 100), [(0, 100), (120, 130), (332, 700)]));
    }

    /// <summary>#560: the fixed place is the middle of the row, else the middle of its widest free gap, and never over anything.</summary>
    [Fact]
    public void TheFallbackIsCentredInTheFreeTopArea()
    {
        // The usage page's top band: Back 0-100 and a short title 118-180, the full-screen button at the right.
        Assert.Equal(400, HintPlacer.Centred(200, 1000, [(0, 100), (118, 180), (964, 1000)]));
        Assert.Equal(400, HintPlacer.Centred(200, 1000, []));
        // The terminal view's: Back, the zoom in the middle and the buttons at the right; the widest gap is left of the zoom.
        Assert.Equal(Math.Round((48 + 434 - 200) / 2.0), HintPlacer.Centred(200, 1000, [(0, 32), (450, 550), (800, 1000)]));
        // A long title over the middle: the free stretch after it.
        var left = HintPlacer.Centred(200, 1000, [(0, 100), (118, 640), (964, 1000)])!.Value;
        Assert.Equal(Math.Round((656 + 948 - 200) / 2.0), left);
        Assert.True(left >= 640 + HintPlacer.Space && left + 200 <= 964 - HintPlacer.Space);
        Assert.Null(HintPlacer.Centred(200, 1000, [(0, 100), (118, 900), (964, 1000)]));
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

    /// <summary>Nothing that shows on the hint's row overlaps it.</summary>
    private static void AssertClear(Window window, Control line)
    {
        Rect At(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
        var at = At(line);
        Assert.True(at.Width > 20 && at.X >= 0 && at.Right <= window.Bounds.Width);
        foreach (var other in window.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c != line
            && (c is Button || c is TextBlock { Text.Length: > 0 } && c is not ShimmerText)))
        {
            var rect = At(other);
            if (other is TextBlock text) rect = rect.WithWidth(Math.Min(rect.Width, text.TextLayout.Width));
            Assert.False(rect.Width > 0 && rect.Intersects(at), $"{line.Name} over {other.Name} {(other as TextBlock)?.Text}");
        }
    }

    /// <summary>#537: the terminal view's and the detail page's hints lie beside their buttons, move nothing and go when there is no room.</summary>
    [Fact]
    public void EveryPageShowsItsHintsBesideTheButtonsTheyAreAbout() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = Sample();
        var window = new MainWindow(vm) { Width = 1400, Height = 800, HintsVisible = () => true };
        window.Show();
        try
        {
            Settle(window);
            window.OpenTerminalView(vm.Tabs[0], t => new TerminalViewModel(t, () => null));
            Settle(window);
            var view = window.TerminalViewControl;
            var back = view.FindControl<Button>("BackButton")!;
            var help = view.FindControl<Button>("ShortcutsButton")!;
            var places = (back.Bounds, help.TranslatePoint(default, window), view.PaneViews[0].Bounds);
            double X(Control c) => c.TranslatePoint(default, window)!.Value.X;
            window.HintTick(DateTime.UtcNow);
            Settle(window);
            Assert.Equal("Tryck Ctrl+Shift+W för huvudsidan", window.HintText!.Text);
            Assert.InRange(X(window.HintText) - X(back) - back.Bounds.Width, 8, 40);
            foreach (var id in new[] { "terminal-close", "terminal-tab", "terminal-help", "fullscreen", "zoom" })
            {
                window.ShowSampleHint(id);
                Settle(window);
                Assert.NotNull(window.HintText);
                AssertClear(window, window.HintText);
            }
            // #560: Layout lies between ? and the free stretch, so F1's hint has no room beside its button: it goes to the free top
            // area's middle, clear of Back and the zoom, never by Layout, which it is not about.
            window.ShowSampleHint("terminal-help");
            Settle(window);
            var zoom = view.FindControl<Control>("TerminalZoomControl")!;
            var line = window.HintText!;
            Assert.Equal(0, Canvas.GetTop(line));
            Assert.True(X(line) >= X(back) + back.Bounds.Width + HintPlacer.Space && X(line) + line.Bounds.Width <= X(zoom) - HintPlacer.Space);
            Assert.InRange(X(line) + line.Bounds.Width / 2 - (X(back) + back.Bounds.Width + X(zoom)) / 2, -2, 2);
            Assert.Equal(places, (back.Bounds, help.TranslatePoint(default, window), view.PaneViews[0].Bounds));

            vm.ShowShortcutHints = false;
            Settle(window);
            Assert.Null(window.HintText);
            vm.ShowShortcutHints = true;

            // At the narrowest the page still comes to rest, with a hint that is clear of everything or none.
            window.Width = window.MinWidth;
            foreach (var id in new[] { "terminal-close", "terminal-help", "zoom" })
            {
                window.ShowSampleHint(id);
                Settle(window);
                var passes = 0;
                void Count(object? sender, EventArgs e) => passes++;
                window.LayoutUpdated += Count;
                Settle(window);
                Settle(window);
                window.LayoutUpdated -= Count;
                Assert.InRange(passes, 0, 4);
                if (window.HintText is { } shown) AssertClear(window, shown);
            }
            window.Width = 1400;

            window.CloseTerminalView();
            window.OpenUsageDetail(vm.Tabs[0], showResourceHistory: true, sample: true);
            Settle(window);
            window.HintTick(DateTime.UtcNow.AddSeconds(2));
            Settle(window);
            Assert.Equal("Tryck Esc för att gå tillbaka", window.HintText!.Text);
            AssertClear(window, window.HintText);
            // #560: the title is beside Back, so the hint is centred at the top of the header, not after the model's name.
            var layer = (Canvas)window.HintText.Parent!;
            Assert.Equal(0, Canvas.GetTop(window.HintText));
            Assert.InRange(Canvas.GetLeft(window.HintText) + window.HintText.Bounds.Width / 2 - layer.Bounds.Width / 2, -1, 1);
            // The full-screen button has room beside it: its hint lies there.
            var full = window.UsageDetail.FindControl<Button>("FullScreenButton")!;
            Assert.True(full.IsVisible); // a headless window has no title bar of its own
            window.ShowSampleHint("fullscreen");
            Settle(window);
            Assert.InRange(X(full) - X(window.HintText!) - window.HintText!.Bounds.Width, HintPlacer.Space - 1, HintPlacer.Space + 1);
            AssertClear(window, window.HintText);
        }
        finally { window.Close(); }
    });

    /// <summary>
    /// A hint without room, beside its button or at the top (#560), stays hidden: a hidden control measures as nothing, which must not be
    /// taken for room.
    /// </summary>
    [Fact]
    public void AHintWithoutRoomStaysHidden() => UiSession.Run(() =>
    {
        var line = new ShimmerText { Text = "Press Ctrl+Shift+W for the main page", IsVisible = false };
        var layer = new Canvas { Children = { line } };
        var button = new Button
        {
            Width = 250, Height = 32, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
        };
        var window = new Window { Width = 300, Height = 100, Content = new Grid { Children = { button, layer } } };
        window.Show();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                Settle(window);
                Assert.False(HintPlacer.Place(layer, line, button));
                Assert.Equal(0, line.Opacity);
            }
            button.Width = 20;
            Settle(window);
            Assert.True(HintPlacer.Place(layer, line, button));
            Settle(window);
            Assert.True(HintPlacer.Place(layer, line, button));
        }
        finally { window.Close(); }
    });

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
            Assert.NotNull(hint);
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
            Assert.Same(hint, window.HintText);
            window.MainPage.IsVisible = false;
            window.HintTick(DateTime.UtcNow.AddHours(1));
            Assert.Null(window.HintText);
            window.MainPage.IsVisible = true;
            // #537: the next one lies in the header, beside the buttons at its right, and the one about the zoom beside the zoom.
            window.HintTick(DateTime.UtcNow.AddHours(1));
            Settle(window);
            Assert.Equal("Tryck F11 för helskärm", window.HintText!.Text);
            Assert.Equal("HeaderHint", window.HintText.Name);
            AssertClear(window, window.HintText);
            Assert.Equal("", hint.Text);
            window.HintTick(DateTime.UtcNow.AddHours(2));
            Assert.Equal("FooterHint", window.HintText!.Name);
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

    /// <summary>#560: a header hint with no room beside its button goes to the header's middle, and without room there to the footer.</summary>
    [Fact]
    public void AStartPageHintWithoutRoomInTheHeaderGoesToTheFooter() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var window = new MainWindow(Sample(running: false)) { Width = 1200, Height = 760, HintsVisible = () => true };
        window.Show();
        try
        {
            Settle(window);
            Assert.Equal("HeaderHint", window.HintText!.Name);
            // Header texts that fill the row up to the buttons leave the hint no gap anywhere in it.
            var header = (Grid)window.FindControl<Canvas>("HeaderHintLayer")!.Parent!;
            var texts = header.Children.OfType<StackPanel>().First().Children.OfType<TextBlock>().ToList();
            Assert.Equal(["BoosterAI", "Välj agent och modell för dagens arbete och starta."], texts.Select(t => t.Text));
            foreach (var text in texts) text.Text = string.Concat(Enumerable.Repeat("Atlas Boreal Cirrus Delta ", 12));
            window.ShowSampleHint("fullscreen");
            Settle(window);
            Settle(window);
            var footer = window.FindControl<ShimmerText>("FooterHint")!;
            Assert.Same(footer, window.HintText);
            Assert.Equal("Tryck F11 för helskärm", footer.Text);
            Assert.Equal(0, window.FindControl<ShimmerText>("HeaderHint")!.Opacity);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void WithoutATerminalOrTabsTheConsolesHintStaysAway() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var window = new MainWindow(Sample(running: false)) { Width = 1200, Height = 760 };
        window.Show();
        try { Settle(window); Assert.Equal("Tryck F11 för helskärm", window.HintText!.Text); }
        finally { window.Close(); }
        var empty = new MainWindow(new MainViewModel(new AppConfig { Tabs = [] })) { Width = 1200, Height = 760 };
        empty.Show();
        try { Settle(empty); Assert.Null(empty.HintText); }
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
