using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The terminal view's Rensa and Sammanfatta (#398, since #433 in the header's ⋮ More actions menu): menu items that keep their own name
/// and tooltip, clickable on a busy tab, where the click asks (wait until idle by default, now, cancel) below the ⋮ button and a wait shows
/// on its item (and tints the ⋮ button) until a second click cancels it.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewContextTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview-ctx").FullName;
    private readonly string _language = Loc.Language;

    public TerminalViewContextTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    [Theory]
    [InlineData("claude", "/clear")]
    [InlineData("codex", "/new")]
    public void ABusyTabsClickAsksThenWaitsVisiblyAndASecondClickCancels(string llm, string clearCommand)
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = llm, Enabled = true }] });
            var tab = vm.Tabs[0];
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: Activity.Busy);
            tab.RefreshInputState(new TabLog(42, 1, true, null, false, Activity: Activity.Busy) { CliStartAt = 5, MirrorProtocol = TabMirror.Protocol }, DateTime.UtcNow);
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                window.OpenTerminalView(tab, new TerminalViewModel(tab, () => null));
                var view = window.TerminalViewControl;
                view.Tick();
                Dispatcher.UIThread.RunJobs();
                var group = view.PaneViews[0].FindControl<Button>("MoreButton")!;
                var clear = view.PaneViews[0].FindControl<MenuItem>("ClearItem")!;
                var compact = view.PaneViews[0].FindControl<MenuItem>("CompactItem")!;
                var names = (AutomationProperties.GetName(clear), AutomationProperties.GetName(compact));
                var tips = (ToolTip.GetTip(clear) as string, ToolTip.GetTip(compact) as string);
                var enabled = clear.IsEnabled && compact.IsEnabled;

                var click = view.ClickContext(ContextCommand.CompactKind);
                Dispatcher.UIThread.RunJobs();
                var open = FlyoutBase.GetAttachedFlyout(group) is Flyout { IsOpen: true };
                var question = view.PaneViews[0].FindControl<TextBlock>("ContextQuestionText")!.Text;
                var primary = view.PaneViews[0].FindControl<Button>("ContextPrimary")!.Content as string;
                var now = view.PaneViews[0].FindControl<Button>("ContextNow")!.IsVisible;
                var queued = view.AnswerContext(ContextCommand.Choice.WhenIdle);
                Dispatcher.UIThread.RunJobs();
                var waiting = (tab.PendingContext?.Kind, compact.Header as string, AutomationProperties.GetName(compact), compact.Classes.Contains("waiting") && group.Classes.Contains("waiting"));
                var cancel = view.ClickContext(ContextCommand.CompactKind);
                Dispatcher.UIThread.RunJobs();
                return (group.Flyout is MenuFlyout, names, tips, enabled, click, open, question, primary, now, queued, waiting,
                    cancel, tab.PendingContext, compact.Header as string);
            }
            finally { window.Close(); }
        });
        Assert.True(r.Item1);
        Assert.Equal(("Rensa", "Sammanfatta"), r.names);
        Assert.Equal(Loc.Format("terminal.clear.tip", clearCommand) + "\n" + Loc.Get("terminal.ctx.busy.tip"), r.tips.Item1);
        Assert.Equal(Loc.Format("terminal.compact.tip", "/compact") + "\n" + Loc.Get("terminal.ctx.busy.tip"), r.tips.Item2);
        Assert.True(r.enabled);
        Assert.Equal(TerminalViewModel.ContextClick.Ask, r.click);
        Assert.True(r.open);
        Assert.Equal(Loc.Get("terminal.ctx.now.working") + " " + Loc.Get("terminal.compact.ask"), r.question);
        Assert.Equal(Loc.Get("terminal.ctx.wait"), r.primary);
        Assert.True(r.now);
        Assert.True(r.queued);
        Assert.Equal((ContextCommand.CompactKind, "Sammanfattar när ledig …", "Sammanfattar när ledig …", true), r.waiting);
        Assert.Equal(TerminalViewModel.ContextClick.Cancelled, r.cancel);
        Assert.Null(r.Item13);
        Assert.Equal("Sammanfatta", r.Item14);
    }
}
