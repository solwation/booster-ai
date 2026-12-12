using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public class TrayPolicyTests
{
    [Fact]
    public void MinimizeToTrayIsOnByDefault() => Assert.True(new AppConfig().MinimizeToTray);

    [Fact]
    public void UsersCloseHidesWhenSettingAndTrayAreOn() =>
        Assert.True(TrayPolicy.HideOnClose(true, true, WindowCloseReason.WindowClosing, false, false));

    [Theory]
    [InlineData(false, true, WindowCloseReason.WindowClosing, false, false)] // setting off: today's behaviour
    [InlineData(true, false, WindowCloseReason.WindowClosing, false, false)] // no tray: never an invisible app
    [InlineData(true, true, WindowCloseReason.WindowClosing, true, false)]   // Close() after Start
    [InlineData(true, true, WindowCloseReason.ApplicationShutdown, false, false)] // update install, Shutdown()
    [InlineData(true, true, WindowCloseReason.OSShutdown, false, false)]
    [InlineData(true, true, WindowCloseReason.WindowClosing, false, true)]   // tray Quit
    public void OtherClosesReallyClose(bool setting, bool tray, WindowCloseReason reason, bool programmatic, bool quit) =>
        Assert.False(TrayPolicy.HideOnClose(setting, tray, reason, programmatic, quit));

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void MinimizeHidesOnlyWithSettingAndTray(bool setting, bool tray, bool expected) =>
        Assert.Equal(expected, TrayPolicy.HideOnMinimize(setting, tray));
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
        new(new MainViewModel(new AppConfig { MinimizeToTray = false }), background);

    private static MainWindowSize SavedPlacement(MainWindow window, bool maximized)
    {
        var screen = window.Screens.Primary!;
        return new(1200, 650, maximized, screen.WorkingArea.X + 75, screen.WorkingArea.Y + 60,
            new ScreenArea(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height,
                screen.WorkingArea.X, screen.WorkingArea.Y, screen.WorkingArea.Width, screen.WorkingArea.Height, screen.Scaling, screen.IsPrimary));
    }
}
