using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#304: the shared window zoom, its app-wide state and a dialog's size at a zoom.</summary>
public class WindowZoomStateTests
{
    [Fact]
    public void ChangesAreRaisedOnlyWhenTheLevelOrTheSettingChanges()
    {
        var state = new WindowZoomState(null, 125, auto: true);
        var raised = 0;
        state.Changed += (_, _) => raised++;
        state.Update(125, true);
        state.Update(124, true);   // a stray value reads as its nearest step: still 125
        Assert.Equal(0, raised);
        state.Update(150, true);
        state.Update(150, false);
        Assert.Equal(2, raised);
        Assert.Equal((150, false), (state.Percent, state.Auto));
    }

    [Fact]
    public void EachWindowsScreenFactorAppliesOnlyWithTheSettingOn()
    {
        var state = new WindowZoomState(null, 125, auto: true);
        Assert.Equal(100, state.EffectivePercent(0.8));
        Assert.Equal(125, state.EffectivePercent(1));
        state.Update(125, false);
        Assert.Equal(125, state.EffectivePercent(0.8));
    }

    [Fact]
    public void KeysGoToTheOwnerAndAreIgnoredWithoutOne()
    {
        var seen = new List<ZoomKey>();
        var state = new WindowZoomState(k => { seen.Add(k); return true; });
        Assert.True(state.Apply(ZoomKey.In));
        Assert.False(state.Apply(ZoomKey.None));
        Assert.Equal([ZoomKey.In], seen);
        Assert.False(new WindowZoomState(null).Apply(ZoomKey.In));
    }

    [Fact]
    public void TheMainViewModelOwnsTheStateAndKeepsItInStep()
    {
        var vm = new MainViewModel(new AppConfig { MainZoomPercent = 150, MainZoomAuto = false });
        var state = vm.WindowZoom;
        Assert.Same(state, vm.WindowZoom);
        Assert.Equal((150, false), (state.Percent, state.Auto));
        vm.MainZoomPercent = 175;
        vm.MainZoomAuto = true;
        Assert.Equal((175, true), (state.Percent, state.Auto));
        Assert.True(state.Apply(ZoomKey.Reset));
        Assert.Equal(100, vm.MainZoomPercent);
    }
}

public class WindowSizesTests
{
    [Fact]
    public void TheStartAndMinimumSizeAreThe100PercentSizesTimesTheZoom()
    {
        var s = WindowSizes.Scaled(new Size(920, 700), new Size(640, 400), 1.5, null);
        Assert.Equal(new WindowSizes(1380, 1050, 960, 600), s);
    }

    [Fact]
    public void NeitherIsLargerThanTheWorkingArea()
    {
        var s = WindowSizes.Scaled(new Size(920, 700), new Size(640, 400), 2, new Size(1366, 728));
        Assert.Equal(new WindowSizes(1366, 728, 1280, 728), s);
    }

    [Fact]
    public void AnAutomaticSizeStaysAutomaticAndZoomingOutShrinks()
    {
        var s = WindowSizes.Scaled(new Size(520, double.NaN), new Size(0, 0), 0.8, new Size(1920, 1040));
        Assert.Equal(416, s.Width);
        Assert.True(double.IsNaN(s.Height));
        Assert.Equal((0.0, 0.0), (s.MinWidth, s.MinHeight));
    }

    [Fact]
    public void EveryBoosterAIWindowSharesTheZoomExceptTheSetupWizard()
    {
        // The setup wizard (#131) runs before BoosterAI is installed, with no saved zoom to follow.
        var windows = typeof(MainWindow).Assembly.GetTypes()
            .Where(t => typeof(Window).IsAssignableFrom(t) && t != typeof(ZoomableWindow) && t != typeof(InstallWizardWindow)).ToList();
        Assert.NotEmpty(windows);
        Assert.All(windows, t => Assert.True(typeof(ZoomableWindow).IsAssignableFrom(t), t.Name));
    }
}

[Collection(ConfigFileCollection.Name)]
public sealed class WindowZoomUiTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-windowzoom-ui-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public WindowZoomUiTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        Loc.Use(_language);
        Directory.Delete(_root, recursive: true);
    }

    private static MainViewModel Vm(int zoom, bool auto = true) => new(new AppConfig
    {
        MainZoomPercent = zoom, MainZoomAuto = auto,
        Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "claude" }],
    });

    private static void Settle(params Window[] windows)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            foreach (var w in windows) w.UpdateLayout();
        }
    }

    private static double Scale(Window window) =>
        window.GetVisualDescendants().OfType<LayoutTransformControl>().First(c => c.Name == "ZoomHost").LayoutTransform is ScaleTransform t
            ? t.ScaleX : double.NaN;

    private static ScrollViewer Outer(Window window) =>
        window.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "ZoomScroll");

    private static T Shown<T>(T window, MainViewModel vm) where T : ZoomableWindow
    {
        window.ZoomState = vm.WindowZoom;
        window.Show();
        Settle(window);
        return window;
    }

    [Fact]
    public void TheSettingsWindowScalesItsContentAndOpensAtTheZoomedSize()
    {
        var (scale, content, size, min, layoutWidth, maximum) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Vm(150);
            var window = Shown(new SettingsWindow(vm), vm);
            try
            {
                var root = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "ZoomRoot");
                return (Scale(window), window.ZoomContent?.GetType(), window.ClientSize, new Size(window.MinWidth, window.MinHeight), root.Bounds.Width,
                    Outer(window).ScrollBarMaximum);
            }
            finally { window.Close(); }
        });
        Assert.Equal(1.5, scale);
        Assert.Equal(typeof(Grid), content);       // the XAML content, inside the wrapper
        Assert.Equal(new Size(1380, 1050), size);  // 920 × 700 at 150 %
        Assert.Equal(new Size(960, 600), min);     // 640 × 400 at 150 %
        Assert.Equal(920, layoutWidth);            // laid out as at 100 %, then scaled
        Assert.Equal(default, maximum);            // it fits: nothing scrolls
    }

    [Fact]
    public void ASizeToContentDialogTakesTheScaledContentsHeight()
    {
        var (normal, zoomed, zoomedScale, extent, viewport) = UiSession.Run(() =>
        {
            Loc.Use("en");
            var vm100 = Vm(100);
            var vm150 = Vm(150);
            var a = Shown(new ConfirmInstallWindow(vm100.Tabs.First()), vm100);
            var b = Shown(new ConfirmInstallWindow(vm150.Tabs.First()), vm150);
            try { return (a.ClientSize, b.ClientSize, Scale(b), Outer(b).Extent, Outer(b).Viewport); }
            finally { a.Close(); b.Close(); }
        });
        Assert.Equal(560, normal.Width);
        Assert.Equal(840, zoomed.Width);
        Assert.Equal(1.5, zoomedScale);
        Assert.InRange(zoomed.Height, normal.Height * 1.5 - 2, normal.Height * 1.5 + 2);
        Assert.True(extent.Height <= viewport.Height + 0.5 && extent.Width <= viewport.Width + 0.5, $"extent {extent}, viewport {viewport}");
    }

    [Fact]
    public void ZoomKeysInADialogChangeTheSavedLevelAndEveryOpenWindowFollows()
    {
        var steps = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Vm(100);
            var main = new MainWindow(vm) { Width = 1100, Height = 560 };
            main.Show();
            var settings = Shown(new SettingsWindow(vm), vm);
            var confirm = Shown(new ConfirmChoiceWindow(ChoiceQuestion.EnableAutoSwitch()), vm);
            Settle(main, settings, confirm);
            var seen = new List<(int, double, double, double, double)>();
            void Press(Window target, Key key, PhysicalKey physical)
            {
                target.KeyPress(key, RawInputModifiers.Control, physical, null);
                Settle(main, settings, confirm);
                seen.Add((vm.MainZoomPercent, Scale(main), Scale(settings), Scale(confirm), confirm.ClientSize.Width));
            }
            try
            {
                Press(confirm, Key.OemPlus, PhysicalKey.Equal);
                Press(settings, Key.Add, PhysicalKey.NumPadAdd);
                Press(confirm, Key.OemMinus, PhysicalKey.Minus);
                Press(settings, Key.D0, PhysicalKey.Digit0);
                Press(confirm, Key.Subtract, PhysicalKey.NumPadSubtract);
                return seen;
            }
            finally { confirm.Close(); settings.Close(); main.Close(); }
        });
        // The fixed-size confirmation (520 wide at 100 %) also takes the zoomed width.
        Assert.Equal([(110, 1.1, 1.1, 1.1, 572), (125, 1.25, 1.25, 1.25, 650), (110, 1.1, 1.1, 1.1, 572), (100, 1, 1, 1, 520), (90, 0.9, 0.9, 0.9, 468)], steps);
        Assert.Equal(90, ConfigStore.Load().MainZoomPercent);
    }

    [Fact]
    public void AResizableDialogKeepsItsSizeWhenTheZoomChangesButGrowsToALargerMinimum()
    {
        var (afterIn, minAfterIn, afterOut) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Vm(100);
            var window = Shown(new SettingsWindow(vm), vm);
            try
            {
                vm.MainZoomPercent = 110;   // 704 × 440 minimum, below 920 × 700: the size stays
                Settle(window);
                var afterIn = window.ClientSize;
                vm.MainZoomPercent = 200;   // 1280 × 800 minimum: the window grows to it
                Settle(window);
                var minAfterIn = window.ClientSize;
                vm.MainZoomPercent = 100;
                Settle(window);
                return (afterIn, minAfterIn, window.ClientSize);
            }
            finally { window.Close(); }
        });
        Assert.Equal(new Size(920, 700), afterIn);
        Assert.Equal(new Size(1280, 800), minAfterIn);
        Assert.Equal(new Size(1280, 800), afterOut);
    }

    [Fact]
    public void TheAutomaticFactorIsEachWindowsOwnAndFollowsTheSetting()
    {
        var (mainScale, dialogScale, moved, off) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Vm(125);
            var main = new MainWindow(vm) { Width = 1100, Height = 560 };
            main.Show();
            var factor = 0.8;
            var dialog = new ConfirmChoiceWindow(ChoiceQuestion.EnableAutoSwitch()) { ScreenFactorSource = () => factor };
            Shown(dialog, vm);
            Settle(main, dialog);
            try
            {
                var mainScale = Scale(main);
                var dialogScale = Scale(dialog);
                // Moved onto a screen as dense as the densest one.
                factor = 1;
                dialog.Position = new PixelPoint(dialog.Position.X + 40, dialog.Position.Y);
                Settle(main, dialog);
                var moved = Scale(dialog);
                factor = 0.8;
                dialog.Position = new PixelPoint(dialog.Position.X - 40, dialog.Position.Y);
                vm.MainZoomAuto = false;
                Settle(main, dialog);
                return (mainScale, dialogScale, moved, Scale(dialog));
            }
            finally { dialog.Close(); main.Close(); }
        });
        Assert.Equal(1.25, mainScale);    // the main window's screen is the densest (headless: factor 1)
        Assert.Equal(1.0, dialogScale);   // 125 % × 0.8
        Assert.Equal(1.25, moved);
        Assert.Equal(1.25, off);
    }
}
