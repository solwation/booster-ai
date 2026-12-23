using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#301: the main window zooms out automatically on a screen sparser than the densest connected one.</summary>
public class MainZoomAutoFactorTests
{
    // A 14" laptop at 150 % (about 210 raw DPI, 140 logical px per inch) and a 24" 1080p screen at 100 % (about 92).
    private const double Laptop = 140, External = 92;

    [Theory]
    [InlineData(210.0, 1.5, 140.0)]
    [InlineData(92.0, 1.0, 92.0)]
    [InlineData(163.0, 1.25, 130.4)]
    public void TheDensityIsTheRawDpiOverTheScaling(double raw, double scaling, double expected) =>
        Assert.Equal(expected, MainZoom.Density(raw, scaling)!.Value, 6);

    [Theory]
    [InlineData(null, 1.0)]    // no physical size (Linux, headless)
    [InlineData(0.0, 1.0)]     // a driver's placeholder
    [InlineData(49.0, 1.0)]    // implausibly sparse: a projector without a real size
    [InlineData(601.0, 1.0)]   // implausibly dense
    [InlineData(96.0, 0.0)]    // no scaling
    [InlineData(96.0, double.NaN)]
    public void AMissingOrImplausibleDensityIsUnknown(double? raw, double scaling) =>
        Assert.Null(MainZoom.Density(raw, scaling));

    [Fact]
    public void OnASparserScreenTheFactorIsTheRatioToTheDensestOne()
    {
        Assert.Equal(120 / Laptop, MainZoom.AutoFactor(120, [Laptop, 120]), 6);
        Assert.Equal(110 / Laptop, MainZoom.AutoFactor(110, [110, Laptop]), 6);
    }

    [Fact]
    public void TheFactorNeverGoesBelow67Percent() =>
        // 92 / 140 = 0.657: text 50 % larger on the external screen, but zoomed out no further than 67 %.
        Assert.Equal(0.67, MainZoom.AutoFactor(External, [Laptop, External]));

    [Fact]
    public void TheDensestScreenItselfIsNeverZoomedAndNothingZoomsIn()
    {
        Assert.Equal(1, MainZoom.AutoFactor(Laptop, [Laptop, External]));
        Assert.Equal(1, MainZoom.AutoFactor(Laptop, [External]));   // even if the list missed the current screen
    }

    [Fact]
    public void WithSeveralScreensTheReferenceIsTheDensestConnectedOne()
    {
        Assert.Equal(100 / 130.0, MainZoom.AutoFactor(100, [100, 115, 130]), 6);
        Assert.Equal(115 / 130.0, MainZoom.AutoFactor(115, [100, 115, 130]), 6);
        Assert.Equal(1, MainZoom.AutoFactor(130, [100, 115, 130]));
    }

    [Fact]
    public void AnUnknownDensityGivesFactorOne()
    {
        Assert.Equal(1, MainZoom.AutoFactor(null, [Laptop, null]));          // the current screen unknown
        Assert.Equal(1, MainZoom.AutoFactor(External, [External, null]));    // the only other screen unknown
        Assert.Equal(1, MainZoom.AutoFactor(External, [External]));          // a single screen
        Assert.Equal(1, MainZoom.AutoFactor(External, []));
        Assert.Equal(1, MainZoom.AutoFactor(null, []));
        Assert.Equal(0.8, MainZoom.AutoFactor(100, [null, 100, 125, null]), 6);  // unknown ones are skipped, known ones still count
    }

    [Fact]
    public void ScreensAFewPercentApartReadAlike()
    {
        Assert.Equal(1, MainZoom.AutoFactor(134, [134, 140]));   // 0.957
        Assert.Equal(132 / Laptop, MainZoom.AutoFactor(132, [132, Laptop]), 6);  // 0.943
    }

    [Theory]
    [InlineData(100, 1.0, 100)]       // without the automatic factor: the step itself, as in #298
    [InlineData(150, 1.0, 150)]
    [InlineData(200, 1.0, 200)]
    [InlineData(50, 1.0, 50)]
    [InlineData(100, 0.67, 67)]       // Ctrl 0 on a sparse screen shows the screen's own level
    [InlineData(125, 0.8, 100)]       // the manual zoom applies on top
    [InlineData(110, 0.857, 94)]      // whole percent, so the shown percentage is the real scale
    [InlineData(200, 0.67, 134)]
    [InlineData(67, 0.67, 50)]        // the effective level stays within 50–200 %
    [InlineData(50, 0.67, 50)]
    [InlineData(100, 1.4, 100)]       // a factor above 1 never zooms in
    [InlineData(100, 0.0, 100)]       // nonsense reads as no factor
    [InlineData(130, 0.8, 100)]       // a stray saved value is its nearest step first (125)
    public void TheEffectiveLevelIsTheManualStepTimesTheFactorWithinTheLimits(int manual, double factor, int expected) =>
        Assert.Equal(expected, MainZoom.Effective(manual, factor));

    [Fact]
    public void TheScreenFactorComesFromEachScreensRawDpiAndScaling()
    {
        var laptop = new Screen(1.5, new PixelRect(0, 0, 2880, 1800), new PixelRect(0, 0, 2880, 1740), true);
        var external = new Screen(1.0, new PixelRect(2880, 0, 1920, 1080), new PixelRect(2880, 0, 1920, 1040), false);
        var projector = new Screen(1.0, new PixelRect(4800, 0, 1920, 1080), new PixelRect(4800, 0, 1920, 1080), false);
        var raw = new Dictionary<Screen, double?> { [laptop] = 210, [external] = 112, [projector] = 0 };
        var original = ScreenDensity.RawDpi;
        // Only these screens get a fake value, so a window test running meanwhile still reads its real (unknown) density.
        ScreenDensity.RawDpi = s => raw.TryGetValue(s, out var dpi) ? dpi : original(s);
        try
        {
            Assert.Equal(140, ScreenDensity.Of(laptop));
            Assert.Equal(0.8, ScreenDensity.Factor(external, [laptop, external, projector]), 6);
            Assert.Equal(1, ScreenDensity.Factor(laptop, [laptop, external, projector]));
            Assert.Equal(1, ScreenDensity.Factor(projector, [laptop, external, projector]));  // its density unknown
            Assert.Equal(1, ScreenDensity.Factor(null, [laptop, external]));                   // the window's screen unknown
            Assert.Equal(1, ScreenDensity.Factor(external, [external]));
        }
        finally { ScreenDensity.RawDpi = original; }
    }

    [LinuxFact(LinuxOnly.Behaviour)]
    public void OffWindowsTheDensityIsUnknown()
    {
        if (!OperatingSystem.IsLinux()) return;
        var screen = new Screen(1.0, new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1080), true);
        Assert.Null(ScreenDensity.Of(screen));
    }
}

[Collection(ConfigFileCollection.Name)]
public sealed class MainZoomAutoSettingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-mainzoom-auto-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public MainZoomAutoSettingTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        ConfigStore.Save(new AppConfig { Tabs = [new TabConfig { Name = "Alpha" }] });
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static MainViewModel Started() => new(ConfigStore.Load());

    [Fact]
    public void TheSettingIsOnByDefaultAlsoInAnOlderConfig()
    {
        Assert.True(new AppConfig().MainZoomAuto);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize("{}", ConfigJsonContext.Default.AppConfig)!.MainZoomAuto);
        File.WriteAllText(ConfigStore.PathOnDisk, "{\"MainZoomPercent\": 125}");
        Assert.True(Started().MainZoomAuto);
    }

    [Fact]
    public void TurningItOffIsSavedAtOnceAndSurvivesARestart()
    {
        var vm = Started();
        vm.MainZoomAuto = false;
        Assert.Contains("\"MainZoomAuto\": false", File.ReadAllText(ConfigStore.PathOnDisk));
        Assert.False(Started().MainZoomAuto);
        vm.MainZoomAuto = true;
        Assert.True(ConfigStore.Load().MainZoomAuto);
    }

    [Fact]
    public void AnOlderInstanceDoesNotPutBackTheOldSetting()
    {
        var tray = Started();
        var front = Started();
        front.MainZoomAuto = false;

        tray.Save();

        Assert.False(ConfigStore.Load().MainZoomAuto);
        Assert.False(tray.MainZoomAuto);
    }

    [Fact]
    public void TheShownLevelIsTheOwnZoomTimesTheScreensFactorAndOnlyTheOwnZoomIsSaved()
    {
        var vm = Started();
        vm.ScreenZoomFactor = 0.67;
        Assert.Equal(100, vm.MainZoomPercent);
        Assert.Equal(67, vm.MainZoomEffectivePercent);
        Assert.Equal(0.67, vm.MainZoomScale);
        Assert.True(vm.IsMainZoomAdjusted);

        vm.ZoomIn();
        Assert.Equal(110, vm.MainZoomPercent);
        Assert.Equal(74, vm.MainZoomEffectivePercent);
        Assert.Equal(110, ConfigStore.Load().MainZoomPercent);

        // Ctrl 0 resets the own part only: the screen's level remains.
        vm.Zoom(ZoomKey.Reset);
        Assert.Equal(100, vm.MainZoomPercent);
        Assert.Equal(67, vm.MainZoomEffectivePercent);
        Assert.Equal(100, ConfigStore.Load().MainZoomPercent);
    }

    [Fact]
    public void WithTheSettingOffEverythingIsAsWithoutAutomaticZoom()
    {
        Loc.Use("sv");
        var vm = Started();
        vm.ScreenZoomFactor = 0.67;
        vm.MainZoomAuto = false;
        Assert.False(vm.IsMainZoomAdjusted);
        Assert.Equal(100, vm.MainZoomEffectivePercent);
        Assert.Equal(1.0, vm.MainZoomScale);
        Assert.Equal("100 %", vm.MainZoomText);
        Assert.Equal(Loc.Get("windowZoom.reset.tip"), vm.MainZoomResetTip);
        Assert.Equal("Zoom 100 %, återställ till 100 %", vm.MainZoomResetName);
        for (var i = 0; i < 20; i++) vm.ZoomOut();
        Assert.Equal(50, vm.MainZoomPercent);
        Assert.False(vm.CanZoomOut);
    }

    [Fact]
    public void AFactorOfOneChangesNothing()
    {
        var vm = Started();
        vm.ScreenZoomFactor = 1;
        Assert.False(vm.IsMainZoomAdjusted);
        Assert.Equal(100, vm.MainZoomEffectivePercent);
        vm.ScreenZoomFactor = 1.3;   // never zooms in
        Assert.Equal(1, vm.ScreenZoomFactor);
        Assert.Equal(100, vm.MainZoomEffectivePercent);
    }

    [Fact]
    public void ZoomingOutStopsWhereTheShownLevelReachesTheLimit()
    {
        var vm = Started();
        vm.ScreenZoomFactor = 0.67;
        vm.MainZoomPercent = 80;   // 54 % shown
        Assert.True(vm.CanZoomOut);
        vm.ZoomOut();
        Assert.Equal(75, vm.MainZoomPercent);   // 50 % shown
        Assert.Equal(50, vm.MainZoomEffectivePercent);
        // A smaller own step would still show 50 %, so − is inactive rather than piling up invisible steps.
        Assert.False(vm.CanZoomOut);
        vm.ZoomOut();
        Assert.Equal(75, vm.MainZoomPercent);
        Assert.True(vm.CanZoomIn);
        vm.ZoomIn();
        Assert.Equal(80, vm.MainZoomPercent);
    }

    [Theory]
    [InlineData("sv", "67 %", "Fönstrets zoom. Anpassad efter skärmen: 67 %, din zoom: 100 %. Klicka för att återställa din zoom till 100 % (Ctrl 0).",
        "Zoom 67 %, anpassad efter skärmen, återställ din zoom till 100 %")]
    [InlineData("en", "67 %", "The window zoom. Adjusted to the screen: 67 %, your zoom: 100 %. Click to reset your zoom to 100% (Ctrl 0).",
        "Zoom 67 %, adjusted to the screen, reset your zoom to 100%")]
    public void TheControlShowsTheLevelSeenAndItsTipExplainsTheAdjustment(string language, string text, string tip, string name)
    {
        Loc.Use(language);
        var vm = Started();
        vm.ScreenZoomFactor = 0.67;
        Assert.Equal(text, vm.MainZoomText);
        Assert.Equal(tip, vm.MainZoomResetTip);
        Assert.Equal(name, vm.MainZoomResetName);
    }

    [Fact]
    public void ChangingTheFactorRaisesTheScaleOnlyWhenItChanges()
    {
        var vm = Started();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.ScreenZoomFactor = 1;
        Assert.Empty(raised);
        vm.ScreenZoomFactor = 0.8;
        Assert.Contains(nameof(MainViewModel.MainZoomScale), raised);
        Assert.Contains(nameof(MainViewModel.MainZoomResetTip), raised);
        raised.Clear();
        vm.ScreenZoomFactor = 0.8;
        Assert.Empty(raised);
    }
}

[Collection(ConfigFileCollection.Name)]
public sealed class MainZoomAutoWindowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-mainzoom-auto-ui-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public MainZoomAutoWindowTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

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

    [Fact]
    public void TheScreensFactorScalesTheWindowAndTheControlExplainsIt()
    {
        var (headless, scaled, text, tip, name, off, offTip, clicked) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Alpha" }] });
            var window = new MainWindow(vm) { Width = 1100, Height = 560 };
            window.Show();
            Settle(window);
            try
            {
                // Headless has no physical screen size: factor 1, as in --screenshot.
                var headless = (vm.ScreenZoomFactor, Scale(window));
                vm.ScreenZoomFactor = 0.67;
                Settle(window);
                var settings = new SettingsWindow(vm) { SelectedTabIndex = 3 };
                settings.Show(window);
                Settle(settings);
                var level = settings.FindControl<StackPanel>("ZoomControl")!.Children.OfType<Button>().ToArray()[1];
                var scaled = Scale(window);
                var text = (level.Content as TextBlock)?.Text;
                var tip = ToolTip.GetTip(level) as string;
                var name = AutomationProperties.GetName(level);
                // A click on the percentage resets the own zoom; the screen's level stays.
                vm.MainZoomPercent = 150;
                Settle(window);
                level.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle(window);
                var clicked = (vm.MainZoomPercent, Scale(window));
                vm.MainZoomAuto = false;
                Settle(window);
                return (headless, scaled, text, tip, name, Scale(window), ToolTip.GetTip(level) as string, clicked);
            }
            finally { window.Close(); }
        });
        Assert.Equal((1.0, 1.0), headless);
        Assert.Equal(0.67, scaled);
        Assert.Equal("67 %", text);
        Assert.Equal("Fönstrets zoom. Anpassad efter skärmen: 67 %, din zoom: 100 %. Klicka för att återställa din zoom till 100 % (Ctrl 0).", tip);
        Assert.Equal("Zoom 67 %, anpassad efter skärmen, återställ din zoom till 100 %", name);
        Assert.Equal((100, 0.67), clicked);
        Assert.Equal(1.0, off);
        Assert.Equal(Loc.Table("sv")["windowZoom.reset.tip"], offTip);
    }

    [Fact]
    public void TheSettingIsAnAppearanceCheckBoxBoundToTheSetting()
    {
        var (content, tip, checkedBefore, after) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Alpha" }] });
            var settings = new SettingsWindow(vm);
            settings.Show();
            settings.SelectedTabIndex = 3;   // Utseende
            Settle(settings);
            try
            {
                var box = settings.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content as string == Loc.Get("settings.mainZoomAuto"));
                var before = box.IsChecked;
                box.IsChecked = false;
                Settle(settings);
                return (box.Content as string, ToolTip.GetTip(box) as string, before, vm.MainZoomAuto);
            }
            finally { settings.Close(); }
        });
        Assert.Equal("Anpassa fönstrets zoom efter skärmen", content);
        Assert.Equal(Loc.Table("sv")["settings.mainZoomAuto.tip"], tip);
        Assert.True(checkedBefore);
        Assert.False(after);
    }
}
