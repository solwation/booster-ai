using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The header's agent button opens a filled menu the way a click does (#394), and shows the tab's account beside the agent (#397).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewAgentButtonTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview-button").FullName;
    private readonly string _language = Loc.Language;

    public TerminalViewAgentButtonTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static MainViewModel Session(bool work)
    {
        var vm = new MainViewModel(new AppConfig
        {
            Accounts = work ? [new() { Id = "claude-work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }] : [],
            DefaultAccountNames = work ? new() { ["claude"] = "Privat" } : [],
            Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5", Account = work ? "claude-work" : "", Enabled = true }],
        });
        foreach (var tab in vm.Tabs)
        {
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Name);
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
        }
        return vm;
    }

    [Fact]
    public void AClickOnTheButtonOpensTheMenuWithItsChoices()
    {
        var (agents, models, chosenAgent, chosenModel, picks, tabModel) = UiSession.Run(() =>
        {
            var vm = Session(work: true);
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                var view = window.TerminalViewControl;
                var button = view.PaneViews[0].FindControl<Button>("AgentButton")!;
                // A real mouse click, not OpenAgentMenu: the way a user opens it.
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var at = button.TranslatePoint(new Avalonia.Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseDown(at, Avalonia.Input.MouseButton.Left);
                window.MouseUp(at, Avalonia.Input.MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                var agentList = view.PaneViews[0].FindControl<ListBox>("AgentList")!;
                Assert.True(button.Flyout!.IsOpen);
                Assert.False(view.PaneViews[0].FindControl<Button>("ModelButton")!.Flyout!.IsOpen);
                view.PaneViews[0].OpenModelMenu();
                Dispatcher.UIThread.RunJobs();
                var modelList = view.PaneViews[0].FindControl<ListBox>("ModelList")!;
                var asked = 0;
                view.ChangeRequested += _ => asked++;
                return (agentList.ItemsSource!.Cast<AgentChoice>().ToList(), modelList.ItemsSource!.Cast<string>().ToList(),
                    agentList.SelectedItem, modelList.SelectedItem, asked, vm.Tabs[0].Model);
            }
            finally { window.Close(); }
        });
        Assert.True(agents.Count >= 2);
        Assert.Contains(agents, a => a.AccountName == "Work");
        Assert.NotEmpty(models);
        Assert.Equal("claude-work", ((AgentChoice)chosenAgent!).AccountId);
        Assert.Equal("claude-opus-5-5", chosenModel);
        Assert.Equal(0, picks); // filling the lists is no pick
        Assert.Equal("claude-opus-5-5", tabModel);
    }

    [Fact]
    public void TheHeaderShowsTheAccountOfAnAgentWithSeveralAccountsAndFollowsAChange()
    {
        var (label, shown, name, afterLabel, afterShown, afterName) = UiSession.Run(() =>
        {
            var vm = Session(work: true);
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                var view = window.TerminalViewControl;
                Dispatcher.UIThread.RunJobs();
                var button = view.PaneViews[0].FindControl<Button>("AgentButton")!;
                var text = view.PaneViews[0].FindControl<TextBlock>("AccountTextBlock")!;
                var pill = view.PaneViews[0].FindControl<Border>("AccountPill")!;
                var before = (text.Text, pill.IsVisible, Avalonia.Automation.AutomationProperties.GetName(button));
                vm.Tabs[0].Account = "";
                Dispatcher.UIThread.RunJobs();
                return (before.Text, before.IsVisible, before.Item3, text.Text, pill.IsVisible, Avalonia.Automation.AutomationProperties.GetName(button));
            }
            finally { window.Close(); }
        });
        Assert.Equal("Work", label);
        Assert.True(shown);
        Assert.Contains("Work", name);
        Assert.Equal("Privat", afterLabel);
        Assert.True(afterShown);
        Assert.Contains("Privat", afterName);
    }

    [Fact]
    public void WithASingleAccountThereIsNoLabel()
    {
        var (shown, name) = UiSession.Run(() =>
        {
            var vm = Session(work: false);
            var window = new MainWindow(vm);
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var view = window.TerminalViewControl;
                return (view.PaneViews[0].FindControl<Border>("AccountPill")!.IsVisible, Avalonia.Automation.AutomationProperties.GetName(view.PaneViews[0].FindControl<Button>("AgentButton")!));
            }
            finally { window.Close(); }
        });
        Assert.False(shown);
        Assert.Equal("claude", name);
    }
}
