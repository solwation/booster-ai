using Avalonia.Controls;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The agent and model menu of the terminal view's header (#394): the same choices as the main window's Agent and Model boxes, a pick
/// that sets exactly what those boxes set and restarts through the row's own path, and a header that follows.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewAgentMenuTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview-menu").FullName;
    private readonly string _language = Loc.Language;

    public TerminalViewAgentMenuTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static MainViewModel Session(bool running)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [
            new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5", Enabled = true },
            new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "claude", Model = "claude-opus-5-5", Enabled = true }] });
        foreach (var tab in vm.Tabs)
        {
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Name);
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            if (running) tab.SetState(TabState.Running, null, activity: Activity.Idle);
        }
        return vm;
    }

    [Fact]
    public void TheMenuOffersTheRowsAgentChoicesAndModelsWithTheCurrentOnesChosen()
    {
        var (agents, models, chosenAgent, chosenModel, expectedAgents, expectedModels, tip, name) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = Session(running: true);
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                var view = window.TerminalViewControl;
                view.OpenAgentMenu();
                Dispatcher.UIThread.RunJobs();
                var button = view.PaneViews[0].FindControl<Button>("AgentButton")!;
                view.PaneViews[0].OpenModelMenu();
                Dispatcher.UIThread.RunJobs();
                return (view.PaneViews[0].FindControl<ListBox>("AgentList")!.ItemsSource!.Cast<AgentChoice>().ToList(),
                    view.PaneViews[0].FindControl<ListBox>("ModelList")!.ItemsSource!.Cast<string>().ToList(),
                    view.PaneViews[0].FindControl<ListBox>("AgentList")!.SelectedItem, view.PaneViews[0].FindControl<ListBox>("ModelList")!.SelectedItem,
                    vm.Tabs[0].AgentChoices.ToList(), vm.Tabs[0].Models.ToList(), ToolTip.GetTip(button), button.Focusable && button.IsTabStop);
            }
            finally { window.Close(); }
        });
        Assert.Equal(expectedAgents, agents);
        Assert.Equal(expectedModels, models);
        Assert.Contains("claude-opus-5-5", models);
        Assert.Equal("claude", ((AgentChoice)chosenAgent!).Llm);
        Assert.Equal("claude-opus-5-5", chosenModel);
        Assert.Equal(Loc.Get("terminal.agent.tip"), tip);
        Assert.True(name);
    }

    [Fact]
    public void AModelPickSetsTheTabsModelAsTheRowsBoxDoesAndTheHeaderFollows()
    {
        var (row, header, text, asked, running) = UiSession.Run(() =>
        {
            var vm = Session(running: true);
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                var view = window.TerminalViewControl;
                var model = vm.Tabs[0].Models.First(m => m != "claude-opus-5-5");
                vm.Tabs[1].Model = model; // the row's Model box
                var asked = new List<TabViewModel>();
                view.ChangeRequested += asked.Add;
                var changed = view.Pick(null, model);
                Dispatcher.UIThread.RunJobs();
                return (vm.Tabs[1].Model, vm.Tabs[0].Model, window.TerminalModel!.AgentModelText + "|" + changed, asked.Count, vm.Tabs[0].IsChanged);
            }
            finally { window.Close(); }
        });
        Assert.Equal(row, header);
        Assert.StartsWith("claude · " + header, text);
        Assert.EndsWith("|True", text);
        Assert.Equal(1, asked);
        Assert.True(running);
    }

    /// <summary>An agent change goes through <see cref="TabViewModel.SelectedAgentChoice"/>, so the model resets to the agent's default as the row's box does.</summary>
    [Fact]
    public void AnAgentPickSetsAgentAccountAndTheDefaultModelAsTheRowsBoxDoes()
    {
        var (rowLlm, headerLlm, rowModel, headerModel, text, asked) = UiSession.Run(() =>
        {
            var vm = Session(running: true);
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                var view = window.TerminalViewControl;
                var other = vm.Tabs[0].AgentChoices.First(c => c.Llm != "claude");
                vm.Tabs[1].SelectedAgentChoice = other; // the row's Agent box
                var asked = new List<TabViewModel>();
                view.ChangeRequested += asked.Add;
                view.Pick(other, null);
                Dispatcher.UIThread.RunJobs();
                return (vm.Tabs[1].Llm, vm.Tabs[0].Llm, vm.Tabs[1].Model, vm.Tabs[0].Model, window.TerminalModel!.AgentModelText, asked.Count);
            }
            finally { window.Close(); }
        });
        Assert.NotEqual("claude", headerLlm);
        Assert.Equal(rowLlm, headerLlm);
        Assert.Equal(rowModel, headerModel);
        Assert.NotEqual("claude-opus-5-5", headerModel);
        Assert.Equal(Loc.Display("llm", headerLlm) + " · " + headerModel, text);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void ATabThatIsNotRunningIsOnlySavedNotRestarted()
    {
        var (asked, model) = UiSession.Run(() =>
        {
            var vm = Session(running: false);
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                var asked = 0;
                window.TerminalViewControl.ChangeRequested += _ => asked++;
                window.TerminalViewControl.Pick(null, vm.Tabs[0].Models.First(m => m != "claude-opus-5-5"));
                return (asked, vm.Tabs[0].Model);
            }
            finally { window.Close(); }
        });
        Assert.Equal(0, asked);
        Assert.NotEqual("claude-opus-5-5", model);
    }

    /// <summary>The menu's restart is the row's: an idle changed tab without a restartable session gets the row's own error.</summary>
    [Fact]
    public void ThePickRestartsThroughTheRowsOwnPathAndTheViewStaysOnTheTab()
    {
        var (shown, kind, focus) = UiSession.Run(() =>
        {
            var vm = Session(running: true);
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                window.TerminalViewControl.Pick(null, vm.Tabs[0].Models.First(m => m != "claude-opus-5-5"));
                Dispatcher.UIThread.RunJobs();
                return (window.TerminalViewTab, vm.Error.Kind, window.TerminalViewControl.IsEffectivelyVisible);
            }
            finally { window.Close(); }
        });
        Assert.Equal("Atlas", shown!.Name);
        Assert.Equal(ErrorKind.RestartUnavailable, kind);
        Assert.True(focus);
    }

    /// <summary>A pick while a restart waits for idle keeps the wait and the new choice; the row's button would cancel it.</summary>
    [Fact]
    public void ASecondPickWhileARestartWaitsKeepsTheWaitAndTheNewModel()
    {
        var (pending, model, error) = UiSession.Run(() =>
        {
            var vm = Session(running: true);
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                var tab = vm.Tabs[0];
                var models = tab.Models.Where(m => m != "claude-opus-5-5").ToList();
                tab.Model = models[0];
                tab.PendingRestart = true; // "when idle" chosen for the first pick
                window.TerminalViewControl.Pick(null, models[1]);
                Dispatcher.UIThread.RunJobs();
                return (tab.PendingRestart, tab.Model + "|" + models[1], vm.Error.Kind);
            }
            finally { window.Close(); }
        });
        Assert.True(pending);
        var parts = model.Split('|');
        Assert.Equal(parts[1], parts[0]);
        Assert.NotEqual(ErrorKind.RestartUnavailable, error);
    }
}
