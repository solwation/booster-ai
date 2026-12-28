using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The account page's current levels (#786) and the agent's settings on it (#787).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AgentPageSettingsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);
    private readonly string _root = Directory.CreateTempSubdirectory("bs-page-settings").FullName;
    private string Bashrc => Path.Combine(_root, ".bashrc");
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private MainViewModel Sample()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [] }) { LimitsClock = () => Now, PermissionConfigPath = Bashrc };
        vm.ShowSampleAgents();
        vm.ShowSampleLimitsForAll();
        vm.RefreshModelGauges();
        return vm;
    }

    private static AccountStatisticsViewModel Page(MainViewModel vm, string agent) => vm.AccountStatistics(vm.ModelGaugeItems.First(b => b.Agent == agent), sample: true);
    private static void Pick(AgentInfo agent, AgentMode mode) => agent.SelectedMode = agent.ModeChoices.Single(c => c.Mode == mode);

    [Fact]
    public void TheLevelsAreTheBoxesAndFollowIt()
    {
        Loc.Use("en");
        using var vm = Sample();
        var page = Page(vm, "codex");
        Assert.Same(vm.ModelGaugeItems.Single(b => b.Agent == "codex"), page.Levels);
        Assert.Equal("Codex", page.Title);
        Assert.StartsWith("Updated", page.LevelsNote);
        page.FollowLogin();
        var raised = new List<string?>();
        page.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        // The login expires while the page is open: its own notice says so, and the levels only when they were read.
        vm.ShowSampleOldLimits();
        Assert.Contains(nameof(page.LevelsNote), raised);
        Assert.True(page.NeedsLogin);
        Assert.DoesNotContain("log in", page.LevelsNote, StringComparison.OrdinalIgnoreCase);
        page.StopFollowingLogin();
        // Levels that are merely being read again say that.
        Assert.EndsWith(Loc.Get("account.limit.old.reading"), Page(vm, "agy").LevelsNote);
    }

    [Fact]
    public void AnUnknownLevelIsSaidAndNeverZero()
    {
        using var vm = new MainViewModel(new AppConfig { Tabs = [] });
        var page = vm.AccountStatistics(new ModelGaugeBox("codex", "", "", []), sample: true);
        Assert.False(page.Levels.Known);
        Assert.NotEqual("", page.LevelsMissing);
        Assert.False(page.HasLevelsNote);
        Assert.False(page.Settings.IsInstalled);
        Assert.Contains("Codex", page.SettingsMissing);
        Assert.False(page.CanOpenAccounts);
    }

    [Fact]
    public async Task AModeIsWrittenAfterTheQuestionAndThePageSaysSo()
    {
        using var vm = Sample();
        var page = Page(vm, "claude");
        Pick(page.Settings, AgentMode.Yolo);
        await page.ChangeModeAsync(page.Settings, _ => Task.FromResult(false), repair: false);
        Assert.False(File.Exists(Bashrc));
        Assert.Equal(AgentMode.AutoApprove, page.Settings.SelectedMode.Mode);
        Assert.False(page.HasSettingsResult);

        File.WriteAllText(Bashrc, Prerequisites.BlockStart + "\nalias claude='claude --permission-mode acceptEdits'\n" + Prerequisites.BlockEnd + "\n");
        Pick(page.Settings, AgentMode.Yolo);
        await page.ChangeModeAsync(page.Settings, _ => Task.FromResult(true), repair: false);
        Assert.Contains("--dangerously-skip-permissions", File.ReadAllText(Bashrc));
        Assert.Equal(vm.Status, page.SettingsResult);
        Assert.True(page.HasSettingsResult);
        Assert.False(page.SettingsFailed);
    }

    [Fact]
    public async Task AModeThatCannotBeWrittenSaysWhy()
    {
        using var vm = Sample();
        vm.ReadModeFile = _ => throw new IOException("locked-787");
        var page = Page(vm, "claude");
        Pick(page.Settings, AgentMode.Yolo);
        await page.ChangeModeAsync(page.Settings, _ => Task.FromResult(true), repair: false);
        Assert.True(page.SettingsFailed);
        Assert.Contains("locked-787", page.SettingsResult);
        Assert.Equal(AgentMode.AutoApprove, page.Settings.SelectedMode.Mode);
    }

    [Fact]
    public void PickingAModeOnThePageAsksOnceAndCancelPutsItBack() => UiSession.Run(() =>
    {
        using var vm = Sample();
        var window = new MainWindow(vm) { Width = 1100, Height = 900 };
        window.Show();
        try
        {
            window.OpenAccountStatistics(vm.ModelGaugeItems.First(b => b.Agent == "claude"), sample: true);
            Dispatcher.UIThread.RunJobs();
            var card = window.GetVisualDescendants().OfType<AgentSettingsCard>().Single();
            Assert.Empty(window.OwnedWindows);
            var box = card.FindControl<ComboBox>("ModeBox")!;
            Assert.Equal(AgentMode.AutoApprove, ((AgentModeChoice)box.SelectedItem!).Mode);
            box.SelectedItem = box.Items.Cast<AgentModeChoice>().Single(c => c.Mode == AgentMode.Yolo);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(window.OwnedWindows.OfType<ConfirmSetupWindow>()).Close(false);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(AgentMode.AutoApprove, ((AgentModeChoice)box.SelectedItem!).Mode);
            Assert.Empty(window.OwnedWindows);
            Assert.False(File.Exists(Bashrc));

            // Settings opens at the section, and a mode picked there is asked about there only.
            card.FindControl<Button>("ContextButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var settings = Assert.Single(window.OwnedWindows.OfType<SettingsWindow>());
            Assert.Equal(4, settings.SelectedTabIndex);
            var agent = vm.Setup.SelectedAgent!;
            Assert.Equal("claude", agent.Cli);
            Assert.True(agent.IsContext);
            agent.Section = 1;
            Dispatcher.UIThread.RunJobs();
            Pick(agent, AgentMode.Yolo);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(window.OwnedWindows.OfType<ConfirmSetupWindow>());
            Assert.Single(settings.OwnedWindows.OfType<ConfirmSetupWindow>()).Close(false);
            Dispatcher.UIThread.RunJobs();
            settings.Close();
        }
        finally { window.Close(); }
    });

    /// <summary>#788: no empty token or today card and no filters without effect for an agent without a token history.</summary>
    [Fact]
    public void AnAgentWithoutTokenHistoryHasNoEmptyCards() => UiSession.Run(() =>
    {
        using var vm = Sample();
        var window = new MainWindow(vm) { Width = 1100, Height = 900 };
        window.Show();
        try
        {
            void Shows(string agent, bool tokens)
            {
                var model = window.OpenAccountStatistics(vm.ModelGaugeItems.First(b => b.Agent == agent), sample: true);
                model.SetReport(tokens ? new(TokenReportState.Available, [new(Now.AddHours(-1), "m", null, 10, 5)]) : TokenReport.Without(TokenReportState.Unsupported), Now);
                Dispatcher.UIThread.RunJobs();
                var page = window.GetVisualDescendants().OfType<AccountStatisticsView>().Single();
                Assert.Equal(tokens, page.FindControl<Border>("TokenSection")!.IsEffectivelyVisible);
                Assert.Equal(tokens, page.FindControl<Border>("TodaySection")!.IsEffectivelyVisible);
                Assert.Equal(tokens, page.FindControl<WrapPanel>("TokenFilters")!.IsEffectivelyVisible);
                Assert.Equal(tokens, page.FindControl<Button>("RefreshButton")!.IsEffectivelyVisible);
                Assert.Equal(!tokens, page.FindControl<TextBlock>("NoTokenHistory")!.IsEffectivelyVisible);
                Assert.True(page.FindControl<ComboBox>("PeriodBox")!.IsEffectivelyVisible);
            }
            Shows("agy", false);
            Shows("claude", true);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(1000, 2, true)]
    [InlineData(694, 2, true)]
    [InlineData(693, 2, false)]
    [InlineData(1000, 1, false)]
    public void CardsStackWhenTheyWouldBeNarrow(double width, int cards, bool beside) => Assert.Equal(beside, SideBySidePanel.Beside(cards, width));
}
