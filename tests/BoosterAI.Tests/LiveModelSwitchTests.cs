using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;
using Activity = BoosterAI.Activity;

namespace BoosterAI.Tests;

/// <summary>#615: switching only Modell or effort in a running tab with the CLI's own command, without a restart.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class LiveModelSwitchTests : IDisposable
{
    private static readonly long Idle = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds();
    private static readonly string CodexInput = new string('\u000b', 32) + new string('\u0015', 32);
    private readonly string _root = Directory.CreateTempSubdirectory("bs-live-switch-").FullName;
    private readonly string _language = Loc.Language;
    public LiveModelSwitchTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    public void Dispose() { Loc.Use(_language); TestShell.StopLeftovers(_root); TestFolder.Delete(_root); }

    private static TabConfig Launch(string llm, string model = Catalog.StandardModel, string effort = Catalog.StandardEffort) =>
        new() { Llm = llm, Model = model, Effort = effort };

    [Fact]
    public void ClaudeTypesModelThenEffortAndUsesItsResetNamesForStandard()
    {
        var from = Launch("claude", "claude-opus-5-5", "high");
        Assert.Equal(["/model claude-sonnet-5-5"], LiveModelSwitch.Plan(from, Launch("claude", "claude-sonnet-5-5", "high"))!.Select(s => s.Command));
        Assert.Equal(["/effort low"], LiveModelSwitch.Plan(from, Launch("claude", "claude-opus-5-5", "low"))!.Select(s => s.Command));
        Assert.Equal(["/model default"], LiveModelSwitch.Plan(from, Launch("claude", Catalog.StandardModel, "high"))!.Select(s => s.Command));
        // Standard effort is pinned by CLAUDE_CODE_EFFORT_LEVEL at launch, which /effort cannot change: to or from it restarts.
        Assert.Null(LiveModelSwitch.Plan(from, Launch("claude")));
        Assert.Null(LiveModelSwitch.Plan(Launch("claude", "claude-opus-5-5"), Launch("claude", "claude-opus-5-5", "high")));
        Assert.Equal(["/model claude-sonnet-5-5"], LiveModelSwitch.Plan(Launch("claude", "claude-opus-5-5"), Launch("claude", "claude-sonnet-5-5"))!.Select(s => s.Command));
        Assert.Null(LiveModelSwitch.Plan(from, Launch("claude", "claude-opus-5-5", "high")));
    }

    [Fact]
    public void CodexCarriesTheEffortOnModelAndNeedsANamedModel()
    {
        var from = Launch("codex", "gpt-6.2-sol");
        Assert.Equal(["/model gpt-6.2-sol --reasoning=high"], LiveModelSwitch.Plan(from, Launch("codex", "gpt-6.2-sol", "high"))!.Select(s => s.Command));
        Assert.Equal(["/model gpt-5.6-sol"], LiveModelSwitch.Plan(from, Launch("codex", "gpt-5.6-sol"))!.Select(s => s.Command));
        // codex has no name for the configured default: Standard restarts.
        Assert.Null(LiveModelSwitch.Plan(from, Launch("codex")));
    }

    [Theory]
    [InlineData("agy")][InlineData("aider")][InlineData(Catalog.ShellOnly)][InlineData("openhands")]
    public void UnsupportedAgentsKeepTheRestart(string llm) =>
        Assert.Null(LiveModelSwitch.Plan(Launch(llm, "a"), Launch(llm, "b")));

    [Fact]
    public void AgentAccountRunOnceAndModelBoundLaunchSettingsKeepTheRestart()
    {
        var from = Launch("claude", "claude-opus-5-5");
        Assert.Null(LiveModelSwitch.Plan(from, Launch("codex", "gpt-6.2-sol")));
        var account = Launch("claude", "claude-sonnet-5-5"); account.AccountDirectory = "~/.claude-work";
        Assert.Null(LiveModelSwitch.Plan(from, account));
        var compact = Launch("claude", "claude-sonnet-5-5"); compact.CompactTokens = 400_000;
        Assert.Null(LiveModelSwitch.Plan(from, compact));
        var once = Launch("claude", "claude-opus-5-5"); once.Command = "/review"; once.NonInteractive = true;
        Assert.Null(LiveModelSwitch.Plan(once, Launch("claude", "claude-sonnet-5-5")));
        Assert.Null(LiveModelSwitch.Plan(from, Launch("claude", "bad;model")));
    }

    [Theory]
    [InlineData(Catalog.StandardModel, Catalog.StandardEffort, "--model default", true)]
    [InlineData(Catalog.StandardModel, "high", "--model default", false)]
    [InlineData("claude-opus-5-5", Catalog.StandardEffort, "--model 'claude-opus-5-5'", true)]
    [InlineData("claude-opus-5-5", "high", "--model 'claude-opus-5-5'", false)]
    public void AStandardClaudeTabPinsClaudesOwnDefaultsNotTheAccountsSavedOnes(string model, string effort, string modelArg, bool pinnedEffort)
    {
        // claude's /model and /effort save their pick in the account's settings.json; a Standard tab must not inherit it (#615).
        var script = Launcher.TabScript(new TabConfig { Name = "T", Directory = "~/proj", Llm = "claude", Model = model, Effort = effort });
        Assert.Contains(modelArg, script);
        Assert.Equal(pinnedEffort, script.Contains(Launcher.ClaudeStandardEffort + " "));
        Assert.Equal(!pinnedEffort, script.Contains("--effort " + Launcher.Quote(effort)));
    }

    [Fact]
    public void CodexStandardLaunchIsUnchangedSinceItsModelCommandSavesNothing()
    {
        var script = Launcher.TabScript(new TabConfig { Name = "T", Directory = "~/proj", Llm = "codex" });
        Assert.DoesNotContain("--model", script); Assert.DoesNotContain("-m ", script);
        Assert.DoesNotContain("model_reasoning_effort", script); Assert.DoesNotContain("CLAUDE_CODE_EFFORT_LEVEL", script);
    }

    [Fact]
    public void ConfirmationIsReadThroughEscapesAndPiecesAndRefusalsEndTheWait()
    {
        var claude = LiveModelSwitch.Plan(Launch("claude", "claude-opus-5-5", "high"), Launch("claude", "claude-sonnet-5-5", "xhigh"))!;
        // As claude 2.1.351 drew it in a pty (docs/DETAILS.md).
        Assert.Equal(LiveModelSwitch.Outcome.Confirmed, LiveModelSwitch.Check(claude[0], "\u001b[2K  ⎿  \u001b[1mSet model to\u001b[22m Sonnet 5.5 and saved as your default"));
        Assert.Equal(LiveModelSwitch.Outcome.Pending, LiveModelSwitch.Check(claude[0], "❯ /model claude-sonnet-5-5"));
        Assert.Equal(LiveModelSwitch.Outcome.Rejected, LiveModelSwitch.Check(claude[0], "⎿  Authentication failed. Please check your API credentials."));
        Assert.Equal(LiveModelSwitch.Outcome.Pending, LiveModelSwitch.Check(claude[1], "Set effort level to high (saved as your default)"));
        Assert.Equal(LiveModelSwitch.Outcome.Confirmed, LiveModelSwitch.Check(claude[1], "Set effort level to\u001b[1Cxhigh (saved as your default)"));
        var codex = LiveModelSwitch.Plan(Launch("codex", "gpt-6.2-sol"), Launch("codex", "gpt-6.2-sol", "high"))!.Single();
        Assert.Equal(LiveModelSwitch.Outcome.Confirmed, LiveModelSwitch.Check(codex, "• Model changed to gpt-6.2-sol high for this session only"));
        Assert.Equal(LiveModelSwitch.Outcome.Pending, LiveModelSwitch.Check(codex, "• Model changed to gpt-6.2-sol xhigh for this session only"));
        Assert.Equal(LiveModelSwitch.Outcome.Rejected, LiveModelSwitch.Check(codex, "■ Model 'gpt-6.2-sol' is unavailable. Use /model to see available models."));
    }

    /// <summary>A running tab of a real session folder whose log names this test process, with a fake mirror: keys and output.</summary>
    private sealed class LiveTab
    {
        public readonly MainViewModel Vm;
        public readonly List<string> Keys = [];
        public readonly Queue<string> Replies = new();
        private string _pending = "";
        public TabViewModel Row => Vm.Tabs[0];
        public string Log => Path.Combine(Row.Session!.Directory, Row.Track!.Id + ".log");

        public LiveTab(string root, string llm, string model, string effort, string events)
        {
            Vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = root, Llm = llm, Model = model, Effort = effort }] });
            Vm.ShowSampleAgents();
            Row.LaunchedAs = Row.ToConfig(forLaunch: true);
            Row.Session = new TabSession(root, DateTime.UtcNow);
            Row.Track = Row.Session.NewTrack()!;
            var pid = Environment.ProcessId;
            var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{pid}/stat"));
            File.WriteAllText(Log, $"1 start pid={pid} starttime={start}\n2 cli-start\n3 mirror-ready protocol=1\n" + events);
            // Enter answers with the next scripted reply, as the CLI's output after the command.
            Vm.ContextKeys = _ => text => { Keys.Add(text); if (text is "\r" && Replies.Count > 0) _pending += Replies.Dequeue(); };
            Vm.SwitchOutput = _ => () => { var text = _pending; _pending = ""; return text; };
            Vm.ContextDelay = _ => Task.CompletedTask;
            Poll();
        }

        public void Poll()
        {
            var log = Row.Session!.ReadLog(Row.Track!.Id)!;
            Row.SetState(TabState.Running, null, activity: log.Activity);
            Row.SetApproval(log.ApprovalAt, null);
            Row.RefreshInputState(log, DateTime.UtcNow);
        }
    }

    private static string IdleEvents => $"{Idle - 1000} busy\n{Idle} idle\n";

    private static async Task<(bool Saved, int Asked)> Pick(LiveTab tab, string model, string? effort = null, RestartChoice answer = RestartChoice.Later)
    {
        using var picker = new AgentModelPickerViewModel(tab.Row);
        picker.Model = model; if (effort is not null) picker.Effort = effort;
        Assert.True(picker.CanApply);
        var asked = 0;
        var saved = await picker.ApplyAsync((_, _) => { asked++; return Task.FromResult(new PickerRestartAnswer(answer, null)); }, _ => Assert.Fail("Restarted"));
        return (saved, asked);
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task AnIdleClaudeSwitchesLiveAndTheTabFollowsOnlyAfterConfirmation() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        Loc.Use("en");
        var tab = new LiveTab(_root, "claude", "claude-opus-5-5", "high", IdleEvents);
        tab.Replies.Enqueue("⎿  Set model to Sonnet 5.5 and saved as your default for new sessions");
        tab.Replies.Enqueue("⎿  Set effort level to low (saved as your default for new sessions)");
        var (saved, asked) = await Pick(tab, "claude-sonnet-5-5", "low");
        Assert.True(saved); Assert.Equal(0, asked);
        Assert.Equal([ContextCommand.EmptyInput + "/model claude-sonnet-5-5", "\r", ContextCommand.EmptyInput + "/effort low", "\r"], tab.Keys);
        Assert.Equal(("claude-sonnet-5-5", "low"), (tab.Row.Model, tab.Row.Effort));
        // Quotas, automatic switches and the handoff read the running CLI's launch: it follows, so no restart is marked.
        Assert.Equal(("claude-sonnet-5-5", "low"), (tab.Row.LaunchedAs!.Model, tab.Row.LaunchedAs.Effort));
        Assert.False(tab.Row.IsChanged); Assert.False(tab.Row.PendingRestart);
        Assert.Contains("claude-sonnet-5-5", File.ReadAllText(Path.Combine(tab.Row.Session!.Directory, tab.Row.Track!.Id + ".tab.json")));
        Assert.Equal(Loc.Format("agentPicker.live.done", "Atlas", "claude-sonnet-5-5 · low"), tab.Vm.Status);
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task ALiveSwitchIsSavedAndTheNextStartLaunchesWithIt() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "claude", "claude-opus-5-5", "high", IdleEvents);
        tab.Replies.Enqueue("Set model to Sonnet 5.5 and saved as your default for new sessions");
        tab.Replies.Enqueue("Set effort level to low (saved as your default for new sessions)");
        Assert.True((await Pick(tab, "claude-sonnet-5-5", "low")).Saved);
        tab.Vm.Dispose();

        // A new BoosterAI reads the saved config: the tab remembers its own choice and its next start passes it.
        var saved = ConfigStore.Load().Tabs.Single(t => t.Name == "Atlas");
        Assert.Equal(("claude-sonnet-5-5", "low"), (saved.Model, saved.Effort));
        using var reloaded = new MainViewModel(ConfigStore.Load());
        var script = Launcher.TabScript(reloaded.Tabs.Single(t => t.Name == "Atlas").ToConfig(forLaunch: true));
        Assert.Contains("--model " + Launcher.Quote("claude-sonnet-5-5"), script);
        Assert.Contains("--effort " + Launcher.Quote("low"), script);
        Assert.DoesNotContain(Launcher.ClaudeStandardEffort, script);
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task CodexSwitchesWithOneCommand() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "codex", "gpt-6.2-sol", Catalog.StandardEffort, IdleEvents);
        tab.Replies.Enqueue("• Model changed to gpt-6.2-sol xhigh for this session only");
        var (saved, asked) = await Pick(tab, "gpt-6.2-sol", "xhigh");
        Assert.True(saved); Assert.Equal(0, asked);
        Assert.Equal([CodexInput + "/model gpt-6.2-sol --reasoning=xhigh", "\r"], tab.Keys);
        Assert.Equal("xhigh", tab.Row.Effort); Assert.Equal("xhigh", tab.Row.LaunchedAs!.Effort);
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task AnUnsupportedAgentGetsTheRestartQuestionAndNoKeys() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "agy", Catalog.StandardModel, Catalog.StandardEffort, IdleEvents);
        var model = Catalog.ModelsFor("agy").First(m => m != Catalog.StandardModel);
        var (saved, asked) = await Pick(tab, model);
        Assert.True(saved); Assert.Equal(1, asked); Assert.Empty(tab.Keys);
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task ABusyTabGetsNoTextAndTheRestartQuestion() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "claude", "claude-opus-5-5", Catalog.StandardEffort, $"{Idle} busy\n");
        tab.Replies.Enqueue("Set model to Sonnet 5.5");
        var (saved, asked) = await Pick(tab, "claude-sonnet-5-5", answer: RestartChoice.Later);
        Assert.True(saved); Assert.Equal(1, asked); Assert.Empty(tab.Keys);
        Assert.False(tab.Row.PendingRestart); Assert.Equal("claude-opus-5-5", tab.Row.LaunchedAs!.Model);
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task AWaitingQuestionGetsNoText() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "claude", "claude-opus-5-5", Catalog.StandardEffort, IdleEvents + $"{Idle + 10} approval msg=\n");
        var (_, asked) = await Pick(tab, "claude-sonnet-5-5");
        Assert.Equal(1, asked); Assert.Empty(tab.Keys);
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task AnUnconfirmedSwitchFallsBackToTheRestartQuestion() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        Loc.Use("en");
        var tab = new LiveTab(_root, "claude", "claude-opus-5-5", Catalog.StandardEffort, IdleEvents);
        var waits = 0;
        tab.Vm.ContextDelay = t => { if (t == LiveModelSwitch.ConfirmPoll) waits++; return Task.CompletedTask; };
        tab.Replies.Enqueue("⎿  Tip: Use /statusline to add your own status line");
        string? statusWhenAsked = null;
        using var picker = new AgentModelPickerViewModel(tab.Row); picker.Model = "claude-sonnet-5-5";
        Assert.True(await picker.ApplyAsync((_, _) => { statusWhenAsked = tab.Vm.Status; return Task.FromResult(new PickerRestartAnswer(RestartChoice.Later, null)); }));
        Assert.Equal([ContextCommand.EmptyInput + "/model claude-sonnet-5-5", "\r"], tab.Keys);
        Assert.Equal((int)(LiveModelSwitch.ConfirmTimeout / LiveModelSwitch.ConfirmPoll), waits);
        Assert.Equal(Loc.Format("agentPicker.live.failed", "Atlas"), statusWhenAsked);
        // The restart question's answer applies as before; the running CLI's launch is unchanged.
        Assert.Equal("claude-sonnet-5-5", tab.Row.Model); Assert.False(tab.Row.PendingRestart);
        Assert.Equal("claude-opus-5-5", tab.Row.LaunchedAs!.Model);
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task APartlyConfirmedSwitchRecordsWhatTheCliRunsAndAsks() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "claude", "claude-opus-5-5", "high", IdleEvents);
        tab.Replies.Enqueue("Set model to Sonnet 5.5");
        tab.Replies.Enqueue("Couldn't set effort level: managed by your organization");
        var (saved, asked) = await Pick(tab, "claude-sonnet-5-5", "max", RestartChoice.Cancel);
        Assert.False(saved); Assert.Equal(1, asked); Assert.Equal(4, tab.Keys.Count);
        Assert.Equal("claude-opus-5-5", tab.Row.Model);
        Assert.Equal("claude-sonnet-5-5", tab.Row.LaunchedAs!.Model); Assert.True(tab.Row.IsChanged);
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task APartlyConfirmedSwitchNotifiesRowAndPaneHeaderEvenWhenRestartIsCancelled() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        Loc.Use("en");
        var tab = new LiveTab(_root, "claude", "claude-opus-5-5", "high", IdleEvents);
        var window = new MainWindow(tab.Vm) { Width = 1400, Height = 860 };
        window.Show();
        try
        {
            window.OpenTerminalView(tab.Row, t => new TerminalViewModel(t, () => null));
            Dispatcher.UIThread.RunJobs();
            var paneBtn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("RestartButton")!;
            var rowBtn = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("reload") && b.DataContext == tab.Row);
            Assert.False(paneBtn.IsVisible);
            Assert.False(rowBtn.IsVisible);

            var notified = new HashSet<string>();
            tab.Row.PropertyChanged += (_, e) => { if (e.PropertyName is { } name) notified.Add(name); };
            tab.Replies.Enqueue("Set model to Sonnet 5.5");
            tab.Replies.Enqueue("Couldn't set effort level: managed by your organization");

            var (saved, asked) = await Pick(tab, "claude-sonnet-5-5", "max", RestartChoice.Cancel);
            Dispatcher.UIThread.RunJobs();

            Assert.False(saved); Assert.Equal(1, asked);
            Assert.True(tab.Row.IsChanged);
            Assert.True(tab.Row.ShowReload);
            Assert.Equal(Loc.Get("tabstate.changed"), tab.Row.StatusText);
            Assert.Contains(nameof(TabViewModel.IsChanged), notified);
            Assert.Contains(nameof(TabViewModel.ShowReload), notified);
            Assert.Contains(nameof(TabViewModel.StatusText), notified);
            Assert.Contains(nameof(TabViewModel.RestartTip), notified);
            Assert.Contains(nameof(TabViewModel.CanRestart), notified);
            Assert.Contains(nameof(TabViewModel.ReloadName), notified);
            // Subsequent poll with unchanged state short-circuits SetState, yet both UI surfaces already reflect the partial switch.
            Assert.False(tab.Row.SetState(TabState.Running, null, activity: Activity.Idle));
            Dispatcher.UIThread.RunJobs();
            Assert.True(paneBtn.IsVisible);
            Assert.Contains("changed", paneBtn.Classes);
            Assert.Equal(tab.Row.RestartTip, ToolTip.GetTip(paneBtn));
            Assert.True(rowBtn.IsVisible);
            Assert.Equal(tab.Row.RestartTip, ToolTip.GetTip(rowBtn));
        }
        finally { window.Close(); tab.Vm.Dispose(); }
    });

    private static string QuestionEvent(string id, long at, string text = "Pick a branch") => new JsonObject
    {
        ["v"] = 1, ["at"] = at, ["kind"] = "question", ["id"] = id, ["text"] = text,
        ["options"] = new JsonArray("main", "release"), ["free"] = false,
    }.ToJsonString() + "\n";

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task AnOpenChannelQuestionOnTheRowGetsNoText() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "codex", "gpt-6.2-sol", Catalog.StandardEffort, IdleEvents);
        tab.Row.SetChannel(new TabChannelState(null, [new TabQuestion("q1", "Continue?", ["Yes", "No"], false, Idle + 10)], []));
        Assert.True(tab.Row.HasTerminalQuestions);
        tab.Replies.Enqueue("• Model changed to gpt-6.2-sol high for this session only");

        var (saved, asked) = await Pick(tab, "gpt-6.2-sol", "high", RestartChoice.Later);
        Assert.True(saved); Assert.Equal(1, asked); Assert.Empty(tab.Keys);
        Assert.Equal(Catalog.StandardEffort, tab.Row.LaunchedAs!.Effort);
        tab.Vm.Dispose();
    });

    [LinuxTheory(LinuxOnly.FileSystem)]
    [InlineData(true)]
    [InlineData(false)]
    public Task AnUnpolledChannelQuestionInEventsFileGetsNoTextUntilCancelled(bool channelDisplayOn) => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "codex", "gpt-6.2-sol", Catalog.StandardEffort, IdleEvents);
        tab.Vm.TabStatusChannel = channelDisplayOn;
        var eventsPath = Path.Combine(tab.Row.Session!.Directory, TabChannel.EventsFile(tab.Row.TrackId!));
        var questionAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        File.WriteAllText(eventsPath, QuestionEvent("q1", questionAt));
        // Even before the status poll reads tabN.events (or when channel display is off), live switch guards against the open question.
        Assert.False(tab.Row.HasTerminalQuestions);
        tab.Replies.Enqueue("• Model changed to gpt-6.2-sol high for this session only");

        var steps = LiveModelSwitch.Plan(tab.Row.LaunchedAs, Launch("codex", "gpt-6.2-sol", "high"))!;
        Assert.Equal(default, await tab.Vm.SwitchModelLiveAsync(tab.Row, steps));
        Assert.Empty(tab.Keys);

        // Once the question is cancelled, live switch proceeds normally.
        var cancel = new JsonObject
        {
            ["v"] = 1, ["at"] = questionAt + 1, ["kind"] = "question-cancelled", ["id"] = "q1", ["question_at"] = questionAt,
        }.ToJsonString() + "\n";
        File.AppendAllText(eventsPath, cancel);
        var (saved, asked) = await Pick(tab, "gpt-6.2-sol", "high");
        Assert.True(saved); Assert.Equal(0, asked);
        Assert.Equal("high", tab.Row.LaunchedAs!.Effort);
        tab.Vm.Dispose();
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task AChannelQuestionOpeningBetweenStepsStopsBeforeStepTwo() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "claude", "claude-opus-5-5", "high", IdleEvents);
        var eventsPath = Path.Combine(tab.Row.Session!.Directory, TabChannel.EventsFile(tab.Row.TrackId!));
        var pending = "";
        tab.Vm.ContextKeys = _ => text =>
        {
            tab.Keys.Add(text);
            if (text == "\r") pending += "Set model to Sonnet 5.5";
        };
        tab.Vm.SwitchOutput = _ => () =>
        {
            var s = pending;
            pending = "";
            if (s.Length > 0) File.WriteAllText(eventsPath, QuestionEvent("q-mid", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            return s;
        };

        var (saved, asked) = await Pick(tab, "claude-sonnet-5-5", "low", RestartChoice.Cancel);
        Assert.False(saved); Assert.Equal(1, asked);
        // Step 1 (/model) confirmed and updated LaunchedAs; step 2 (/effort) was aborted when the open question appeared.
        Assert.Equal([ContextCommand.EmptyInput + "/model claude-sonnet-5-5", "\r"], tab.Keys);
        Assert.Equal("claude-sonnet-5-5", tab.Row.LaunchedAs!.Model);
        Assert.Equal("high", tab.Row.LaunchedAs.Effort);
        Assert.True(tab.Row.IsChanged);
        Assert.True(tab.Row.ShowReload);
        tab.Vm.Dispose();
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task AShellOnlyTabGetsNothing() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "claude", "claude-opus-5-5", Catalog.StandardEffort, IdleEvents);
        tab.Row.LaunchedAs!.Llm = Catalog.ShellOnly;
        var steps = LiveModelSwitch.Plan(Launch("claude", "claude-opus-5-5"), Launch("claude", "claude-sonnet-5-5"))!;
        Assert.Equal(default, await tab.Vm.SwitchModelLiveAsync(tab.Row, steps));
        using var picker = new AgentModelPickerViewModel(tab.Row); picker.Model = "claude-sonnet-5-5";
        Assert.False(await picker.ApplyAsync((_, _) => throw new Exception("Shell asked")));
        Assert.Empty(tab.Keys);
    });

    [LinuxFact(LinuxOnly.FileSystem)]
    public Task AnAgentOrAccountChangeStillRestarts() => UiSession.RunAsync(async () =>
    {
        if (!OperatingSystem.IsLinux()) return;
        var tab = new LiveTab(_root, "claude", "claude-opus-5-5", Catalog.StandardEffort, IdleEvents);
        using var picker = new AgentModelPickerViewModel(tab.Row);
        picker.Agent = picker.Agents.First(a => a.Choice.Llm == "codex"); picker.Model = "gpt-6.2-sol";
        var asked = 0;
        Assert.True(await picker.ApplyAsync((_, _) => { asked++; return Task.FromResult(new PickerRestartAnswer(RestartChoice.Later, null)); }));
        Assert.Equal(1, asked); Assert.Empty(tab.Keys);
    });
}
