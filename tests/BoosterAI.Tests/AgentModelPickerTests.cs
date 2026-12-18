using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class AgentModelPickerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-picker-").FullName;
    private readonly string _language = Loc.Language;
    public AgentModelPickerTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    public void Dispose() { Loc.Use(_language); TestFolder.Delete(_root); }
    private MainViewModel Create(bool running = true)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = _root, Llm = "claude", Model = "claude-opus-5-5" }, new() { Name = "Review", Directory = _root, Llm = "codex" }] });
        vm.ShowSampleAgents();
        var tab = vm.Tabs[0]; tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        if (running) tab.SetState(TabState.Running, null, activity: Activity.Idle);
        return vm;
    }
    private static AgentModelSelection Choice(TabViewModel tab) => new(tab.Llm, tab.Account, tab.Model);
    private static Task<PickerRestartAnswer> Cancel(TabConfig _, bool __) => Task.FromResult(new PickerRestartAnswer(RestartChoice.Cancel, null));

    [Fact]
    public Task BrowsingAgentAccountAndCustomModelNeverMutatesLiveChoiceAndCancelKeepsIt() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(); var tab = vm.Tabs[0]; var original = Choice(tab);
        using var picker = new AgentModelPickerViewModel(tab);
        picker.Agent = picker.Agents.First(a => a.Choice.Llm == "codex"); picker.Model = "custom-model-123";
        Assert.Equal(original, Choice(tab)); Assert.False(tab.IsChanged);
        Assert.False(await picker.ApplyAsync(Cancel, _ => Assert.Fail("Cancelled pick restarted")));
        Assert.Equal(original, Choice(tab)); Assert.False(tab.PendingRestart);
    });

    [Theory]
    [InlineData(RestartChoice.Now, Activity.Idle)]
    [InlineData(RestartChoice.Now, Activity.Busy)]
    public Task EveryRunningChangeAsksOnceAndCommitsOneTuple(RestartChoice answer, Activity activity) => UiSession.RunAsync(async () =>
    {
        using var vm = Create(); var tab = vm.Tabs[0]; tab.SetState(TabState.Running, null, activity: activity);
        var original = Choice(tab); using var picker = new AgentModelPickerViewModel(tab);
        picker.Agent = picker.Agents.First(a => a.Choice.Llm == "codex"); picker.Model = "gpt-custom";
        var expected = picker.Selection; var observations = new List<AgentModelSelection>(); var asked = 0; var restarted = 0;
        tab.PropertyChanged += (_, e) => { if (e.PropertyName is "Llm" or "Account" or "Model") observations.Add(Choice(tab)); };
        Assert.True(await picker.ApplyAsync((next, context) => { asked++; Assert.Equal(original, Choice(tab)); Assert.Equal(expected.Model, next.Model); return Task.FromResult(new PickerRestartAnswer(answer, false)); }, row => { Assert.Same(tab, row); restarted++; }));
        Assert.Equal(1, asked); Assert.Equal(answer == RestartChoice.Now ? 1 : 0, restarted);
        Assert.Equal(expected, Choice(tab)); Assert.NotEmpty(observations); Assert.All(observations, o => Assert.Equal(expected, o));
        Assert.False(tab.PendingRestart); Assert.False(await picker.ApplyAsync(Cancel));
    });

    [Fact]
    public Task ExistingPendingRestartIsReplacedOnlyAfterAnswerWithoutToggleCancel() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(); var tab = vm.Tabs[0]; tab.Model = "old-pending"; tab.PendingRestart = true;
        using var picker = new AgentModelPickerViewModel(tab); picker.Model = "new-pending";
        Assert.False(await picker.ApplyAsync(Cancel)); Assert.True(tab.PendingRestart); Assert.Equal("old-pending", tab.Model);
        Assert.True(await picker.ApplyAsync((_, _) => Task.FromResult(new PickerRestartAnswer(RestartChoice.Later, null))));
        Assert.False(tab.PendingRestart); Assert.Equal("new-pending", tab.Model);
    });

    [Theory]
    [InlineData("close")][InlineData("replace")][InlineData("choice")][InlineData("pending")][InlineData("dispose")][InlineData("reentrant")][InlineData("context")]
    public Task LateApprovalCannotApplyToChangedGeneration(string change) => UiSession.RunAsync(async () =>
    {
        using var vm = Create(); var tab = vm.Tabs[0]; using var picker = new AgentModelPickerViewModel(tab); picker.Model = "new-model";
        var gate = new TaskCompletionSource<PickerRestartAnswer>(); var restarted = 0;
        var apply = picker.ApplyAsync((_, _) => gate.Task, _ => restarted++); Assert.True(picker.Busy);
        if (change == "close") vm.Tabs.Remove(tab);
        if (change == "replace") tab.Track = new TabTrack("/s/lib", "/s", "replacement");
        if (change == "choice") tab.Model = "external-choice";
        if (change == "pending") tab.PendingRestart = true;
        if (change == "dispose") picker.Dispose();
        if (change == "context") tab.SendContext = true;
        if (change == "reentrant") { Assert.False(await picker.ApplyAsync(Cancel)); tab.SwitchPrompt = "new automatic switch"; }
        gate.SetResult(new(RestartChoice.Now, null)); Assert.False(await apply); Assert.Equal(0, restarted); Assert.NotEqual("new-model", tab.Model);
    });

    [Fact]
    public Task LogGenerationIsCheckedEvenBeforeTheUiPollSeesAnInPlaceRestart() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(); var tab = vm.Tabs[0]; tab.Session = new TabSession(_root, DateTime.UtcNow); tab.Track = tab.Session.NewTrack();
        var log = Path.Combine(tab.Session.Directory, tab.Track!.Id + ".log");
        File.WriteAllText(log, "1 start pid=42 starttime=1\n2 cli-start\n3 ready\n"); tab.RefreshInputState(tab.Session.ReadLog(tab.Track.Id), DateTime.UtcNow);
        using var picker = new AgentModelPickerViewModel(tab); picker.Model = "new-model";
        var gate = new TaskCompletionSource<PickerRestartAnswer>(); var apply = picker.ApplyAsync((_, _) => gate.Task, _ => Assert.Fail("Restarted stale CLI"));
        File.AppendAllText(log, "5 cli-start\n"); gate.SetResult(new(RestartChoice.Now, null)); Assert.False(await apply); Assert.NotEqual("new-model", tab.Model);
    });

    [Fact]
    public Task InactiveChoiceSavesWithoutQuestionAndSameChoiceDoesNothing() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(false); var tab = vm.Tabs[0]; using var picker = new AgentModelPickerViewModel(tab); picker.Model = "my-custom-model";
        Assert.True(await picker.ApplyAsync((_, _) => throw new Exception("Inactive choice asked"), _ => Assert.Fail("Inactive choice restarted")));
        Assert.Equal("my-custom-model", tab.Model);
        using var same = new AgentModelPickerViewModel(tab); Assert.True(await same.ApplyAsync((_, _) => throw new Exception("Same choice asked")));
    });

    [Fact]
    public Task RunningProjectShellRequiresSafeSeparateAction() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(); var tab = vm.Tabs[0]; tab.LaunchedAs!.Llm = Catalog.ShellOnly;
        using var picker = new AgentModelPickerViewModel(tab); picker.Model = "new-model";
        Assert.False(await picker.ApplyAsync((_, _) => throw new Exception("Unsafe restart asked"))); Assert.True(picker.HasError); Assert.NotEqual("new-model", tab.Model);
    });

    private static async Task<(bool Saved, int Asked, int Restarted, TabViewModel Tab)> ApplyWhileStarting(MainViewModel vm, RestartChoice choice, Action<TabViewModel>? during = null)
    {
        var tab = vm.Tabs[0]; tab.SetState(TabState.Starting, null);
        using var picker = new AgentModelPickerViewModel(tab); picker.Model = "new-model"; Assert.True(picker.CanApply);
        int asked = 0, restarted = 0;
        var saved = await picker.ApplyAsync((_, _) => { asked++; during?.Invoke(tab); return Task.FromResult(new PickerRestartAnswer(choice, null)); }, _ => restarted++);
        return (saved, asked, restarted, tab);
    }

    [Theory]
    [InlineData(RestartChoice.Now, true)]
    [InlineData(RestartChoice.Later, false)]
    public Task SelectionDuringStartupIsSavedAndAsked(RestartChoice choice, bool queued) => UiSession.RunAsync(async () =>
    {
        using var vm = Create(false);
        var (saved, asked, restarted, tab) = await ApplyWhileStarting(vm, choice);
        Assert.True(saved); Assert.Equal(1, asked); Assert.Equal("new-model", tab.Model);
        // Starting cannot be interrupted safely: "now" queues behind startup, it never restarts a half-started tab.
        Assert.Equal(0, restarted); Assert.Equal(queued, tab.PendingRestart);
        if (queued) { tab.SetState(TabState.Starting, null, activity: Activity.Unknown); Assert.True(tab.PendingRestart); tab.SetState(TabState.Running, null, activity: Activity.Idle); Assert.True(tab.PendingRestart); }
    });

    [Fact]
    public Task NowAfterStartupFinishedDuringQuestionRestartsOnce() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(false);
        var (saved, _, restarted, tab) = await ApplyWhileStarting(vm, RestartChoice.Now, t => t.SetState(TabState.Running, null, activity: Activity.Idle));
        Assert.True(saved); Assert.Equal(1, restarted); Assert.False(tab.PendingRestart);
    });

    [Fact]
    public Task StartupProgressKeepsPickerCurrentButCloseMakesItStale() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(false); var tab = vm.Tabs[0]; tab.SetState(TabState.Starting, null);
        using var picker = new AgentModelPickerViewModel(tab); picker.Model = "new-model";
        tab.SetState(TabState.Running, null, activity: Activity.Unknown);
        Assert.True(picker.IsCurrent); Assert.True(picker.CanApply);
        tab.SetState(TabState.Closed, 0);
        Assert.False(picker.IsCurrent); Assert.False(picker.CanApply); Assert.True(picker.HasError);
        Assert.False(await picker.ApplyAsync((_, _) => throw new Exception("Stale asked"))); Assert.NotEqual("new-model", tab.Model);
    });

    [Fact]
    public Task ClosingMeanwhileMakesStartingPickerStaleBeforeCommit() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(false);
        var (saved, _, _, tab) = await ApplyWhileStarting(vm, RestartChoice.Later, t => t.SetState(TabState.Closed, 0));
        Assert.False(saved); Assert.NotEqual("new-model", tab.Model);
    });

    [Fact]
    public Task UnsafeCustomModelCannotApply() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(); using var picker = new AgentModelPickerViewModel(vm.Tabs[0]); picker.Model = "bad;command";
        Assert.False(picker.CanApply); Assert.False(await picker.ApplyAsync(Cancel));
    });

    [Theory]
    [InlineData(false)][InlineData(true)]
    public void BothEntryPointsOpenSameWindowAndEscapeDiscards(bool terminal) => UiSession.Run(() =>
    {
        using var vm = Create(); var tab = vm.Tabs[0]; var original = Choice(tab); var window = new MainWindow(vm) { Width = 1400, Height = 880 }; window.Show();
        try
        {
            if (terminal) window.OpenTerminalView(tab, t => new TerminalViewModel(t, () => null));
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var button = terminal ? window.TerminalViewControl.PaneViews[0].FindControl<Button>("AgentButton")! : window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("agent-model-choice") && b.DataContext == tab);
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            var picker = Assert.Single(window.OwnedWindows.OfType<AgentModelPickerWindow>()); Assert.Same(tab, picker.Model.Tab);
            picker.Model.Model = "draft-only"; picker.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Dispatcher.UIThread.RunJobs();
            Assert.False(picker.IsVisible); Assert.Equal(original, Choice(tab));
        }
        finally { window.Close(); }
    });
    [Fact]
    public Task ExtraAccountAndSubtabChoicesRemainIndependent() => UiSession.RunAsync(async () =>
    {
        using var vm = new MainViewModel(new AppConfig
        {
            Accounts = [new() { Id = "work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }],
            Tabs = [new() { Name = "Atlas", Directory = _root, Llm = "claude", Model = "claude-opus-5-5", SubTabs = [new() { Name = "Review", Llm = "claude", Model = "claude-opus-5-5" }] }]
        });
        var main = Choice(vm.Tabs[0]); var child = vm.Tabs[1]; using var picker = new AgentModelPickerViewModel(child);
        picker.Agent = picker.Agents.Single(a => a.Choice.AccountId == "work"); picker.Model = "claude-sonnet-5-5";
        Assert.True(await picker.ApplyAsync(Cancel)); Assert.Equal(main, Choice(vm.Tabs[0])); Assert.Equal("work", child.Account);
        Assert.Equal("claude-sonnet-5-5", child.Model); Assert.Contains("Work", child.AgentModelChoiceText);
    });

    [Fact]
    public void MissingSavedAccountIsVisibleAndCannotFallBackToDefault() => UiSession.Run(() =>
    {
        using var vm = Create(false); vm.Tabs[0].Account = "removed"; using var picker = new AgentModelPickerViewModel(vm.Tabs[0]);
        Assert.Equal("removed", picker.Agent!.Choice.AccountId); Assert.False(picker.CanApply); Assert.Equal("removed", vm.Tabs[0].Account);
    });

    [Fact]
    public void DraftModelUsesItsOwnFableQuotaWithoutChangingTheLiveMeters() => UiSession.Run(() =>
    {
        using var vm = Create(); vm.ShowSampleLimitsForAll(); var tab = vm.Tabs[0]; using var picker = new AgentModelPickerViewModel(tab);
        var current = tab.AgentChoices.First(a => a.Llm == "claude" && a.AccountId == "").RosterRows.Select(r => r.Label).ToArray();
        picker.Model = "claude-fable-5-2";
        Assert.Contains(picker.Agent!.Choice.RosterRows, r => r.Label.Contains("Fable"));
        Assert.Equal(current, tab.AgentChoices.First(a => a.Llm == "claude" && a.AccountId == "").RosterRows.Select(r => r.Label));
        Assert.Equal("claude-opus-5-5", tab.Model);
        var draft = picker.Selection; tab.RaiseLlms(); Assert.Equal(draft, picker.Selection);
    });

    [Fact]
    public Task ManualChoiceClearsOldAutomaticContinuationOnlyAfterConsent() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(); var tab = vm.Tabs[0]; tab.SwitchedFrom = ("claude", "", "old-model"); tab.SwitchPrompt = "old continuation";
        using var picker = new AgentModelPickerViewModel(tab); picker.Model = "manual-model";
        Assert.False(await picker.ApplyAsync(Cancel)); Assert.Equal("old continuation", tab.SwitchPrompt); Assert.NotNull(tab.SwitchedFrom);
        Assert.True(await picker.ApplyAsync((_, _) => Task.FromResult(new PickerRestartAnswer(RestartChoice.Now, null)), _ => { }));
        Assert.Null(tab.SwitchPrompt); Assert.Null(tab.SwitchedFrom); Assert.Null(tab.PendingSwitch); Assert.Null(tab.AutoSwitch);
    });

    // #650: the Restart all question counts its busy tabs in the singular for one.
    [Fact]
    public void RestartAllHeadingCountsOneAndSeveralTabs() => UiSession.Run(() =>
    {
        Loc.Use("sv"); using var vm = Create();
        Assert.Equal("Starta om 1 flik som arbetar?", new ConfirmRestartWindow([vm.Tabs[0]]).Heading);
        Assert.Equal("Starta om 2 flikar som arbetar?", new ConfirmRestartWindow(vm.Tabs.Take(2).ToList()).Heading);
        Loc.Use("en");
        Assert.Equal("Restart 1 busy tab?", new ConfirmRestartWindow([vm.Tabs[0]]).Heading);
    });

    // #655: the body speaks of one agent for one tab and of several for more, whether they are known busy or not.
    [Theory]
    [InlineData("sv", Activity.Busy, "Agenten arbetar just nu. Omstart nu avbryter det den gör. Övriga flikar startas om direkt oavsett.",
        "Flera agenter arbetar just nu. Omstart nu avbryter det de gör. Övriga flikar startas om direkt oavsett.")]
    [InlineData("sv", Activity.Unknown, "BoosterAI kan inte avgöra om den här agenten arbetar just nu. Omstart avbryter allt den kan göra. Övriga flikar startas om direkt oavsett.",
        "BoosterAI kan inte avgöra om dessa agenter arbetar just nu. Omstart avbryter allt de kan göra. Övriga flikar startas om direkt oavsett.")]
    [InlineData("en", Activity.Busy, "The agent is working right now. Restarting now interrupts what it is doing. The other tabs restart right away either way.",
        "Several agents are working right now. Restarting now interrupts what they are doing. The other tabs restart right away either way.")]
    [InlineData("en", Activity.Unknown, "BoosterAI cannot tell whether this agent is working right now. Restarting interrupts anything it may be doing. The other tabs restart right away either way.",
        "BoosterAI cannot tell whether these agents are working right now. Restarting interrupts anything they may be doing. The other tabs restart right away either way.")]
    public void RestartAllBodyCountsOneAndSeveralTabs(string language, Activity activity, string one, string two) => UiSession.Run(() =>
    {
        Loc.Use(language); using var vm = Create();
        foreach (var tab in vm.Tabs.Take(2)) tab.SetState(TabState.Running, null, activity: activity);
        Assert.Equal(one, new ConfirmRestartWindow([vm.Tabs[0]]).Body);
        Assert.Equal(two, new ConfirmRestartWindow(vm.Tabs.Take(2).ToList()).Body);
    });

    [Theory]
    [InlineData("sv")][InlineData("en")]
    public void ConfirmationAndNarrowPaneRemainReadable(string language) => UiSession.Run(() =>
    {
        Loc.Use(language); using var vm = Create(); vm.ShowSampleLimitsForAll(); var tab = vm.Tabs[0];
        var host = new Window { Width = 460, Height = 400 }; var pane = new TerminalPaneView(); var terminal = new TerminalViewModel(tab, () => null);
        pane.Show(terminal, vm.Tabs); host.Content = pane; host.Show();
        try
        {
            Dispatcher.UIThread.RunJobs(); host.UpdateLayout();
            var usage = pane.FindControl<Panel>("UsageSlot")!; Assert.True(usage.IsEffectivelyVisible); Assert.True(usage.Bounds.Height > 0);
            Assert.Equal(1, Grid.GetRow(usage));
            var next = tab.ToConfig(forLaunch: true); next.Model = "claude-sonnet-5-5";
            var question = new ConfirmRestartWindow(tab, next, true); question.Show(host);
            try
            {
                Dispatcher.UIThread.RunJobs(); question.UpdateLayout();
                Assert.Contains(next.Model, question.Detail); Assert.True(question.ShowContext);
                if (Environment.GetEnvironmentVariable("BOOSTERAI_PICKER_EVIDENCE") is { Length: > 0 } folder)
                {
                    Directory.CreateDirectory(folder); AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    using var frame = question.CaptureRenderedFrame(); Assert.NotNull(frame); frame.Save(Path.Combine(folder, "restart-" + language + ".png"));
                    using var narrow = host.CaptureRenderedFrame(); Assert.NotNull(narrow); narrow.Save(Path.Combine(folder, "narrow-" + language + ".png"));
                }
            }
            finally { question.Close(); }
        }
        finally { host.Close(); terminal.Dispose(); }
    });

    [Fact]
    public Task AppliedChoiceUsesExistingRestartPathAndTerminalHeaderFollows() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(); var tab = vm.Tabs[0]; using var terminal = new TerminalViewModel(tab, () => null);
        using var picker = new AgentModelPickerViewModel(tab); picker.Model = "claude-sonnet-5-5";
        Assert.True(await picker.ApplyAsync((_, _) => Task.FromResult(new PickerRestartAnswer(RestartChoice.Now, null))));
        Assert.Equal(ErrorKind.RestartUnavailable, vm.Error.Kind); // synthetic tab has no restartable real shell
        Assert.Contains("claude-sonnet-5-5", terminal.AgentModelText); Assert.Equal("codex", vm.Tabs[1].Llm);
    });

    [Fact]
    public Task ChangedMirrorStreamRejectsApprovalEvenWithIdenticalCliStartTime() => UiSession.RunAsync(async () =>
    {
        using var vm = Create(); var tab = vm.Tabs[0]; tab.Session = new TabSession(_root, DateTime.UtcNow); tab.Track = tab.Session.NewTrack();
        var log = Path.Combine(tab.Session.Directory, tab.Track!.Id + ".log");
        var screen = Path.Combine(tab.Session.Directory, tab.Track.Id + ".screen");
        File.WriteAllText(log, "1 start pid=42 starttime=1\n2 cli-start\n3 mirror-ready protocol=1\n4 ready\n");
        File.WriteAllText(screen, new MirrorHeader("first", 0, 80, 24, false, null, 0).Format());
        tab.RefreshInputState(tab.Session.ReadLog(tab.Track.Id), DateTime.UtcNow);
        using var picker = new AgentModelPickerViewModel(tab); picker.Model = "new-model";
        var gate = new TaskCompletionSource<PickerRestartAnswer>(); var apply = picker.ApplyAsync((_, _) => gate.Task, _ => Assert.Fail("Restarted replaced stream"));
        File.WriteAllText(screen, new MirrorHeader("replacement", 0, 80, 24, false, null, 0).Format());
        gate.SetResult(new(RestartChoice.Now, null)); Assert.False(await apply); Assert.NotEqual("new-model", tab.Model);
    });

    [Fact]
    public void UpdatingLaunchedAsNotifiesChangedStatusAndReloadControls() => UiSession.Run(() =>
    {
        Loc.Use("en");
        using var vm = Create(); var tab = vm.Tabs[0];
        var window = new MainWindow(vm) { Width = 1400, Height = 860 }; window.Show();
        try
        {
            window.OpenTerminalView(tab, t => new TerminalViewModel(t, () => null));
            Dispatcher.UIThread.RunJobs();
            var paneBtn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("RestartButton")!;
            var rowBtn = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("reload") && b.DataContext == tab);
            Assert.False(paneBtn.IsVisible); Assert.False(rowBtn.IsVisible);

            var notified = new HashSet<string>();
            tab.PropertyChanged += (_, e) => { if (e.PropertyName is { } name) notified.Add(name); };
            var running = LiveModelSwitch.Switched(tab.LaunchedAs!, "claude-sonnet-5-5", null);
            tab.LaunchedAs = running;
            Dispatcher.UIThread.RunJobs();

            Assert.True(tab.IsChanged); Assert.True(tab.ShowReload);
            Assert.Equal(Loc.Get("tabstate.changed"), tab.StatusText);
            Assert.Contains(nameof(TabViewModel.IsChanged), notified);
            Assert.Contains(nameof(TabViewModel.ShowReload), notified);
            Assert.Contains(nameof(TabViewModel.StatusText), notified);
            Assert.Contains(nameof(TabViewModel.RestartTip), notified);
            Assert.Contains(nameof(TabViewModel.CanRestart), notified);
            Assert.Contains(nameof(TabViewModel.ReloadName), notified);
            Assert.False(tab.SetState(TabState.Running, null, activity: Activity.Idle));
            Assert.True(paneBtn.IsVisible); Assert.Contains("changed", paneBtn.Classes);
            Assert.True(rowBtn.IsVisible);
        }
        finally { window.Close(); }
    });

    // #671: the view model keeps the same list and entries through a model, effort or agent-list change; only their content follows.
    [Fact]
    public void ModelEffortAndListRefreshKeepTheSameAgentEntries() => UiSession.Run(() =>
    {
        using var vm = Create(); vm.ShowSampleLimitsForAll(); var tab = vm.Tabs[0]; using var picker = new AgentModelPickerViewModel(tab);
        var list = picker.Agents; var codex = picker.Agents.First(a => a.Choice.Llm == "codex"); picker.Agent = codex;
        var entries = picker.Agents.ToList(); var raised = new List<string?>(); picker.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        picker.Model = picker.Models.Last().Id; picker.Effort = picker.Efforts.Last().Id; tab.RaiseLlms(); vm.ShowSampleLimitsForAll();
        Assert.Same(list, picker.Agents); Assert.Equal(entries, picker.Agents); Assert.Same(codex, picker.Agent);
        Assert.DoesNotContain(nameof(AgentModelPickerViewModel.Agents), raised); Assert.DoesNotContain(nameof(AgentModelPickerViewModel.Agent), raised);
        // The AI assistant's picker (#670) refreshes the same way.
        using var assistant = new AgentModelPickerViewModel(vm); var other = assistant.Agents.First(a => !ReferenceEquals(a, assistant.Agent));
        assistant.Agent = other; var assistantList = assistant.Agents; var assistantEntries = assistant.Agents.ToList();
        assistant.Model = assistant.Models.Last().Id; assistant.Effort = assistant.Efforts.Last().Id;
        Assert.Same(assistantList, assistant.Agents); Assert.Equal(assistantEntries, assistant.Agents); Assert.Same(other, assistant.Agent);
    });

    // #671: choosing a Modell (or effort), or a refreshed agent/quota list, gave the open window's agent list new items, so it dropped
    // the selected agent (and selected the tab's current one instead) and jumped to another scroll position.
    [Fact]
    public void ModelEffortAndListRefreshKeepTheSelectedAgentAndScrollPosition() => UiSession.Run(() =>
    {
        using var vm = new MainViewModel(new AppConfig
        {
            Accounts = [.. new[] { "Work", "Private", "Lab", "Night" }.Select(n => new AgentAccount { Id = n.ToLowerInvariant(), Agent = "claude", Name = n, Directory = "~/.claude-" + n.ToLowerInvariant() }),
                new() { Id = "team", Agent = "codex", Name = "Team", Directory = "~/.codex-team" }],
            Tabs = [new() { Name = "Atlas", Directory = _root, Llm = "codex", Model = "gpt-5.5" }]
        });
        vm.ShowSampleAgents(); vm.ShowSampleLimitsForAll(); var tab = vm.Tabs[0];
        var window = new AgentModelPickerWindow(new AgentModelPickerViewModel(tab)) { Width = 1000, Height = 600 }; window.Show();
        try
        {
            var picker = window.Model; var list = window.FindControl<ListBox>("AgentCards")!;
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var scroller = list.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height, "The agent list must scroll for this test");
            // A real click on an entry further down, the way a user picks it.
            var target = picker.Agents.Single(a => a.Is("claude", "night"));
            list.ScrollIntoView(target); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var card = (Control)list.ContainerFromItem(target)!;
            var at = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left);
            var items = list.ItemsSource; var offset = scroller.Offset;
            void Kept(string step)
            {
                Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                Assert.True(picker.Agent?.Is("claude", "night") == true, step + ": the draft's agent is " + picker.Agent?.Name);
                Assert.True(ReferenceEquals(picker.Agent, list.SelectedItem), step + ": the list selects " + list.SelectedItem);
                Assert.Same(items, list.ItemsSource);
                Assert.True(offset == scroller.Offset, step + ": the list scrolled from " + offset + " to " + scroller.Offset);
            }
            Kept("agent click"); Assert.True(offset.Y > 0);
            var models = window.FindControl<ListBox>("ModelCards")!;
            models.SelectedItem = picker.Models.First(m => m.Id != picker.Model); Kept("model");
            picker.Model = "claude-fable-5-2"; Kept("Fable model");
            Assert.Contains(picker.Agent!.Choice.RosterRows, r => r.Label.Contains("Fable"));
            var efforts = window.FindControl<ListBox>("EffortCards")!;
            efforts.SelectedItem = picker.Efforts.First(e => e.Id != picker.Effort); Kept("effort");
            tab.RaiseLlms(); Kept("agent list refresh");
            vm.ShowSampleLimitsForAll(); Kept("quota reading");
            Assert.True(picker.CanApply); Assert.False(picker.HasError);
            // An account added meanwhile joins the list without replacing it; the selected one is kept.
            var added = vm.AddAccount("codex", "Extra"); Kept("account added");
            Assert.Contains(picker.Agents, a => a.Is("codex", added.Id));
            // The selected account removed meanwhile: it stays selected and says why it cannot be used, instead of vanishing.
            vm.RemoveAccount(vm.AccountsFor("claude").Single(a => a.Id == "night"));
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(picker.Agent is { Unavailable: true } && picker.Agent.Is("claude", "night"));
            Assert.Same(picker.Agent, list.SelectedItem); Assert.False(picker.CanApply);
            Assert.True(picker.HasError); Assert.Contains("Night", picker.Error);
            // Choosing another agent drops the unavailable entry from the list.
            picker.Agent = picker.Agents.Single(a => a.Is("claude", "work")); Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(picker.Agents, a => a.Is("claude", "night")); Assert.Same(picker.Agent, list.SelectedItem);
            Assert.True(picker.CanApply); Assert.False(picker.HasError);
        }
        finally { window.Close(); }
    });
}
