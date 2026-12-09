using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #440: in the 1-pane terminal view Ctrl+Tab / Ctrl+PgDn and Ctrl+Shift+Tab / Ctrl+PgUp cycle through the started tabs in the main
/// list's order with the main page last, wherever the keyboard is in the view (terminal, header controls, title row, nothing).
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalTabCycleTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-tabcycle").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _hider = TerminalHider.Supported;

    public TerminalTabCycleTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TerminalHider.Supported = _hider;
        TestFolder.Delete(_root);
    }

    private static void Settle(MainWindow window)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            window.TerminalViewControl.Tick();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>Atlas, Cirrus and Delta started; Boreal ticked but never started.</summary>
    private static MainViewModel Session()
    {
        var vm = new MainViewModel(new AppConfig
        {
            TerminalLayout = TerminalLayout.SingleId,
            Tabs =
            [
                new() { Id = "a", Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true },
                new() { Id = "b", Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
                new() { Id = "c", Name = "Cirrus", Directory = "/srv/cirrus", Llm = "claude", Enabled = true },
                new() { Id = "d", Name = "Delta", Directory = "/srv/delta", Llm = "codex", Enabled = true },
            ],
        });
        foreach (var tab in vm.Tabs.Where(t => t.Name != "Boreal"))
        {
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Id);
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
        }
        return vm;
    }

    /// <summary>Where the keyboard is before each key: the named control in the pane header or the title row, or nowhere.</summary>
    private static void Place(MainWindow window, string where)
    {
        var view = window.TerminalViewControl;
        if (window.TerminalModel is null || where == "terminal") return;
        Control? target = where switch
        {
            "agent" => view.PaneViews[0].FindControl<Button>("AgentButton"),
            "more" => view.PaneViews[0].FindControl<Button>("MoreButton"),
            "switch" => view.PaneViews[0].FindControl<ComboBox>("TabSwitch"),
            "layout" => view.FindControl<Button>("LayoutButton"),
            "back" => view.FindControl<Button>("BackButton"),
            _ => null,
        };
        if (target is not null) target.Focus(NavigationMethod.Tab);
        else window.FocusManager?.ClearFocus();
        Settle(window);
    }

    [Theory]
    [InlineData("terminal")]
    [InlineData("agent")]
    [InlineData("more")]
    [InlineData("switch")]
    [InlineData("layout")]
    [InlineData("back")]
    [InlineData("nowhere")]
    public void CtrlTabCyclesTheStartedTabsWithTheMainPageLastFromAnyFocus(string where)
    {
        var steps = UiSession.Run(() =>
        {
            TerminalHider.Supported = false;
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1400, Height = 900 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Settle(window);
                var shown = new List<string?>();
                foreach (var (key, mods, physical) in new[]
                {
                    (Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab), (Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab),
                    (Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab), (Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab),
                    (Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Tab),
                    (Key.PageUp, RawInputModifiers.Control, PhysicalKey.PageUp), (Key.PageDown, RawInputModifiers.Control, PhysicalKey.PageDown),
                })
                {
                    Place(window, where);
                    window.KeyPress(key, mods, physical, null);
                    Settle(window);
                    shown.Add(window.TerminalViewTab?.Name);
                }
                return shown;
            }
            finally { window.Close(); }
        });
        // Atlas → Cirrus → Delta → main page → Atlas; back: main page → Delta; forward: main page. Boreal (never started) is skipped.
        Assert.Equal(["Cirrus", "Delta", null, "Atlas", null, "Delta", null], steps);
    }

    [Fact]
    public void FromTheMainPageCtrlTabOpensTheFirstStartedTabAndCtrlShiftTabTheLastAndNothingWithoutStartedTabs()
    {
        var r = UiSession.Run(() =>
        {
            TerminalHider.Supported = false;
            var vm = Session();
            var window = new MainWindow(vm) { Width = 1400, Height = 900 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                window.FocusManager?.ClearFocus();
                window.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab, null);
                Settle(window);
                var first = window.TerminalViewTab?.Name;
                window.CloseTerminalView();
                Settle(window);
                window.KeyPress(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Tab, null);
                Settle(window);
                var last = window.TerminalViewTab?.Name;
                window.CloseTerminalView();
                Settle(window);
                foreach (var tab in vm.Tabs) tab.SetState(TabState.Closed, null);
                window.KeyPress(Key.PageDown, RawInputModifiers.Control, PhysicalKey.PageDown, null);
                Settle(window);
                return (first, last, none: window.TerminalViewTab?.Name, mainShown: window.MainPage.IsVisible);
            }
            finally { window.Close(); }
        });
        Assert.Equal("Atlas", r.first);
        Assert.Equal("Delta", r.last);
        Assert.Null(r.none);
        Assert.True(r.mainShown);
    }
}
