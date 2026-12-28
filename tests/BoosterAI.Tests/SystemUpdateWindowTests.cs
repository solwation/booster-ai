using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#468: the update window over the main window locks every page while it is open and unlocks once it closes.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class SystemUpdateWindowTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-system-update-window").FullName;
    private readonly string _language = Loc.Language;

    public SystemUpdateWindowTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static AppConfig Config() => new()
    {
        Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }],
        WslDistro = "Ubuntu",
    };

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
    }

    private static Control Named(Window window, string name) =>
        window.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name);

    private static string[] Pages => ["MainPage", "UsageDetail", "AccountStatisticsPage", "TerminalPage"];

    private static void AssertLocked(Window window, bool locked)
    {
        Assert.Equal(locked, Named(window, "SystemUpdateWindow").IsVisible);
        Assert.Equal(locked, ((MainWindow)window).TerminalViewControl.IsUnderWindowPopup); // #781
        foreach (var page in Pages) Assert.Equal(!locked, Named(window, page).IsEnabled);
        if (locked) Assert.False(Named(window, "LaunchButton").IsEffectivelyEnabled); // nor does Enter start the agents
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static Button VisibleButton(Window window, string key) =>
        Named(window, "SystemUpdateWindow").GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Content as string == Loc.Get(key));

    [Fact]
    public void NowLocksTheMainWindowAndCancelUnlocksIt()
    {
        UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(Config());
            vm.SystemUpdate.ShowFake("offer", "available");
            var window = new MainWindow(vm) { Width = 1100, Height = 720 };
            window.Show();
            try
            {
                Settle(window);
                AssertLocked(window, false);
                var now = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == Loc.Get("systemUpdate.now"));
                Click(now);
                Settle(window);
                AssertLocked(window, true);
                Assert.False(now.IsEffectivelyVisible); // the prompt makes way for the window
                Assert.Equal(Named(window, "SystemUpdateConfirmButton"), window.FocusManager?.GetFocusedElement());

                // Ctrl+Tab would open the terminal view; the locked page takes no shortcut.
                window.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab, null);
                Settle(window);
                Assert.True(Named(window, "MainPage").IsVisible);
                Assert.True(vm.SystemUpdate.IsConfirming);

                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Settle(window);
                AssertLocked(window, false);
                Assert.True(vm.SystemUpdate.ShowPrompt); Assert.True(now.IsEffectivelyVisible);
            }
            finally { window.Close(); vm.SystemUpdate.Dispose(); }
        });
    }

    [Fact]
    public void ARunningUpdateCannotBeClosedAndAFailedOneUnlocksOnClose()
    {
        UiSession.Run(() =>
        {
            Loc.Use("en");
            var vm = new MainViewModel(Config());
            vm.SystemUpdate.ShowFake("updating", "available");
            vm.SystemUpdate.ShowFakeWindow("run");
            var window = new MainWindow(vm) { Width = 1100, Height = 720 };
            window.Show();
            try
            {
                Settle(window);
                AssertLocked(window, true);
                Assert.False(Named(window, "SystemUpdateCloseButton").IsEffectivelyVisible);
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Settle(window);
                AssertLocked(window, true); // Esc does nothing while a part runs
                // Nor does closing BoosterAI: it waits with a notice in the window.
                Assert.True(vm.SystemUpdate.DeferClose(WindowCloseReason.WindowClosing, programmatic: false, quitRequested: false));
                Settle(window);
                Assert.Equal(Loc.Get("systemUpdate.closeBlocked"), vm.SystemUpdate.Heading);
            }
            finally { vm.SystemUpdate.Dispose(); window.Close(); }

            // The outcome of a failed run: output, the manual command and help in the window, with Close.
            Loc.Use("sv");
            var failed = new MainViewModel(Config());
            failed.SystemUpdate.ShowFake("failed", "failed");
            failed.SystemUpdate.ShowFakeWindow("run");
            var second = new MainWindow(failed) { Width = 1100, Height = 720 };
            second.Show();
            try
            {
                Settle(second);
                AssertLocked(second, true);
                Assert.True(VisibleButton(second, "wslUpdate.copy").IsEffectivelyVisible);
                Assert.True(VisibleButton(second, "wslUpdate.help").IsEffectivelyVisible);
                var close = (Button)Named(second, "SystemUpdateCloseButton");
                Assert.True(close.IsEffectivelyVisible);
                Click(close);
                Settle(second);
                AssertLocked(second, false);
                Assert.False(failed.SystemUpdate.IsVisible);
            }
            finally { second.Close(); failed.SystemUpdate.Dispose(); }
        });
    }
}
