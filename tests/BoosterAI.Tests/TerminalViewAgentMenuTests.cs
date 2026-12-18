using Avalonia.Controls;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The terminal header opens the shared detached Agent and Model chooser (#548).
/// Apply/cancel, pending restart and stale-session behavior are covered by AgentModelPickerTests.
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
                return (window.OwnedWindows.OfType<AgentModelPickerWindow>().Single().FindControl<ListBox>("AgentCards")!.ItemsSource!.Cast<PickerAgent>().Select(a => a.Choice).ToList(),
                    window.OwnedWindows.OfType<AgentModelPickerWindow>().Single().FindControl<ListBox>("ModelCards")!.ItemsSource!.Cast<PickerModel>().Select(m => m.Id).ToList(),
                    window.OwnedWindows.OfType<AgentModelPickerWindow>().Single().FindControl<ListBox>("AgentCards")!.SelectedItem, window.OwnedWindows.OfType<AgentModelPickerWindow>().Single().FindControl<ListBox>("ModelCards")!.SelectedItem,
                    vm.Tabs[0].AgentChoices.ToList(), vm.Tabs[0].Models.ToList(), ToolTip.GetTip(button), button.Focusable && button.IsTabStop);
            }
            finally { window.Close(); }
        });
        Assert.Equal(expectedAgents, agents);
        Assert.Equal(expectedModels, models);
        Assert.Contains("claude-opus-5-5", models);
        Assert.Equal("claude", ((PickerAgent)chosenAgent!).Choice.Llm);
        Assert.Equal("claude-opus-5-5", ((PickerModel)chosenModel!).Id);
        Assert.Equal("Välj Agent och Modell", tip);
        Assert.True(name);
    }

}
