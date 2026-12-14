using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class TerminalPaneSelectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("booster-pane-select-").FullName;
    private readonly string _language = Loc.Language;
    public TerminalPaneSelectionTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    public void Dispose() { Loc.Use(_language); TestFolder.Delete(_root); }

    private static MainViewModel Session()
    {
        var vm = new MainViewModel(new AppConfig
        {
            CheckForUpdates = false, MinimizeToTray = false, MainZoomAuto = false,
            Accounts = [new() { Id = "work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }],
            Tabs = [new() { Name = "Atlas", Directory = "/work/atlas", Llm = "claude", Model = "claude-opus-5-5", SubTabs = [new() { Name = "Review", Llm = "claude", Model = "claude-opus-5-5", Account = "work" }] },
                new() { Name = "Harbor", Directory = "/work/harbor", Llm = "codex" }, new() { Name = "Orion", Directory = "/work/orion", Llm = "claude" }]
        });
        vm.ShowSampleAgents(); vm.ShowSampleLimitsForAll();
        foreach (var row in vm.Tabs) { row.Track = new("/sample/tab.sh", "/sample", row.Id); row.LaunchedAs = row.ToConfig(forLaunch: true); row.SetState(TabState.Running, null, activity: Activity.Idle); }
        return vm;
    }
    private static void Settle(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
    private static void Key(Control control, Avalonia.Input.Key key) => control.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });

    [Fact]
    public void AgentArrowsAreProvisionalAndEnterChangesOnlyTheSubtab() => UiSession.Run(() =>
    {
        using var vm = Session(); var tab = vm.Tabs.Single(t => t.IsSubTab); using var model = TerminalViewModel.Sample(tab, false);
        var pane = new TerminalPaneView(); pane.Show(model, vm.Tabs.ToList()); var window = new Window { Width = 700, Height = 400, Content = pane };
        window.Show(); Settle(window);
        try
        {
            var changes = new List<TabViewModel>(); pane.ChangeRequested += (_, row) => changes.Add(row);
            pane.OpenAgentMenu(); Settle(window); var list = pane.FindControl<ListBox>("AgentList")!;
            var original = (tab.Llm, tab.Account, tab.Model); var parent = (tab.Parent!.Llm, tab.Parent.Account, tab.Parent.Model);
            Key(list, Avalonia.Input.Key.Down); Assert.Equal(original, (tab.Llm, tab.Account, tab.Model)); Assert.Empty(changes);
            var chosen = list.ItemsSource!.Cast<AgentChoice>().First(c => c.Llm == "claude" && c.AccountId == "");
            list.SelectedItem = chosen; Assert.Empty(changes); Key(list, Avalonia.Input.Key.Enter);
            Assert.Equal("", tab.Account); Assert.Single(changes); Assert.Same(tab, changes[0]); Assert.Equal(parent, (tab.Parent.Llm, tab.Parent.Account, tab.Parent.Model));
            Assert.False(pane.FindControl<Button>("AgentButton")!.Flyout!.IsOpen);
        }
        finally { window.Close(); }
    });
    [Fact]
    public void CustomModelIsOnlyCommittedExplicitlyAndSameChoiceDoesNotRestart() => UiSession.Run(() =>
    {
        using var vm = Session(); var tab = vm.Tabs[0]; using var model = TerminalViewModel.Sample(tab, false);
        var pane = new TerminalPaneView(); pane.Show(model, vm.Tabs.ToList()); var window = new Window { Width = 700, Height = 400, Content = pane };
        window.Show(); Settle(window);
        try
        {
            var changes = 0; pane.ChangeRequested += (_, _) => changes++;
            pane.OpenModelMenu(); Settle(window); var input = pane.FindControl<TextBox>("CustomModel")!; input.Text = " custom-review-model ";
            Assert.Equal("claude-opus-5-5", tab.Model); Assert.Equal(0, changes);
            Key(input, Avalonia.Input.Key.Enter); Assert.Equal("custom-review-model", tab.Model); Assert.Equal(1, changes);
            pane.Pick(null, "custom-review-model"); Assert.Equal(1, changes);
            pane.OpenModelMenu(); Settle(window); Assert.Equal("custom-review-model", input.Text);
            input.Text = "discarded-model"; pane.FindControl<Button>("ModelButton")!.Flyout!.Hide(); Assert.Equal("custom-review-model", tab.Model);
        }
        finally { window.Close(); }
    });
    [Theory]
    [InlineData(380)][InlineData(540)][InlineData(1000)]
    public void BothSelectorsAndQuotaFitEvenTheNarrowPane(int width) => UiSession.Run(() =>
    {
        using var vm = Session(); using var model = TerminalViewModel.Sample(vm.Tabs[0], false);
        var pane = new TerminalPaneView(); pane.Show(model, vm.Tabs.ToList()); var window = new Window { Width = width, Height = 400, Content = pane };
        window.Show(); Settle(window);
        try
        {
            var boxes = new[] { "AgentButton", "ModelButton", "UsageSlot" }.Select(name => pane.FindControl<Control>(name)!).ToList();
            foreach (var box in boxes)
            {
                Assert.True(box.IsEffectivelyVisible); Assert.True(box.Bounds.Width >= 24);
                var point = box.TranslatePoint(default, pane)!.Value;
                Assert.True(point.X >= 0 && point.X + box.Bounds.Width <= pane.Bounds.Width + 1, $"{box.Name} outside {width}px pane: {point.X} + {box.Bounds.Width}");
            }
            var agent = boxes[0].TranslatePoint(default, pane)!.Value; var modelAt = boxes[1].TranslatePoint(default, pane)!.Value;
            Assert.True(agent.X + boxes[0].Bounds.Width <= modelAt.X + 1); Assert.Equal(agent.Y, modelAt.Y, 1);
            Assert.Equal(vm.Tabs[0].SelectedAgentChoice!.MeterName, Avalonia.Automation.AutomationProperties.GetName(pane.FindControl<StatusPeekButton>("UsageCell")!));
        }
        finally { window.Close(); }
    });
    [Fact]
    public void RosterUsesTheSameQuotaObjectsAndPreservesUnknownAndLoadingNotes() => UiSession.Run(() =>
    {
        using var vm = Session(); using var model = TerminalViewModel.Sample(vm.Tabs[0], false);
        var pane = new TerminalPaneView(); pane.Show(model, vm.Tabs.ToList()); var window = new Window { Width = 800, Height = 600, Content = pane };
        window.Show(); Settle(window);
        try
        {
            pane.OpenAgentMenu(); Settle(window); var list = pane.FindControl<ListBox>("AgentList")!;
            Assert.Equal(vm.Tabs[0].AgentChoices, list.ItemsSource!.Cast<AgentChoice>());
            Assert.NotEmpty(list.GetVisualDescendants().OfType<AgentRosterEntryView>());
            Assert.Contains(list.ItemsSource!.Cast<AgentChoice>(), c => c.AccountId == "work" && c.HasRosterRows);
            pane.FindControl<Button>("AgentButton")!.Flyout!.Hide();
            var unknown = new AgentChoice("claude", "work", "Work", true, null, Note: new("Unknown", "Waiting for local reading", false));
            var roster = new AgentRosterEntryView { DataContext = unknown }; window.Content = roster; Settle(window);
            Assert.Contains(roster.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == unknown.RosterNote);
            Assert.DoesNotContain(roster.GetVisualDescendants().OfType<ProgressBar>(), p => p.IsEffectivelyVisible);
            var loading = unknown with { Note = new("Loading", "Reading account", false) }; roster.DataContext = loading; Settle(window);
            Assert.Contains(roster.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == loading.RosterNote);
        }
        finally { window.Close(); }
    });
    [Theory]
    [InlineData("sv", "single", "")][InlineData("en", "grid-2x2", "")]
    [InlineData("sv", "single", "agent")][InlineData("en", "grid-2x2", "model")]
    public void RenderNeutralViewsAndOpenSelectors(string language, string layout, string open) => UiSession.Run(() =>
    {
        Loc.Use(language); var vm = Session(); var window = new MainWindow(vm) { Width = 1300, Height = 860 }; window.Show(); Settle(window);
        try
        {
            window.OpenTerminalView(vm.Tabs[0], t => TerminalViewModel.Sample(t, false)); window.SetTerminalLayout(layout); Settle(window);
            var pane = window.TerminalViewControl.PaneViews[0];
            if (open == "agent") pane.OpenAgentMenu(); else if (open == "model") pane.OpenModelMenu(); Settle(window);
            if (Environment.GetEnvironmentVariable("BOOSTERAI_SELECTION_EVIDENCE") is not { Length: > 0 } directory) return;
            Directory.CreateDirectory(directory); AvaloniaHeadlessPlatform.ForceRenderTimerTick(1); Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame()!;
            var path = Path.Combine(directory, $"terminal-{layout}-{(open.Length == 0 ? "closed" : open)}-{language}.png");
            if (open.Length == 0) frame.Save(path);
            else
            {
                var list = pane.FindControl<ListBox>(open == "agent" ? "AgentList" : "ModelList")!;
                var menu = list.GetVisualAncestors().OfType<FlyoutPresenter>().First(); menu.UpdateLayout();
                using var popup = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(menu.Bounds.Width), (int)Math.Ceiling(menu.Bounds.Height))); popup.Render(menu);
                var button = pane.FindControl<Button>(open == "agent" ? "AgentButton" : "ModelButton")!;
                var at = button.TranslatePoint(new Point(0, button.Bounds.Height), window)!.Value;
                at = new(Math.Clamp(at.X, 8, Math.Max(8, window.ClientSize.Width - menu.Bounds.Width - 8)), Math.Clamp(at.Y + 2, 8, Math.Max(8, window.ClientSize.Height - menu.Bounds.Height - 8)));
                using var output = new RenderTargetBitmap(frame.PixelSize, frame.Dpi);
                using (var context = output.CreateDrawingContext()) { context.DrawImage(frame, new Rect(frame.Size)); context.DrawImage(popup, new Rect(popup.Size), new Rect(at, menu.Bounds.Size)); }
                output.Save(path);
            }
        }
        finally { window.Close(); }
    });
}
