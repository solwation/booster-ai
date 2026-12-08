using BoosterAI;
using Xunit;
using Activity = BoosterAI.Activity;

/// <summary>The terminal view's Rensa and Sammanfatta buttons (#390, #398).</summary>
public class ContextCommandTests
{
    private static readonly TabConfig Claude = new() { Llm = "claude" };
    private static readonly string CodexInput = new string('\u000b', 32) + new string('\u0015', 32);
    private static readonly long Idle = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds();
    /// <summary>An idle claude with a mirror, in bs_pty's "focus" mode: no input-ready, since auto-clear and the orchestra are off.</summary>
    private static readonly TabLog Ready = new(42, 123, true, null, false, Activity: Activity.Idle)
    { BusyAt = Idle - 1000, IdleAt = Idle, CliStartAt = Idle - 5000, MirrorProtocol = TabMirror.Protocol };

    private static ContextCommand.Block Check(TabLog? log = null, TabConfig? tab = null, TabState state = TabState.Running, bool closing = false) =>
        ContextCommand.Check(tab ?? Claude, state, closing, log ?? Ready);

    [Fact]
    public void CommandsAreTypedTextWithEnterSeparately()
    {
        Assert.Equal("/clear", ContextCommand.Clear);
        Assert.Equal(AutoClear.Command, ContextCommand.Clear + "\r");
        Assert.Equal("/compact", ContextCommand.Compact);
        Assert.Equal(ContextCommand.Clear, ContextCommand.CommandFor("claude", ContextCommand.ClearKind));
        Assert.Equal(ContextCommand.Compact, ContextCommand.CommandFor("claude", ContextCommand.CompactKind));
    }

    [Fact]
    public void EnabledForClaudeAndAgyWithAMirrorWithoutTheInputRequestChannel()
    {
        Assert.Equal(ContextCommand.Block.None, Check());
        Assert.Equal(ContextCommand.Block.None, Check(tab: new TabConfig { Llm = "agy" }));
        Assert.Equal(ContextCommand.Block.Exited, Check(tab: new TabConfig { Llm = "agy" }, state: TabState.CliExited));
        Assert.Equal(ContextCommand.Block.Closing, Check(tab: new TabConfig { Llm = "agy" }, closing: true));
        Assert.Equal(ContextCommand.Block.NoPty, ContextCommand.Check(new TabConfig { Llm = "agy" }, TabState.Running, false, Ready with { MirrorProtocol = 0 }));
    }

    [Fact]
    public void BusyNoLongerDisables()
    {
        // #398: a working tab, one at a permission prompt or one whose log says nothing yet can still be clicked (the question decides).
        Assert.Equal(ContextCommand.Block.None, Check(Ready with { Activity = Activity.Busy }));
        Assert.Equal(ContextCommand.Block.None, Check(Ready with { Activity = Activity.Unknown }));
        Assert.Equal(ContextCommand.Block.None, Check(Ready with { ApprovalAt = Idle }));
        Assert.Equal(ContextCommand.Block.None, Check(Ready with { Activity = Activity.Unknown }, tab: new TabConfig { Llm = "agy" }));
    }

    [Fact]
    public void DisabledForTheShell() =>
        Assert.Equal(ContextCommand.Block.Unsupported, Check(tab: new TabConfig { Llm = Catalog.ShellOnly }));

    // The per-agent table (#422): clear command, compact command (null: none), interrupt key.
    [Theory]
    [InlineData("claude", null, "/clear", "/compact", "\u001b")]
    [InlineData("agy", null, "/clear", "/compact", "\u001b")]
    [InlineData("codex", null, "/new", "/compact", "\u001b")]
    [InlineData("aider", null, "/clear", null, "\u0003")]
    [InlineData("interpreter", "standalone", "/new", "/compact", "\u001b")]
    [InlineData("interpreter", "python", "%reset", null, "\u0003")]
    [InlineData("openhands", null, "/new", "/condense", "\u001b")]
    public void EachAgentHasItsOwnCommands(string llm, string? generation, string clear, string? compact, string interrupt)
    {
        var tab = new TabConfig { Llm = llm };
        Assert.Equal(ContextCommand.Block.None, Check(Ready with { InterpreterGeneration = generation }, tab));
        Assert.Equal(ContextCommand.Block.Exited, Check(tab: tab, state: TabState.CliExited));
        Assert.Equal(ContextCommand.Block.Exited, Check(Ready with { CliExit = 0 }, tab));
        Assert.Equal(ContextCommand.Block.Closing, Check(tab: tab, closing: true));
        Assert.Equal(ContextCommand.Block.Unsupported, Check(tab: new TabConfig { Llm = llm, Command = "/review", NonInteractive = true }));
        Assert.Equal(clear, ContextCommand.CommandFor(llm, ContextCommand.ClearKind, generation));
        Assert.Equal(compact, ContextCommand.CommandFor(llm, ContextCommand.CompactKind, generation));
        Assert.Equal(interrupt, ContextCommand.AgentOf(llm, generation)!.Interrupt);
    }

    [Fact]
    public void InterpreterWithoutGenerationDoesNotSendACommand()
    {
        Assert.Equal(ContextCommand.Block.InterpreterUnknown, Check(tab: new TabConfig { Llm = "interpreter" }));
        Assert.Null(ContextCommand.CommandFor("interpreter", ContextCommand.ClearKind));
    }

    [Theory]
    [InlineData("codex", "/new", null, "\r", null)]
    [InlineData("codex", "/compact", null, "\r", "\u001b")]
    [InlineData("aider", "/clear", "\u0005\u0015\u0015\u0015\u0015\u0015\u0015\u0015\u0015/clear", "\r", "\u0003")]
    [InlineData("openhands", "/condense", "\u0001\u007f/condense ", "\r\n", "\u001b")]
    public async Task TypeUsesTheAgentsInterruptAndCommand(string llm, string command, string? input, string submit, string? interrupt)
    {
        var keys = new List<string>();
        await ContextCommand.Type(keys.Add, command, interrupt is not null, _ => Task.CompletedTask, idle: () => true, ContextCommand.AgentOf(llm));
        input ??= CodexInput + command;
        Assert.Equal(interrupt is null ? [input, submit] : [interrupt, input, submit], keys);
    }

    [Fact]
    public void DisabledWithoutALaunchedTabOrForARunOnceTab()
    {
        Assert.Equal(ContextCommand.Block.Unsupported, ContextCommand.Check(null, TabState.Running, false, Ready));
        Assert.Equal(ContextCommand.Block.Unsupported, Check(tab: new TabConfig { Llm = "claude", Command = "/review", NonInteractive = true }));
    }

    [Fact]
    public void DisabledWhenTheCliHasExitedOrTheTabIsClosing()
    {
        Assert.Equal(ContextCommand.Block.Exited, Check(Ready with { CliExit = 0 }));
        Assert.Equal(ContextCommand.Block.Exited, Check(Ready with { Exited = true }));
        foreach (var state in new[] { TabState.Closed, TabState.CliExited, TabState.Starting, TabState.Lost })
            Assert.Equal(ContextCommand.Block.Exited, Check(state: state));
        Assert.Equal(ContextCommand.Block.Closing, Check(closing: true));
    }

    [Fact]
    public void DisabledWhenTheTabHasNoMirror()
    {
        Assert.Equal(ContextCommand.Block.NoPty, ContextCommand.Check(Claude, TabState.Running, false, null));
        Assert.Equal(ContextCommand.Block.NoPty, Check(Ready with { MirrorProtocol = 0 }));
        Assert.Equal(ContextCommand.Block.NoPty, Check(Ready with { MirrorProtocol = 0, InputReady = true, InputProtocol = 2 }));
    }

    [Fact]
    public void EveryBlockHasATooltip()
    {
        foreach (var block in Enum.GetValues<ContextCommand.Block>().Where(b => b != ContextCommand.Block.None))
        {
            var key = ContextCommand.BlockKey(block);
            Assert.NotEqual(key, Loc.Get(key));
        }
    }

    [Fact]
    public void ClearAlwaysAsksAndCompactOnlyWhenBusy()
    {
        Assert.True(ContextCommand.Asks(ContextCommand.ClearKind, idle: true));
        Assert.True(ContextCommand.Asks(ContextCommand.ClearKind, idle: false));
        Assert.False(ContextCommand.Asks(ContextCommand.CompactKind, idle: true));
        Assert.True(ContextCommand.Asks(ContextCommand.CompactKind, idle: false));
    }

    /// <summary>A sample row as the poll leaves it: state, activity (hooks and CPU combined), its log and any permission prompt.</summary>
    private static TabViewModel Setup(MainViewModel vm, Activity activity, TabLog log, bool pendingRestart = false)
    {
        var row = vm.Tabs[0];
        row.LaunchedAs = Claude;
        row.SetState(TabState.Running, null, activity: activity);
        row.SetApproval(log.ApprovalAt, null);
        row.RefreshInputState(log, DateTime.UtcNow);
        row.PendingRestart = pendingRestart;
        return row;
    }

    [Fact]
    public void IdleIsWhatTheRowShowsAsIdle()
    {
        var idleText = Loc.Get("tabstate.idle");
        var cases = new (Activity Activity, TabLog Log, bool Pending)[]
        {
            (Activity.Idle, Ready, false),
            // The regression of #398: the log's own activity is unknown (claude's hooks said nothing yet), and the row reads the
            // output's quiet as idle (TabSession.ReadActivity). The row says Ledig, so the command goes without the question.
            (Activity.Idle, Ready with { Activity = Activity.Unknown }, false),
            (Activity.Busy, Ready with { Activity = Activity.Busy }, false),
            // A turn done with background work left ("waiting"): the log says busy, the row Körs.
            (Activity.Busy, Ready with { Activity = Activity.Busy, IdleAt = null }, false),
            // CPU activity turns an idle tab into Arbetar (TabCpu.Combine).
            (Activity.Working, Ready, false),
            (Activity.Watching, Ready, false),
            (Activity.Unknown, Ready with { Activity = Activity.Unknown }, false),
            (Activity.Busy, Ready with { Activity = Activity.Busy, ApprovalAt = Idle + 1 }, false),
            (Activity.Idle, Ready, true),
        };
        foreach (var (activity, log, pending) in cases)
        {
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = "claude" }] });
            var row = Setup(vm, activity, log, pending);
            Assert.Equal(row.StatusText == idleText, row.ContextIdle);
        }
    }

    [Fact]
    public void TheViewModelFollowsTheTabAndDescribesWhyItIsDisabled()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = "claude" }] });
        var row = vm.Tabs[0];
        row.LaunchedAs = Claude;
        var model = new TerminalViewModel(row, () => null);
        model.RefreshContext();
        Assert.False(model.CanSendContext);
        Assert.Equal(Loc.Get("terminal.ctx.exited"), model.ClearTip);
        Assert.Equal(TerminalViewModel.ContextClick.Blocked, model.Click(ContextCommand.CompactKind));
        Setup(vm, Activity.Idle, Ready);
        model.RefreshContext();
        Assert.True(model.CanSendContext);
        Assert.True(model.ContextIdle);
        Assert.Equal(Loc.Format("terminal.clear.tip", "/clear"), model.ClearTip);
        Assert.Equal(Loc.Format("terminal.compact.tip", "/compact"), model.CompactTip);
        Setup(vm, Activity.Busy, Ready with { Activity = Activity.Busy });
        model.RefreshContext();
        Assert.True(model.CanSendContext);
        Assert.False(model.ContextIdle);
        Assert.Equal(Loc.Format("terminal.compact.tip", "/compact") + "\n" + Loc.Get("terminal.ctx.busy.tip"), model.CompactTip);
    }

    /// <summary>A view model of a tab whose sends are recorded instead of typed (MainViewModel.ContextKeys), with no pauses.</summary>
    private sealed class Harness
    {
        public readonly MainViewModel Vm = new(new AppConfig { Tabs = [new TabConfig { Llm = "claude" }] });
        public TabViewModel Row => Vm.Tabs[0];
        public readonly TerminalViewModel Model;

        public Harness(Activity activity, TabLog log)
        {
            Setup(Vm, activity, log);
            Model = new TerminalViewModel(Row, () => null);
            Model.RefreshContext();
        }
    }

    [Fact]
    public void ClickOnAnIdleTabSendsCompactAtOnceAndConfirmsClear()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = "claude" }] });
        var row = Setup(vm, Activity.Idle, Ready);
        var model = new TerminalViewModel(row, () => null);
        // Without a session nothing can be typed: the click reports it rather than pretending.
        Assert.Equal(TerminalViewModel.ContextClick.Blocked, model.Click(ContextCommand.CompactKind));
        Assert.Equal(TerminalViewModel.ContextClick.Ask, model.Click(ContextCommand.ClearKind));
        Assert.Equal(Loc.Get("terminal.clear.confirm"), model.Question(ContextCommand.ClearKind));
        Assert.False(model.Answer(ContextCommand.ClearKind, ContextCommand.Choice.Cancel));
        Assert.Null(row.PendingContext);
    }

    [Fact]
    public void ClickOnABusyTabAsksAndWaitingShowsAndCancels()
    {
        var h = new Harness(Activity.Busy, Ready with { Activity = Activity.Busy });
        foreach (var kind in new[] { ContextCommand.ClearKind, ContextCommand.CompactKind })
            Assert.Equal(TerminalViewModel.ContextClick.Ask, h.Model.Click(kind));
        // The question names what the tab does, and Rensa's warning is part of it: never two questions in a row.
        Assert.Equal(Loc.Get("terminal.ctx.now.working") + " " + Loc.Get("terminal.clear.ask"), h.Model.Question(ContextCommand.ClearKind));
        Assert.Equal(Loc.Get("terminal.ctx.now.working") + " " + Loc.Get("terminal.compact.ask"), h.Model.Question(ContextCommand.CompactKind));

        Assert.True(h.Model.Answer(ContextCommand.ClearKind, ContextCommand.Choice.WhenIdle));
        Assert.Equal(ContextCommand.ClearKind, h.Row.PendingContext?.Kind);
        Assert.Equal(h.Row.TrackId, h.Row.PendingContext?.TrackId);
        Assert.Equal(Ready.CliStartAt, h.Row.PendingContext?.CliStartAt);
        Assert.True(h.Model.ClearWaiting);
        Assert.False(h.Model.CompactWaiting);
        Assert.Equal(Loc.Get("terminal.clear.waiting"), h.Model.ClearText);
        Assert.Equal(Loc.Get("terminal.compact"), h.Model.CompactText);
        Assert.Equal(Loc.Format("terminal.clear.waiting.tip", "/clear"), h.Model.ClearTip);

        // Another click on the waiting half stops the wait.
        Assert.Equal(TerminalViewModel.ContextClick.Cancelled, h.Model.Click(ContextCommand.ClearKind));
        Assert.Null(h.Row.PendingContext);
        Assert.Equal(Loc.Get("terminal.clear"), h.Model.ClearText);

        // Cancel queues nothing; the other kind replaces a wait (one per tab).
        Assert.False(h.Model.Answer(ContextCommand.CompactKind, ContextCommand.Choice.Cancel));
        Assert.Null(h.Row.PendingContext);
        h.Model.Answer(ContextCommand.ClearKind, ContextCommand.Choice.WhenIdle);
        h.Model.Answer(ContextCommand.CompactKind, ContextCommand.Choice.WhenIdle);
        Assert.Equal(ContextCommand.CompactKind, h.Row.PendingContext?.Kind);
        Assert.True(h.Model.CompactWaiting);
    }

    [Fact]
    public void TheQuestionNamesAPermissionPromptOrAWaitingRestart()
    {
        var approval = new Harness(Activity.Busy, Ready with { Activity = Activity.Busy, ApprovalAt = Idle + 1 });
        Assert.StartsWith(Loc.Get("terminal.ctx.now.approval"), approval.Model.Question(ContextCommand.CompactKind));
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = "claude" }] });
        var row = Setup(vm, Activity.Busy, Ready with { Activity = Activity.Busy }, pendingRestart: true);
        var model = new TerminalViewModel(row, () => null);
        model.RefreshContext();
        Assert.StartsWith(Loc.Get("terminal.ctx.now.restart"), model.Question(ContextCommand.CompactKind));
    }

    [Fact]
    public async Task TypeSendsTheCommandThenEnterAndEscFirstForNow()
    {
        var keys = new List<string>();
        var pauses = new List<TimeSpan>();
        Task Pause(TimeSpan t) { pauses.Add(t); return Task.CompletedTask; }
        await ContextCommand.Type(keys.Add, ContextCommand.Compact, interrupt: false, Pause);
        Assert.Equal([ContextCommand.EmptyInput + "/compact", "\r"], keys);
        Assert.Equal([ContextCommand.EnterDelay], pauses);
        // The input is emptied first: Ctrl+E, then Ctrl+U line by line (a draft never goes along).
        Assert.StartsWith("\u0005\u0015", ContextCommand.EmptyInput);

        keys.Clear();
        pauses.Clear();
        await ContextCommand.Type(keys.Add, ContextCommand.Clear, interrupt: true, Pause, idle: () => false);
        Assert.Equal(["\u001b", ContextCommand.EmptyInput + "/clear", "\r"], keys);
        // Without an idle line in the log (claude logs none for an interrupted turn) it waits the whole bound, then types.
        Assert.Equal(ContextCommand.InterruptSettle, TimeSpan.FromTicks(pauses.SkipLast(1).Sum(p => p.Ticks)));

        keys.Clear();
        pauses.Clear();
        await ContextCommand.Type(keys.Add, ContextCommand.Clear, interrupt: true, Pause, idle: () => true);
        Assert.Equal(["\u001b", ContextCommand.EmptyInput + "/clear", "\r"], keys);
        Assert.Equal([ContextCommand.InterruptPoll, ContextCommand.EnterDelay], pauses);
    }

    /// <summary>A tab of a real session folder whose log names this test process as its shell, so it counts as alive.</summary>
    private sealed class LiveTab : IDisposable
    {
        public readonly string Root = Directory.CreateTempSubdirectory("booster-context").FullName;
        public readonly MainViewModel Vm = new(new AppConfig { Tabs = [new TabConfig { Name = "context-" + Guid.NewGuid().ToString("N"), Llm = "claude" }] });
        public readonly List<string> Keys = [];
        public TabViewModel Row => Vm.Tabs[0];
        public string Log => Path.Combine(Row.Session!.Directory, Row.Track!.Id + ".log");

        public LiveTab(string events, string llm = "claude")
        {
            Row.LaunchedAs = new TabConfig { Llm = llm };
            Row.Session = new TabSession(Root, DateTime.UtcNow);
            Row.Track = Row.Session.NewTrack()!;
            var pid = Environment.ProcessId;
            var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{pid}/stat"));
            File.WriteAllText(Log, $"1 start pid={pid} starttime={start}\n2 cli-start\n3 mirror-ready protocol=1\n" + events);
            Vm.ContextKeys = _ => Keys.Add;
            Vm.ContextDelay = _ => Task.CompletedTask;
            Poll();
        }

        public TabLog ReadLog() => Row.Session!.ReadLog(Row.Track!.Id)!;

        /// <summary>What the poll does for the row: its state and activity, then the wait for idle.</summary>
        public void Poll(TabState state = TabState.Running)
        {
            var log = ReadLog();
            Row.SetState(state, null, activity: log.Activity);
            Row.SetApproval(log.ApprovalAt, null);
            Row.RefreshInputState(log, DateTime.UtcNow);
            Vm.SendContextWhenIdle(Row, state, log.Activity, log);
        }

        public void Dispose()
        {
            TestShell.StopLeftovers(Root);
            Directory.Delete(Root, true);
        }
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void ADirectSendTypesTheCommandThroughTheMirror()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tab = new LiveTab($"{Idle - 1000} busy\n{Idle} idle\n");
        Assert.True(tab.Row.ContextIdle);
        Assert.True(tab.Vm.SendContextCommand(tab.Row, ContextCommand.CompactKind, interrupt: false));
        Assert.Equal([ContextCommand.EmptyInput + "/compact", "\r"], tab.Keys);

        // Without a mirror nothing is typed.
        tab.Keys.Clear();
        tab.Vm.ContextKeys = _ => null;
        Assert.False(tab.Vm.SendContextCommand(tab.Row, ContextCommand.ClearKind, interrupt: false));
        Assert.Empty(tab.Keys);
    }

    [LinuxTheory(LinuxOnly.FileSystem)]
    [InlineData(false, "4 cli-start\n5 mirror-ready protocol=1\n")]
    [InlineData(false, "4 cli-exit rc=0\n")]
    [InlineData(true, "4 cli-start\n5 mirror-ready protocol=1\n")]
    public void DelayedKeysNeverReachAStoppedOrReplacementCli(bool interrupt, string events)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tab = new LiveTab($"{Idle - 1000} busy\n{Idle} idle\n", "codex");
        tab.Vm.ContextDelay = _ =>
        {
            File.AppendAllText(tab.Log, events);
            return Task.CompletedTask;
        };
        Assert.True(tab.Vm.SendContextCommand(tab.Row, ContextCommand.CompactKind, interrupt));
        Assert.Equal(interrupt ? ["\u001b"] : [CodexInput + "/compact"], tab.Keys);
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void NowInterruptsWithEscThenTypes()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tab = new LiveTab($"{Idle} busy\n");
        Assert.False(tab.Row.ContextIdle);
        Assert.True(tab.Vm.SendContextCommand(tab.Row, ContextCommand.ClearKind, interrupt: true));
        Assert.Equal(["\u001b", ContextCommand.EmptyInput + "/clear", "\r"], tab.Keys);
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void WaitUntilIdleSendsExactlyOnceWhenTheTabTurnsIdle()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tab = new LiveTab($"{Idle} busy\n");
        tab.Row.QueueContextCommand(ContextCommand.CompactKind);
        tab.Poll();
        tab.Poll();
        Assert.Empty(tab.Keys);
        Assert.NotNull(tab.Row.PendingContext);

        // A permission prompt is not idle either.
        File.AppendAllText(tab.Log, $"{Idle + 10} approval msg=\n");
        tab.Poll();
        Assert.Empty(tab.Keys);

        File.AppendAllText(tab.Log, $"{Idle + 20} idle\n");
        tab.Poll();
        Assert.Equal([ContextCommand.EmptyInput + "/compact", "\r"], tab.Keys);
        Assert.Null(tab.Row.PendingContext);
        tab.Poll();
        tab.Poll();
        Assert.Equal(2, tab.Keys.Count);
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void WaitUntilIdleIsDroppedOnRestartAndClose()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tab = new LiveTab($"{Idle} busy\n");

        // An in-place restart: a new cli-start, so the CLI the command was meant for is gone.
        tab.Row.QueueContextCommand(ContextCommand.ClearKind);
        File.AppendAllText(tab.Log, $"{Idle + 10} cli-start\n{Idle + 11} mirror-ready protocol=1\n{Idle + 12} ready\n");
        tab.Poll();
        Assert.Null(tab.Row.PendingContext);
        Assert.Empty(tab.Keys);

        // A restart in a new track.
        tab.Row.QueueContextCommand(ContextCommand.ClearKind);
        var old = tab.Row.PendingContext!;
        tab.Row.PendingContext = old with { TrackId = "tab-other" };
        tab.Poll();
        Assert.Null(tab.Row.PendingContext);

        // The tab closes (or its CLI exits) before it was idle.
        tab.Row.QueueContextCommand(ContextCommand.CompactKind);
        tab.Poll(TabState.Closed);
        Assert.Null(tab.Row.PendingContext);
        tab.Row.QueueContextCommand(ContextCommand.CompactKind);
        File.AppendAllText(tab.Log, $"{Idle + 30} cli-exit rc=0\n");
        tab.Poll();
        Assert.Null(tab.Row.PendingContext);
        Assert.Empty(tab.Keys);
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void CodexSendsItsOwnCommandsAndNothingForAMissingOne()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var tab = new LiveTab($"{Idle - 1000} busy\n{Idle} idle\n", "codex");
        Assert.Equal(ContextCommand.Block.None, tab.Row.ContextBlock);
        Assert.True(tab.Vm.SendContextCommand(tab.Row, ContextCommand.ClearKind, interrupt: false));
        Assert.True(tab.Vm.SendContextCommand(tab.Row, ContextCommand.CompactKind, interrupt: true));
        Assert.Equal([CodexInput + "/new", "\r", "\u001b", CodexInput + "/compact", "\r"], tab.Keys);

        tab.Keys.Clear();
        tab.Row.LaunchedAs = new TabConfig { Llm = "aider" };
        Assert.False(tab.Vm.SendContextCommand(tab.Row, ContextCommand.CompactKind, interrupt: false));
        Assert.True(tab.Vm.SendContextCommand(tab.Row, ContextCommand.ClearKind, interrupt: true));
        Assert.Equal(["\u0003", ContextCommand.EmptyInput + "/clear", "\r"], tab.Keys);
    }

    [Fact]
    public void TheViewModelEnablesOnlyTheButtonsTheAgentHas()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "ctx-" + Guid.NewGuid().ToString("N"), Llm = "aider" }] });
        var model = TerminalViewModel.Sample(vm.Tabs[0], noMirror: false);
        model.RefreshContext();
        Assert.True(model.CanClear);
        Assert.False(model.CanCompact);
        Assert.Equal(Loc.Format("terminal.compact.missing", Loc.Display("llm", "aider")), model.CompactTip);
        Assert.Contains("/clear", model.ClearTip);
        Assert.Equal(TerminalViewModel.ContextClick.Blocked, model.Click(ContextCommand.CompactKind));
    }

    [Fact]
    public void TheViewModelRefreshesCommandButtonsWhenTheRunningAgentChanges()
    {
        using var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = "claude" }] });
        var row = Setup(vm, Activity.Idle, Ready);
        using var model = new TerminalViewModel(row, () => null);
        model.RefreshContext();
        Assert.True(model.CanCompact);

        var changed = new List<string?>();
        model.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.LaunchedAs = new TabConfig { Llm = "aider" };
        model.RefreshContext();

        Assert.False(model.CanCompact);
        Assert.True(model.CanClear);
        Assert.Contains(nameof(model.CanCompact), changed);
        Assert.Contains(nameof(model.CompactTip), changed);
    }
}
