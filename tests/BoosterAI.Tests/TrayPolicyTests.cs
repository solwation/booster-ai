using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public class TrayPolicyTests
{
    private static Func<bool> Tray(bool available) => () => available;
    private static Func<bool> NotProbed => () => throw new InvalidOperationException("the tray must not be probed");

    [Fact]
    public void TheDefaultDependsOnThePlatformAndIsNeverStored()
    {
        Assert.Equal("", new AppConfig().CloseButton); // the platform default, resolved when used
        Assert.Equal(CloseButtonPolicy.Minimize, CloseButtonPolicy.Default(trayPlatform: true)); // Windows (#657)
        Assert.Equal(CloseButtonPolicy.Exit, CloseButtonPolicy.Default(trayPlatform: false));    // Linux, macOS: X quits as before
        Assert.Equal(CloseButtonPolicy.Minimize, CloseButtonPolicy.Resolve("", trayPlatform: true));
        Assert.Equal(CloseButtonPolicy.Exit, CloseButtonPolicy.Resolve(null, trayPlatform: false));
        Assert.Equal(CloseButtonPolicy.Exit, CloseButtonPolicy.Resolve("bogus", trayPlatform: false));
        Assert.Equal(CloseButtonPolicy.Minimize, CloseButtonPolicy.Resolve(CloseButtonPolicy.Minimize, trayPlatform: false)); // chosen explicitly
        Assert.Equal(CloseButtonPolicy.Tray, CloseButtonPolicy.Resolve(CloseButtonPolicy.Tray, trayPlatform: true));
        using var vm = new MainViewModel(new AppConfig { Tabs = [], CheckForUpdates = false });
        Assert.Equal(CloseButtonPolicy.Default(CloseButtonPolicy.TrayPlatform), vm.CloseButton);
        Assert.Equal(vm.CloseButton, vm.SelectedCloseButton.Id);
    }

    [Theory]
    [InlineData(true, true, "")]                     // Windows, the old default (the tray): the taskbar default, the user's choice (#657)
    [InlineData(false, true, CloseButtonPolicy.Exit)] // the only migrated value that differs from the platform default
    [InlineData(true, false, "")]                    // Linux, macOS: the old checkbox never acted, X quit, as the default does
    [InlineData(false, false, "")]
    public void TheOldCheckboxMigratesPerPlatform(bool minimizeToTray, bool trayPlatform, string expected) =>
        Assert.Equal(expected, CloseButtonPolicy.Migrate(minimizeToTray, trayPlatform));

    [Theory]
    [InlineData(CloseButtonPolicy.Exit, true, CloseAction.Close)]       // quits, asking first while tabs are open
    [InlineData(CloseButtonPolicy.Minimize, true, CloseAction.Minimize)] // stays in the taskbar
    [InlineData(CloseButtonPolicy.Tray, true, CloseAction.Hide)]         // today's tray behaviour
    [InlineData(CloseButtonPolicy.Tray, false, CloseAction.Minimize)]    // no tray: never an invisible app
    [InlineData("", true, CloseAction.Close)]                            // unresolved or unknown: quits as before #657
    public void TheUsersCloseFollowsTheCloseButtonSetting(string mode, bool tray, CloseAction expected) =>
        Assert.Equal(expected, TrayPolicy.OnClose(mode, Tray(tray), WindowCloseReason.WindowClosing, false, false, minimized: false));

    [Theory]
    [InlineData(CloseButtonPolicy.Exit)]
    [InlineData(CloseButtonPolicy.Minimize)]
    public void OnlyTheTrayModeProbesTheTray(string mode) =>
        TrayPolicy.OnClose(mode, NotProbed, WindowCloseReason.WindowClosing, false, false, minimized: false);

    [Theory]
    [InlineData(WindowCloseReason.WindowClosing, true, false, false)]   // Close() after Start, an update restart
    [InlineData(WindowCloseReason.ApplicationShutdown, false, false, false)] // Shutdown()
    [InlineData(WindowCloseReason.OSShutdown, false, false, false)]
    [InlineData(WindowCloseReason.WindowClosing, false, true, false)]   // tray Quit, already confirmed
    [InlineData(WindowCloseReason.WindowClosing, false, false, true)]   // the taskbar's Close window on a minimized window
    public void OtherClosesReallyCloseInEveryMode(WindowCloseReason reason, bool programmatic, bool quit, bool minimized)
    {
        foreach (var mode in CloseButtonPolicy.All)
            Assert.Equal(CloseAction.Close, TrayPolicy.OnClose(mode, NotProbed, reason, programmatic, quit, minimized));
    }

    [Theory]
    [InlineData(CloseButtonPolicy.Tray, true, true)]
    [InlineData(CloseButtonPolicy.Tray, false, false)]
    [InlineData(CloseButtonPolicy.Minimize, true, false)] // a normal minimize in the taskbar mode
    [InlineData(CloseButtonPolicy.Exit, true, false)]
    public void MinimizeHidesOnlyInTheTrayModeWithATray(string mode, bool tray, bool expected) =>
        Assert.Equal(expected, TrayPolicy.HideOnMinimize(mode, Tray(tray)));

    [Fact]
    public void MinimizeProbesTheTrayOnlyInTheTrayMode()
    {
        Assert.False(TrayPolicy.HideOnMinimize(CloseButtonPolicy.Minimize, NotProbed));
        Assert.False(TrayPolicy.HideOnMinimize(CloseButtonPolicy.Exit, NotProbed));
    }

    [Fact]
    public void TheTrayChoiceIsOfferedOnlyWhereATrayExistsAndFallsBackToMinimizeElsewhere()
    {
        Assert.Equal([CloseButtonPolicy.Exit, CloseButtonPolicy.Minimize, CloseButtonPolicy.Tray], CloseButtonPolicy.Offered(trayPlatform: true));
        Assert.Equal([CloseButtonPolicy.Exit, CloseButtonPolicy.Minimize], CloseButtonPolicy.Offered(trayPlatform: false));
        Assert.Equal(CloseButtonPolicy.Tray, CloseButtonPolicy.Effective(CloseButtonPolicy.Tray, trayPlatform: true));
        Assert.Equal(CloseButtonPolicy.Minimize, CloseButtonPolicy.Effective(CloseButtonPolicy.Tray, trayPlatform: false));
        Assert.Equal(CloseButtonPolicy.Exit, CloseButtonPolicy.Effective(CloseButtonPolicy.Exit, trayPlatform: false));
        Assert.Equal(CloseButtonPolicy.Minimize, CloseButtonPolicy.Effective(null, trayPlatform: true));
        Assert.Equal(CloseButtonPolicy.Exit, CloseButtonPolicy.Effective(null, trayPlatform: false));
    }

    [Fact]
    public void AConfigReadsTheOldCheckboxForThisPlatform()
    {
        var windows = CloseButtonPolicy.TrayPlatform;
        Assert.Equal("", ConfigStore.Parse("{\"MinimizeToTray\": true}")!.CloseButton); // never a default stored as a choice
        Assert.Equal(windows ? CloseButtonPolicy.Exit : "", ConfigStore.Parse("{\"MinimizeToTray\": false}")!.CloseButton);
        Assert.Equal(windows ? CloseButtonPolicy.Minimize : CloseButtonPolicy.Exit,
            CloseButtonPolicy.Resolve(ConfigStore.Parse("{\"MinimizeToTray\": true}")!.CloseButton, windows));
        Assert.Equal(CloseButtonPolicy.Exit, CloseButtonPolicy.Resolve(ConfigStore.Parse("{\"MinimizeToTray\": false}")!.CloseButton, windows));
    }

    [Theory]
    [InlineData("{}", "")] // no choice: the platform default
    [InlineData("{\"MinimizeToTray\": false, \"CloseButton\": \"tray\"}", CloseButtonPolicy.Tray)] // the new key wins
    [InlineData("{\"MinimizeToTray\": true, \"CloseButton\": \"exit\"}", CloseButtonPolicy.Exit)]
    [InlineData("{\"CloseButton\": \"minimize\"}", CloseButtonPolicy.Minimize)] // chosen on Linux or macOS too
    [InlineData("{\"CloseButton\": \"bogus\"}", "")]
    public void TheNewKeyIsKeptAndAnUnknownValueMeansThePlatformDefault(string json, string expected) =>
        Assert.Equal(expected, ConfigStore.Parse(json)!.CloseButton);

    [Fact]
    public void ASavedConfigWritesTheNewSettingAndDropsTheOldKey()
    {
        var expected = CloseButtonPolicy.TrayPlatform ? CloseButtonPolicy.Exit : ""; // Windows off quit; elsewhere the default quits
        var cfg = ConfigStore.Parse("{\"MinimizeToTray\": false}")!;
        var json = System.Text.Json.JsonSerializer.Serialize(cfg, ConfigJsonContext.Default.AppConfig);
        Assert.DoesNotContain("MinimizeToTray", json);
        Assert.Contains("\"CloseButton\": \"" + expected + "\"", json.Replace("\":\"", "\": \""));
        Assert.Equal(expected, ConfigStore.Parse(json)!.CloseButton); // read back without the old key
    }

    [Fact]
    public void TheTrayNoticeIsShownOnceAndRemembered()
    {
        var root = Directory.CreateTempSubdirectory("bs-tray-notice").FullName;
        var previous = ConfigStore.PathOnDisk;
        ConfigStore.UseFile(Path.Combine(root, "config.json"));
        try
        {
            var shown = new List<string>();
            using var vm = new MainViewModel(new AppConfig { Tabs = [], CheckForUpdates = false, Notifications = false, CloseButton = CloseButtonPolicy.Tray })
            {
                ShowNotification = (title, body, _) => shown.Add(title + "|" + body),
            };
            vm.NoteHiddenInTray();
            vm.NoteHiddenInTray();
            Assert.Equal(Loc.Get("notify.tray.title") + "|" + Loc.Get("notify.tray.body"), Assert.Single(shown)); // even with Notifications off
            Assert.True(ConfigStore.Load().TrayNoticeShown); // saved at once, so a later run never shows it again

            using var later = new MainViewModel(ConfigStore.Load()) { ShowNotification = (title, _, _) => shown.Add(title) };
            later.NoteHiddenInTray();
            Assert.Single(shown);
        }
        finally
        {
            ConfigStore.UseFile(previous);
            TestFolder.Delete(root);
        }
    }

    [Fact]
    public void AfterStartHidingInTheTrayExplainsAfterStartNotTheCloseButton()
    {
        // #677: After Start's Close hides the window (WSL window hidden) whatever the close button says, so with the taskbar
        // default the notice must not advise choosing the taskbar under Close button (X), a choice that is already made.
        var root = Directory.CreateTempSubdirectory("bs-tray-notice-start").FullName;
        var previous = ConfigStore.PathOnDisk;
        ConfigStore.UseFile(Path.Combine(root, "config.json"));
        try
        {
            var shown = new List<string>();
            using var vm = new MainViewModel(new AppConfig { Tabs = [], CheckForUpdates = false, CloseButton = CloseButtonPolicy.Minimize })
            {
                ShowNotification = (_, body, _) => shown.Add(body),
            };
            vm.NoteHiddenInTray(afterStart: true);
            var body = Assert.Single(shown);
            Assert.Equal(Loc.Get("notify.tray.body.afterStart"), body);
            Assert.True(ConfigStore.Load().TrayNoticeShown); // consumed only by the accurate After Start text
            foreach (var language in Loc.Languages)
            {
                var table = Loc.Table(language);
                var text = table["notify.tray.body.afterStart"];
                Assert.DoesNotContain(table["settings.closeButton"], text);
                Assert.Contains(table["afterLaunch.title"], text);
                Assert.Contains(table["afterLaunch.close"], text);
            }
        }
        finally
        {
            ConfigStore.UseFile(previous);
            TestFolder.Delete(root);
        }
    }
}

[Collection(ConfigFileCollection.Name)]
public sealed class TrayRestoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-tray-restore").FullName;
    private readonly string _previousConfig = ConfigStore.PathOnDisk;

    public TrayRestoreTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose()
    {
        ConfigStore.UseFile(_previousConfig);
        TestFolder.Delete(_root);
    }

    [Theory]
    [InlineData(WindowState.Normal, false)]
    [InlineData(WindowState.Normal, true)]
    [InlineData(WindowState.Maximized, false)]
    [InlineData(WindowState.Maximized, true)]
    public void SystemRestoreUsesRememberedState(WindowState state, bool hidden) => UiSession.Run(() =>
    {
        const uint wmSysCommand = 0x0112;
        const int scRestore = 0xF120;
        var file = Path.Combine(_root, "main-window.json");
        new MainWindowSize(Maximized: state == WindowState.Maximized).Save(file);
        var window = CreateWindow();
        try
        {
            window.RememberSize(file);
            window.Show();
            Assert.False(App.RestoreWindowFromSystemCommand(window, wmSysCommand, scRestore));
            window.WindowState = WindowState.Minimized;
            if (hidden) window.Hide();

            Assert.False(App.RestoreWindowFromSystemCommand(window, wmSysCommand, 0xF020)); // SC_MINIMIZE
            Assert.False(App.RestoreWindowFromSystemCommand(window, 0x0111, scRestore)); // WM_COMMAND
            Assert.True(App.RestoreWindowFromSystemCommand(window, wmSysCommand, scRestore | 2));
            Assert.Equal(!hidden, window.IsVisible);
            Assert.Equal(WindowState.Minimized, window.WindowState);
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.IsVisible);
            Assert.Equal(state, window.WindowState);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(WindowState.Normal, false)]
    [InlineData(WindowState.Maximized, false)]
    [InlineData(WindowState.Normal, true)]
    [InlineData(WindowState.Maximized, true)]
    public void FirstShowPreservesSavedPlacementAcrossNativeStartupState(WindowState state, bool background) => UiSession.Run(() =>
    {
        var file = Path.Combine(_root, "main-window.json");
        var window = CreateWindow(background);
        var saved = SavedPlacement(window, state == WindowState.Maximized);
        saved.Save(file);
        try
        {
            window.RememberSize(file);
            // The platform can report Normal on first show despite the requested startup state.
            var first = true;
            window.AddHandler(Window.WindowOpenedEvent, (_, _) =>
            {
                if (!first) return;
                first = false;
                window.WindowState = WindowState.Normal;
            });
            window.Show();

            if (background)
            {
                Assert.False(window.ShowActivated);
                Assert.Equal(WindowState.Minimized, window.WindowState);
                window.Hide();
                window.WindowState = WindowState.Normal;
                Dispatcher.UIThread.RunJobs();
                Assert.False(window.IsVisible);
                Assert.Equal(saved, MainWindowSize.Read(file));
                App.Restore(window);
            }

            Assert.Equal(state, window.WindowState);
            Assert.Equal(new PixelPoint(saved.X!.Value, saved.Y!.Value), window.Position);
            Assert.Equal(saved.Width, window.Width);
            Assert.Equal(saved.Height, window.Height);
        }
        finally { window.Close(); }

        Assert.Equal(saved, MainWindowSize.Read(file));
    });

    [Fact]
    public void ResizeBeforeMaximizeDoesNotReplaceNormalBounds() => UiSession.Run(() =>
    {
        var file = Path.Combine(_root, "main-window.json");
        var window = CreateWindow();
        var saved = SavedPlacement(window, maximized: false);
        saved.Save(file);
        try
        {
            window.RememberSize(file);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Deliver the state change in the resize callback, as Win32 does before returning to the dispatcher.
            var maximizedSize = new Size(1750, 900);
            window.Resized += (_, e) =>
            {
                if (e.ClientSize == maximizedSize) window.WindowState = WindowState.Maximized;
            };
            window.Width = maximizedSize.Width;
            window.Height = maximizedSize.Height;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WindowState.Maximized, window.WindowState);
            window.WindowState = WindowState.Minimized;

            Assert.Equal(saved with { Maximized = true }, MainWindowSize.Read(file));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullScreenAndItsReturnModeSurviveAHiddenRestore(bool minimizeFirst) => UiSession.Run(() =>
    {
        var file = Path.Combine(_root, "main-window.json");
        var window = CreateWindow();
        var saved = SavedPlacement(window, maximized: true);
        saved.Save(file);
        try
        {
            window.RememberSize(file);
            window.Show();
            window.WindowState = WindowState.FullScreen;
            if (minimizeFirst) window.WindowState = WindowState.Minimized;
            window.Hide();
            Assert.Equal(saved with { FullScreen = true }, MainWindowSize.Read(file));
            window.WindowState = WindowState.Normal;
            App.Restore(window);

            Assert.Equal(WindowState.FullScreen, window.WindowState);
            Assert.Equal(WindowState.Maximized, window.StateBeforeFullScreen);
            Assert.Equal(saved with { FullScreen = true }, MainWindowSize.Read(file));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(WindowState.Normal, false, false)]
    [InlineData(WindowState.Normal, true, false)]
    [InlineData(WindowState.Normal, true, true)]
    [InlineData(WindowState.Maximized, false, false)]
    [InlineData(WindowState.Maximized, true, false)]
    [InlineData(WindowState.Maximized, true, true)]
    public void SavedFullScreenRestoresAfterOrdinaryOrBackgroundStartup(WindowState returnMode, bool background, bool hide) => UiSession.Run(() =>
    {
        var file = Path.Combine(_root, "main-window.json");
        var window = CreateWindow(background);
        var saved = SavedPlacement(window, returnMode == WindowState.Maximized) with { FullScreen = true };
        saved.Save(file);
        try
        {
            window.RememberSize(file);
            // Simulate an initial platform show hint that normalizes the requested window mode.
            var first = true;
            window.AddHandler(Window.WindowOpenedEvent, (_, _) =>
            {
                if (!first) return;
                first = false;
                window.WindowState = WindowState.Normal;
            });
            window.Show();

            if (background)
            {
                Assert.False(window.ShowActivated);
                Assert.Equal(WindowState.Minimized, window.WindowState);
                if (hide)
                {
                    window.Hide();
                    window.WindowState = WindowState.Normal;
                }
                Assert.Equal(!hide, window.IsVisible);
                Assert.Equal(saved, MainWindowSize.Read(file));
                Assert.True(App.RestoreWindowFromSystemCommand(window, 0x0112, 0xF120)); // WM_SYSCOMMAND / SC_RESTORE
            }

            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible);
            Assert.Equal(WindowState.FullScreen, window.WindowState);
            Assert.Equal(returnMode, window.StateBeforeFullScreen);
            Assert.Equal(saved, MainWindowSize.Read(file));

            // A platform's full-screen client dimensions must not become the next normal rectangle.
            window.Width = 1750;
            window.Height = 900;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.ToggleFullScreen();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(returnMode, window.WindowState);
            Assert.Equal(new PixelPoint(saved.X!.Value, saved.Y!.Value), window.Position);
            if (returnMode == WindowState.Normal)
            {
                Assert.Equal(saved.Width, window.ClientSize.Width);
                Assert.Equal(saved.Height, window.ClientSize.Height);
            }
        }
        finally { window.Close(); }
        Assert.Equal(saved with { FullScreen = false }, MainWindowSize.Read(file));
    });

    [Fact]
    public void TemporaryNormalModeBeforeMinimizationDoesNotClearFullScreen() => UiSession.Run(() =>
    {
        var file = Path.Combine(_root, "main-window.json");
        var window = CreateWindow();
        var saved = SavedPlacement(window, maximized: true);
        saved.Save(file);
        try
        {
            window.RememberSize(file);
            window.Show();
            window.ToggleFullScreen();

            // Some native transitions briefly leave full screen before the minimize notification arrives.
            window.WindowState = WindowState.Normal;
            window.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(saved with { FullScreen = true }, MainWindowSize.Read(file));
            // Exercise a native restore that bypasses the system-command hook.
            window.WindowState = WindowState.Normal;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WindowState.FullScreen, window.WindowState);
            Assert.Equal(WindowState.Maximized, window.StateBeforeFullScreen);
        }
        finally { window.Close(); }
    });

    private static MainWindow CreateWindow(bool background = false) =>
        new(new MainViewModel(new AppConfig { CloseButton = CloseButtonPolicy.Exit }), background);

    private static MainWindowSize SavedPlacement(MainWindow window, bool maximized)
    {
        var screen = window.Screens.Primary!;
        return new(1200, 650, maximized, screen.WorkingArea.X + 75, screen.WorkingArea.Y + 60,
            new ScreenArea(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height,
                screen.WorkingArea.X, screen.WorkingArea.Y, screen.WorkingArea.Width, screen.WorkingArea.Height, screen.Scaling, screen.IsPrimary));
    }
}
