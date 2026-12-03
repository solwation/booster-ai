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
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(WindowState.Normal)]
    [InlineData(WindowState.Maximized)]
    public void SystemRestoreShowsTrayHiddenWindowAtItsRememberedState(WindowState state) => UiSession.Run(() =>
    {
        const uint wmSysCommand = 0x0112;
        const int scRestore = 0xF120;
        var file = Path.Combine(_root, "main-window.json");
        new MainWindowSize(Maximized: state == WindowState.Maximized).Save(file);
        var window = new MainWindow(new MainViewModel(new AppConfig { MinimizeToTray = false }));
        try
        {
            window.RememberSize(file);
            window.Show();
            window.WindowState = WindowState.Minimized;
            Assert.True(window.IsVisible);
            Assert.False(App.RestoreHiddenWindowFromSystemCommand(window, wmSysCommand, scRestore));

            window.Hide();
            Assert.False(App.RestoreHiddenWindowFromSystemCommand(window, wmSysCommand, 0xF020)); // SC_MINIMIZE
            Assert.False(App.RestoreHiddenWindowFromSystemCommand(window, 0x0111, scRestore)); // WM_COMMAND
            Assert.True(App.RestoreHiddenWindowFromSystemCommand(window, wmSysCommand, scRestore | 2));
            Assert.False(window.IsVisible);
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.IsVisible);
            Assert.Equal(state, window.WindowState);
        }
        finally { window.Close(); }
    });
}
