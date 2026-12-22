using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#298: the main window's own zoom, its steps and limits, keys, control, saved level and scrolling at a high zoom.</summary>
public class MainZoomStepTests
{
    [Fact]
    public void ZoomingInAndOutWalksTheFixedStepsAndStopsAtTheLimits()
    {
        var up = new List<int> { 100 };
        for (var i = 0; i < 8; i++) up.Add(MainZoom.In(up[^1]));
        Assert.Equal([100, 110, 125, 150, 175, 200, 200, 200, 200], up);

        var down = new List<int> { 100 };
        for (var i = 0; i < 8; i++) down.Add(MainZoom.Out(down[^1]));
        Assert.Equal([100, 90, 80, 75, 67, 50, 50, 50, 50], down);

        Assert.Equal(50, MainZoom.Min);
        Assert.Equal(200, MainZoom.Max);
        Assert.Equal(100, MainZoom.Default);
    }

    [Theory]
    [InlineData(0, 100)]      // missing or never set
    [InlineData(-20, 100)]
    [InlineData(10, 50)]      // below the range clamps
    [InlineData(400, 200)]    // above the range clamps
    [InlineData(130, 125)]    // a hand-written value takes the nearest step
    [InlineData(155, 150)]
    [InlineData(100, 100)]
    public void AStrayValueReadsAsTheNearestStepWithinTheLimits(int saved, int expected) =>
        Assert.Equal(expected, MainZoom.Normalize(saved));

    [Fact]
    public void AStepFromAStrayValueStartsAtItsNearestStep()
    {
        Assert.Equal(150, MainZoom.In(130));
        Assert.Equal(110, MainZoom.Out(130));
        Assert.Equal(200, MainZoom.In(999));
    }

    [Theory]
    [InlineData(Key.OemPlus, KeyModifiers.Control, ZoomKey.In)]                       // Ctrl + (Swedish layout), Ctrl = (US)
    [InlineData(Key.OemPlus, KeyModifiers.Control | KeyModifiers.Shift, ZoomKey.In)]  // Ctrl Shift = for "+" (US)
    [InlineData(Key.Add, KeyModifiers.Control, ZoomKey.In)]                           // numpad +
    [InlineData(Key.OemMinus, KeyModifiers.Control, ZoomKey.Out)]
    [InlineData(Key.Subtract, KeyModifiers.Control, ZoomKey.Out)]                     // numpad −
    [InlineData(Key.D0, KeyModifiers.Control, ZoomKey.Reset)]
    [InlineData(Key.NumPad0, KeyModifiers.Control, ZoomKey.Reset)]                    // numpad 0
    [InlineData(Key.OemPlus, KeyModifiers.None, ZoomKey.None)]
    [InlineData(Key.D0, KeyModifiers.None, ZoomKey.None)]
    [InlineData(Key.D0, KeyModifiers.Control | KeyModifiers.Alt, ZoomKey.None)]       // AltGr+0 is "}" on a Swedish keyboard
    [InlineData(Key.OemPlus, KeyModifiers.Control | KeyModifiers.Alt, ZoomKey.None)]  // AltGr++ is "\"
    [InlineData(Key.D0, KeyModifiers.Control | KeyModifiers.Shift, ZoomKey.None)]
    [InlineData(Key.D1, KeyModifiers.Control, ZoomKey.None)]
    public void TheZoomKeysAreCtrlPlusMinusAndZero(Key key, KeyModifiers modifiers, ZoomKey expected) =>
        Assert.Equal(expected, MainZoom.Command(key, modifiers));

    [Theory]
    // Layout symbols (#403): e.g. Swedish "+" on physical Minus key or "-" on physical Slash/6 key.
    [InlineData(Key.OemMinus, KeyModifiers.Control, "+", ZoomKey.In)]
    [InlineData(Key.Oem2, KeyModifiers.Control, "-", ZoomKey.Out)]
    [InlineData(Key.D6, KeyModifiers.Control, "-", ZoomKey.Out)]
    [InlineData(Key.None, KeyModifiers.Control, "+", ZoomKey.In)]
    [InlineData(Key.None, KeyModifiers.Control | KeyModifiers.Shift, "+", ZoomKey.In)]
    [InlineData(Key.None, KeyModifiers.Control, "=", ZoomKey.In)]
    [InlineData(Key.None, KeyModifiers.Control, "\u2212", ZoomKey.Out)]
    [InlineData(Key.None, KeyModifiers.Control, "0", ZoomKey.Reset)]
    // Control character keySymbol (e.g. Ctrl+- -> \u001f) falls back to Key.
    [InlineData(Key.OemMinus, KeyModifiers.Control, "\u001f", ZoomKey.Out)]
    // Swedish Shift+0 (=) and Ctrl+Shift+- (Ctrl+_ for terminal) stay untouched.
    [InlineData(Key.D0, KeyModifiers.Control | KeyModifiers.Shift, "=", ZoomKey.None)]
    [InlineData(Key.OemMinus, KeyModifiers.Control | KeyModifiers.Shift, "_", ZoomKey.None)]
    [InlineData(Key.Oem2, KeyModifiers.Control, "/", ZoomKey.None)]
    // AltGr (Ctrl+Alt) never triggers zoom even if keySymbol is +, - or 0.
    [InlineData(Key.OemPlus, KeyModifiers.Control | KeyModifiers.Alt, "\\", ZoomKey.None)]
    [InlineData(Key.D0, KeyModifiers.Control | KeyModifiers.Alt, "}", ZoomKey.None)]
    [InlineData(Key.None, KeyModifiers.Control | KeyModifiers.Alt, "+", ZoomKey.None)]
    public void TheZoomKeysAlsoRecognizeLayoutKeySymbolsWithoutBreakingAltGrOrCtrlUnderscore(Key key, KeyModifiers modifiers, string? symbol, ZoomKey expected) =>
        Assert.Equal(expected, MainZoom.Command(key, modifiers, symbol));

    [Fact]
    public void TheContentIsLaidOutAtTheVisibleSizeDividedByTheZoomButNeverBelowTheMinimum()
    {
        var minimum = new Size(900, 380);
        Assert.Equal(new Size(1100, 560), MainZoom.LayoutSize(new Size(1100, 560), 1, minimum));
        Assert.Equal(new Size(2200, 1120), MainZoom.LayoutSize(new Size(1100, 560), 0.5, minimum));
        Assert.Equal(new Size(1200, 400), MainZoom.LayoutSize(new Size(1800, 600), 1.5, minimum));
        // Too large for the window: laid out at the minimum and scrolled, never squeezed below it.
        Assert.Equal(new Size(900, 380), MainZoom.LayoutSize(new Size(1100, 560), 2, minimum));
    }
}

[Collection(ConfigFileCollection.Name)]
public sealed class MainZoomSaveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-mainzoom-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public MainZoomSaveTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        ConfigStore.Save(new AppConfig { ZoomPercent = 80, Tabs = [new TabConfig { Name = "Alpha" }] });
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static MainViewModel Started() => new(ConfigStore.Load());

    [Fact]
    public void AConfigWithoutTheKeyStartsAt100()
    {
        File.WriteAllText(ConfigStore.PathOnDisk, "{\"ZoomPercent\": 80}");
        var vm = Started();
        Assert.Equal(100, vm.MainZoomPercent);
        Assert.Equal(1.0, vm.MainZoomScale);
    }

    [Fact]
    public void EachStepIsSavedAtOnceUnderItsOwnKeyAndSurvivesARestart()
    {
        var vm = Started();
        vm.ZoomIn();
        vm.ZoomIn();

        // No window close or app exit needed: the next start reads it.
        Assert.Equal(125, ConfigStore.Load().MainZoomPercent);
        Assert.Equal(125, Started().MainZoomPercent);
        Assert.Contains("\"MainZoomPercent\": 125", File.ReadAllText(ConfigStore.PathOnDisk));
        // The CLI font size in the tabs is a different setting and stays as it was.
        Assert.Equal(80, ConfigStore.Load().ZoomPercent);

        vm.ResetZoom();
        Assert.Equal(100, ConfigStore.Load().MainZoomPercent);
        vm.ZoomOut();
        Assert.Equal(90, ConfigStore.Load().MainZoomPercent);
        Assert.Equal(80, ConfigStore.Load().ZoomPercent);
    }

    [Fact]
    public void TheButtonsAreInactiveAtTheLimits()
    {
        var vm = Started();
        for (var i = 0; i < 10; i++) vm.ZoomIn();
        Assert.Equal(200, vm.MainZoomPercent);
        Assert.False(vm.CanZoomIn);
        Assert.True(vm.CanZoomOut);
        for (var i = 0; i < 20; i++) vm.ZoomOut();
        Assert.Equal(50, vm.MainZoomPercent);
        Assert.True(vm.CanZoomIn);
        Assert.False(vm.CanZoomOut);
    }

    [Fact]
    public void AnOlderInstanceDoesNotPutBackTheOldZoom()
    {
        var tray = Started();
        var front = Started();
        front.ZoomIn();

        // The instance in the tray still holds 100 and saves its whole config, e.g. after an update check.
        tray.Save();

        Assert.Equal(110, ConfigStore.Load().MainZoomPercent);
        Assert.Equal(110, tray.MainZoomPercent);
    }

    [Theory]
    [InlineData("sv", "125 %", "Zoom 125 %, återställ till 100 %")]
    [InlineData("en", "125 %", "Zoom 125 %, reset to 100%")]
    public void ThePercentageAndItsAccessibleNameAreLocalized(string language, string text, string name)
    {
        Loc.Use(language);
        var vm = Started();
        vm.MainZoomPercent = 125;
        Assert.Equal(text, vm.MainZoomText);
        Assert.Equal(name, vm.MainZoomResetName);
    }
}

[Collection(ConfigFileCollection.Name)]
public sealed class MainZoomWindowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-mainzoom-ui-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public MainZoomWindowTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static T Run<T>(int zoom, Func<MainWindow, MainViewModel, T> work) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = new MainViewModel(new AppConfig { MainZoomPercent = zoom, Tabs = [new TabConfig { Name = "Alpha" }, new TabConfig { Name = "Beta" }] });
        var window = new MainWindow(vm) { Width = 1100, Height = 560 };
        window.Show();
        Settle(window);
        try { return work(window, vm); }
        finally { window.Close(); }
    });

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private static double Scale(MainWindow window) =>
        window.GetVisualDescendants().OfType<LayoutTransformControl>().First().LayoutTransform is ScaleTransform t ? t.ScaleX : double.NaN;

    private static ScrollViewer Outer(MainWindow window) =>
        window.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "ZoomScroll");

    private static T InAppearance<T>(int zoom, Func<SettingsWindow, MainViewModel, T> work) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = new MainViewModel(new AppConfig { MainZoomPercent = zoom });
        var settings = new SettingsWindow(vm) { SelectedTabIndex = 3 };
        settings.Show();
        try { Settle(settings); return work(settings, vm); }
        finally { settings.Close(); }
    });

    private static Button[] ZoomButtons(SettingsWindow window) =>
        window.FindControl<StackPanel>("ZoomControl")!.Children.OfType<Button>().ToArray();

    [Fact]
    public void TheSavedZoomScalesTheWholeWindowContent() =>
        Assert.Equal(1.5, Run(150, (window, _) => Scale(window)));

    [Fact]
    public void CtrlPlusMinusAndZeroOnTheWindowZoomAndSave()
    {
        var steps = Run(100, (window, vm) =>
        {
            var seen = new List<(int, double)>();
            void Press(Key key, RawInputModifiers modifiers, PhysicalKey physical)
            {
                window.KeyPress(key, modifiers, physical, null);
                Settle(window);
                seen.Add((vm.MainZoomPercent, Scale(window)));
            }
            Press(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal);
            Press(Key.Add, RawInputModifiers.Control, PhysicalKey.NumPadAdd);
            Press(Key.OemMinus, RawInputModifiers.Control, PhysicalKey.Minus);
            Press(Key.D0, RawInputModifiers.Control, PhysicalKey.Digit0);
            Press(Key.Subtract, RawInputModifiers.Control, PhysicalKey.NumPadSubtract);
            Press(Key.NumPad0, RawInputModifiers.Control, PhysicalKey.NumPad0);
            return seen;
        });
        Assert.Equal([(110, 1.1), (125, 1.25), (110, 1.1), (100, 1.0), (90, 0.9), (100, 1.0)], steps);
        Assert.Equal(100, ConfigStore.Load().MainZoomPercent);
    }

    [Fact]
    public void TheControlIsNamedTippedReachableByKeyboardAndItsPercentageResets()
    {
        var (names, tips, focusable, text, afterPlus, afterReset, afterMinus) = InAppearance(100, (window, vm) =>
        {
            var buttons = ZoomButtons(window);
            var names = buttons.Select(b => AutomationProperties.GetName(b) ?? "").ToArray();
            var tips = buttons.Select(b => ToolTip.GetTip(b) as string ?? "").ToArray();
            var focusable = buttons.All(b => b.Focusable && b.IsTabStop && b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
            var text = (buttons[1].Content as TextBlock)?.Text;
            buttons[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            var afterPlus = vm.MainZoomPercent;
            buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            var afterReset = vm.MainZoomPercent;
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            return (names, tips, focusable, text, afterPlus, afterReset, vm.MainZoomPercent);
        });
        var sv = Loc.Table("sv");
        Assert.Equal([sv["windowZoom.out"], "Zoom 100 %, återställ till 100 %", sv["windowZoom.in"]], names);
        Assert.Equal([sv["windowZoom.out.tip"], sv["windowZoom.reset.tip"], sv["windowZoom.in.tip"]], tips);
        Assert.True(focusable);
        Assert.Equal("100 %", text);
        Assert.Equal(110, afterPlus);
        Assert.Equal(100, afterReset);
        Assert.Equal(90, afterMinus);
    }

    [Fact]
    public void TheMainPageHasNoFixedZoomControlAndTheIndicatorFollowsTheViewport() =>
        Run(175, (window, _) =>
        {
            Assert.Null(window.FindControl<StackPanel>("ZoomControl"));
            var badge = window.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "ZoomBadge");
            Assert.False(badge.IsVisible);
            window.KeyPress(Key.Add, RawInputModifiers.Control, PhysicalKey.NumPadAdd, null);
            Settle(window);
            var outer = Outer(window);
            outer.Offset = new Vector(50, 50);
            Settle(window);
            Assert.True(outer.Offset.Y > 0);
            Assert.True(badge.IsEffectivelyVisible);
            Assert.False(badge.IsHitTestVisible);
            Assert.Equal("200 %", Assert.IsType<TextBlock>(badge.Child).Text);
            var centre = badge.TranslatePoint(new Point(badge.Bounds.Width / 2, badge.Bounds.Height / 2), outer)!.Value;
            Assert.InRange(Math.Abs(centre.X - outer.Bounds.Width / 2), 0, 1);
            Assert.InRange(Math.Abs(centre.Y - outer.Bounds.Height / 2), 0, 1);
            return true;
        });

    [Fact]
    public void AtAHighZoomTheContentScrollsInsteadOfBeingClipped()
    {
        var (extent, viewport, offsetAfter, startVisible) = Run(200, (window, _) =>
        {
            var outer = Outer(window);
            var start = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "LaunchButton");
            start.BringIntoView();
            Settle(window);
            var corner = start.TranslatePoint(new Point(start.Bounds.Width, start.Bounds.Height), window) ?? default;
            var visible = corner.X <= window.ClientSize.Width + 0.5 && corner.Y <= window.ClientSize.Height + 0.5;
            return (outer.Extent, outer.Viewport, outer.Offset, visible);
        });
        // 200 % of the 900 × 380 minimum layout is larger than the 1100 × 560 window in both directions.
        Assert.True(extent.Width > viewport.Width + 1 && extent.Height > viewport.Height + 1, $"extent {extent}, viewport {viewport}");
        Assert.True(offsetAfter.X > 0 && offsetAfter.Y > 0, $"offset {offsetAfter}");
        Assert.True(startVisible);
    }

    [Fact]
    public void SettingsCanZoomOutByKeyboardAtTheUpperLimit() =>
        InAppearance(200, (window, _) =>
        {
            var buttons = ZoomButtons(window);
            Assert.False(buttons[2].IsEnabled);
            Assert.True(buttons[0].Focus(NavigationMethod.Tab));
            Settle(window);
            var corner = buttons[0].TranslatePoint(new Point(buttons[0].Bounds.Width, buttons[0].Bounds.Height), window)!.Value;
            Assert.InRange(corner.Y, 0, window.ClientSize.Height + 0.5);
            return true;
        });

    [Theory]
    [InlineData(100, 1100, 560)]
    [InlineData(50, 1100, 560)]
    [InlineData(67, 1100, 560)]
    [InlineData(90, 1100, 560)]
    [InlineData(110, 1100, 560)]
    [InlineData(125, 1300, 700)]
    [InlineData(150, 1800, 900)]
    [InlineData(175, 1800, 900)]
    [InlineData(200, 1800, 900)]
    public void WhenTheZoomedContentFitsNothingScrollsAndItFillsTheWindow(int zoom, int width, int height)
    {
        var (extent, viewport, maximum) = Run(zoom, (window, _) =>
        {
            window.Width = width;
            window.Height = height;
            Settle(window);
            var outer = Outer(window);
            return (outer.Extent, outer.Viewport, outer.ScrollBarMaximum);
        });
        // Filled to within the whole pixels the layout size is rounded down to, never beyond the window.
        Assert.True(extent.Width <= viewport.Width + 0.01 && extent.Height <= viewport.Height + 0.01
            && extent.Width >= viewport.Width - 2 && extent.Height >= viewport.Height - 2, $"extent {extent}, viewport {viewport}");
        // Not even a rounding error's worth of scrolling, which would show a scroll bar.
        Assert.Equal(default, maximum);
    }

    [Fact]
    public void ZoomingInGivesTheProjectListTheCompactColumnsOfANarrowWindow()
    {
        var (normal, zoomed) = Run(100, (window, vm) =>
        {
            // The orchestra column follows the tabs' orchestra detection, which finishes asynchronously and may flip it
            // between the two readings (#342); each reading therefore pairs the columns with the flag they were laid out for.
            (string Columns, bool Orchestra) Read() =>
                (window.GetVisualDescendants().OfType<Grid>().First(g => g.Classes.Contains("project-columns")).Tag as string ?? "", vm.ShowOrchestraColumn);
            var normal = Read();
            vm.MainZoomPercent = 150;
            Settle(window);
            return (normal, Read());
        });
        Assert.Equal(MainWindow.ProjectColumns(1100, normal.Orchestra), normal.Columns);
        Assert.Equal(MainWindow.ProjectColumns(900, zoomed.Orchestra), zoomed.Columns);
    }
    [Theory]
    [InlineData(100)]
    [InlineData(150)]
    public void TheCombinedChoiceKeepsTheAccountReadableAndAccessible(int zoom)
    {
        // #300: in the compact columns the star column squeezed the label to an empty pill beside the limit warning.
        var result = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig
            {
                MainZoomPercent = zoom,
                DefaultAccountNames = new() { ["claude"] = "Privat" },
                Accounts = [new AgentAccount { Id = "claude-work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }],
                Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "claude" }],
            });
            vm.ShowSampleLimitsForAll();
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            Settle(window);
            try
            {
                var box = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("agent-model-choice") && b.IsEffectivelyVisible);
                var label = box.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == vm.Tabs[0].PeekModelText);
                return (Name: Avalonia.Automation.AutomationProperties.GetName(box), Text: label.Text, Width: label.Bounds.Width);
            }
            finally { window.Close(); }
        });
        Assert.Contains("Privat", result.Name);
        Assert.Equal("standard", result.Text); // the model; the account is its own pill (#570)
        Assert.True(result.Width > 24, $"combined choice has {result.Width} px for its label at {zoom} %");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheMainRowShowsTheAccountPillOnlyWithAnAccountToShow(bool withAccounts)
    {
        // #570: icon, account pill, model like the pane header; no pill (and no gap) without a displayable account.
        var result = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(withAccounts
                ? new AppConfig
                {
                    DefaultAccountNames = new() { ["claude"] = "Privat" },
                    Accounts = [new AgentAccount { Id = "claude-work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }],
                    Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "claude" }],
                }
                : new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "claude" }] });
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            Settle(window);
            try
            {
                var box = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("agent-model-choice") && b.IsEffectivelyVisible);
                var pill = box.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("account-pill"));
                return (Visible: pill.IsEffectivelyVisible, Text: pill.GetVisualDescendants().OfType<TextBlock>().Single().Text, Name: Avalonia.Automation.AutomationProperties.GetName(box));
            }
            finally { window.Close(); }
        });
        Assert.Equal(withAccounts, result.Visible);
        if (withAccounts) { Assert.Equal("Privat", result.Text); Assert.Contains("Privat", result.Name); }
    }
}
