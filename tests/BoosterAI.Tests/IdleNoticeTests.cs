using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The "{tab} is done" notification of a tab that stopped working with nothing left to do (#620).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class IdleNoticeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-idle").FullName;
    private readonly List<(string Title, string Body, bool Open)> _notified = [];
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

    public IdleNoticeTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    public void Dispose() => TestFolder.Delete(_root);

    private (MainViewModel Vm, TabViewModel Tab) Setup(bool notifications = true, bool idleNotifications = true, string llm = "claude")
    {
        var vm = new MainViewModel(new AppConfig
        {
            Notifications = notifications, IdleNotifications = idleNotifications,
            Tabs = [new() { Name = "Atlas", Llm = llm }],
        });
        vm.ShowNotification = (title, body, open) => _notified.Add((title, body, open));
        vm.ChannelNotifyAfter = 0;
        var tab = vm.Tabs[0];
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        tab.Session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        tab.Track = tab.Session.NewTrack();
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        return (vm, tab);
    }

    private static void Poll(MainViewModel vm, TabViewModel tab, Activity activity, int seconds, TabChannelState? channel = null) =>
        vm.NoticeIdle(tab, TabState.Running, activity, channel ?? TabChannelState.Empty, T0.AddSeconds(seconds));

    [Fact]
    public void WorkingThenStableIdleNotifiesOnce()
    {
        var (vm, tab) = Setup();
        Poll(vm, tab, Activity.Idle, 0);
        Poll(vm, tab, Activity.Busy, 1);
        Poll(vm, tab, Activity.Idle, 10);
        Assert.Empty(_notified);
        Poll(vm, tab, Activity.Idle, 16);
        var note = Assert.Single(_notified);
        Assert.Equal("Atlas is done", note.Title);
        Assert.True(note.Open);
        Assert.Same(tab, vm.DoneClickTarget());
        Poll(vm, tab, Activity.Idle, 60);
        Assert.Single(_notified);
    }

    [Fact]
    public void AShortPauseBetweenToolCallsDoesNotNotify()
    {
        var (vm, tab) = Setup();
        Poll(vm, tab, Activity.Busy, 0);
        Poll(vm, tab, Activity.Idle, 1);
        Poll(vm, tab, Activity.Idle, 3);
        Poll(vm, tab, Activity.Busy, 4);
        Poll(vm, tab, Activity.Idle, 5);
        Poll(vm, tab, Activity.Idle, 7);
        Assert.Empty(_notified);
    }

    [Fact]
    public void AnIdleTabThatNeverWorkedAndTheStartDoNotNotify()
    {
        var (vm, tab) = Setup();
        // CPU-only work while the CLI starts is not a turn.
        Poll(vm, tab, Activity.Working, 0);
        Poll(vm, tab, Activity.Idle, 1);
        Poll(vm, tab, Activity.Idle, 30);
        Assert.Empty(_notified);
    }

    [Fact]
    public void ADoneReportedByTheAgentIsEnoughAndALateOneDoesNotRepeatTheFallback()
    {
        var (vm, tab) = Setup();
        var done = new TabChannelState(new AgentStatus(AgentState.Done, "Release notes written", T0.AddSeconds(2).ToUnixTimeMilliseconds()), [], []);
        Poll(vm, tab, Activity.Busy, 0);
        Poll(vm, tab, Activity.Idle, 3, done);
        Poll(vm, tab, Activity.Idle, 20, done);
        Assert.Empty(_notified);

        // The channel's own notice still shows (UpdateChannel), once.
        vm.Clock = () => T0.AddSeconds(21);
        vm.UpdateChannel(tab, done);
        var note = Assert.Single(_notified);
        Assert.Equal("Atlas is done", note.Title);
        Assert.True(note.Open);
        Assert.Same(tab, vm.DoneClickTarget());
    }

    [Fact]
    public void ALaterApprovalNotificationTakesTheClickAwayFromTheDoneTab()
    {
        var (vm, tab) = Setup();
        Poll(vm, tab, Activity.Busy, 0);
        Poll(vm, tab, Activity.Idle, 1);
        Poll(vm, tab, Activity.Idle, 7);
        Assert.Same(tab, vm.DoneClickTarget());
        vm.UpdateApproval(tab, tab.TrackId!, TabState.Running, TabLog.Parse("100 cli-start\n200 busy\n300 approval\n"));
        Assert.Null(vm.DoneClickTarget());
        Assert.Same(tab, vm.ApprovalClickTarget());
    }

    [Fact]
    public void ADoneThatArrivesAfterTheFallbackDoesNotNotifyAgain()
    {
        var (vm, tab) = Setup();
        Poll(vm, tab, Activity.Busy, 0);
        Poll(vm, tab, Activity.Idle, 1);
        Poll(vm, tab, Activity.Idle, 7);
        Assert.Single(_notified);
        vm.Clock = () => T0.AddSeconds(10);
        vm.UpdateChannel(tab, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(9).ToUnixTimeMilliseconds()), [], []));
        Assert.Single(_notified);
    }

    [Fact]
    public void AWaitingQuestionOrApprovalOrBlockedDoesNotNotify()
    {
        var (vm, tab) = Setup();
        var question = new TabChannelState(null, [new TabQuestion("q1", "Which branch?", [], true, T0.ToUnixTimeMilliseconds())], []);
        Poll(vm, tab, Activity.Busy, 0);
        Poll(vm, tab, Activity.Idle, 1, question);
        Poll(vm, tab, Activity.Idle, 30, question);

        Poll(vm, tab, Activity.Busy, 31);
        tab.SetApproval(T0.ToUnixTimeMilliseconds(), "Claude needs your permission to use Bash");
        Poll(vm, tab, Activity.Idle, 32);
        Poll(vm, tab, Activity.Idle, 60);

        tab.SetApproval(null, null);
        var blocked = new TabChannelState(new AgentStatus(AgentState.Blocked, "Need a branch", T0.AddSeconds(61).ToUnixTimeMilliseconds()), [], []);
        Poll(vm, tab, Activity.Busy, 61);
        Poll(vm, tab, Activity.Idle, 62, blocked);
        Poll(vm, tab, Activity.Idle, 90, blocked);
        Assert.Empty(_notified);
    }

    [Fact]
    public void ShellOnlyTabsClosingAndRestartingTabsDoNotNotify()
    {
        var (vm, shell) = Setup(llm: Catalog.ShellOnly);
        Poll(vm, shell, Activity.Busy, 0);
        Poll(vm, shell, Activity.Idle, 1);
        Poll(vm, shell, Activity.Idle, 30);

        var (vm2, tab) = Setup();
        Poll(vm2, tab, Activity.Busy, 0);
        Poll(vm2, tab, Activity.Idle, 1);
        vm2.NoticeIdle(tab, TabState.Closed, Activity.Idle, TabChannelState.Empty, T0.AddSeconds(30));
        Poll(vm2, tab, Activity.Idle, 40);
        Assert.Empty(_notified);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void TheSettingsTurnItOff(bool notifications, bool idleNotifications)
    {
        var (vm, tab) = Setup(notifications, idleNotifications);
        Poll(vm, tab, Activity.Busy, 0);
        Poll(vm, tab, Activity.Idle, 1);
        Poll(vm, tab, Activity.Idle, 10);
        Assert.Empty(_notified);
    }

    [Fact]
    public void AVisibleWindowSkipsItLikeOtherInformation()
    {
        var (vm, tab) = Setup();
        vm.WindowVisible = () => true;
        Poll(vm, tab, Activity.Busy, 0);
        Poll(vm, tab, Activity.Idle, 1);
        Poll(vm, tab, Activity.Idle, 10);
        Assert.Empty(_notified);
    }

    [Fact]
    public void ChannelDoneWithoutOpenQuestionFollowsIdleNotificationsWhileQuestionAndBlockedStayOn()
    {
        var (vm, tab) = Setup(notifications: true, idleNotifications: false);
        vm.ShowQuestionNotification = (title, body) => { _notified.Add((title, body, true)); return null; };
        vm.Clock = () => T0.AddSeconds(5);

        // Channel done without an open question is disabled when IdleNotifications is off (#627).
        vm.UpdateChannel(tab, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(1).ToUnixTimeMilliseconds()), [], []));
        Assert.Empty(_notified);
        Assert.Null(vm.DoneClickTarget());

        // Channel blocked without an open question is unaffected.
        vm.UpdateChannel(tab, new TabChannelState(new AgentStatus(AgentState.Blocked, "Need input", T0.AddSeconds(2).ToUnixTimeMilliseconds()), [], []));
        var blocked = Assert.Single(_notified);
        Assert.Equal(("Atlas is blocked", "Need input", false), blocked);

        // Channel done with an open question is unaffected.
        var q = new TabQuestion("q1", "Ship it?", ["Yes"], false, T0.AddSeconds(3).ToUnixTimeMilliseconds());
        vm.UpdateChannel(tab, new TabChannelState(new AgentStatus(AgentState.Done, "Ready to ship", T0.AddSeconds(4).ToUnixTimeMilliseconds()), [q], []));
        Assert.Contains(_notified, n => n == ("Atlas is done", "Ready to ship", true));
    }

    [Fact]
    public void SuppressedFallbackNoticeDoesNotBlockALaterChannelDoneWithinTheDuplicateWindow()
    {
        // Suppressed because the window is visible, then minimized before channel done arrives (#627).
        var visible = true;
        var (vm1, tab1) = Setup(notifications: true, idleNotifications: true);
        vm1.WindowVisible = () => visible;
        Poll(vm1, tab1, Activity.Busy, 0);
        Poll(vm1, tab1, Activity.Idle, 1);
        Poll(vm1, tab1, Activity.Idle, 7);
        Assert.Empty(_notified);

        visible = false;
        vm1.Clock = () => T0.AddSeconds(10);
        vm1.UpdateChannel(tab1, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(9).ToUnixTimeMilliseconds()), [], []));
        var note1 = Assert.Single(_notified);
        Assert.Equal(("Atlas is done", "Finished", true), note1);

        // Suppressed because IdleNotifications was off, then turned on before channel done arrives.
        _notified.Clear();
        var (vm2, tab2) = Setup(notifications: true, idleNotifications: false);
        Poll(vm2, tab2, Activity.Busy, 0);
        Poll(vm2, tab2, Activity.Idle, 1);
        Poll(vm2, tab2, Activity.Idle, 7);
        Assert.Empty(_notified);

        vm2.IdleNotifications = true;
        vm2.Clock = () => T0.AddSeconds(10);
        vm2.UpdateChannel(tab2, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(9).ToUnixTimeMilliseconds()), [], []));
        var note2 = Assert.Single(_notified);
        Assert.Equal(("Atlas is done", "Finished", true), note2);

        // Suppressed because Notifications was off, then turned on before channel done arrives.
        _notified.Clear();
        var (vm3, tab3) = Setup(notifications: false, idleNotifications: true);
        Poll(vm3, tab3, Activity.Busy, 0);
        Poll(vm3, tab3, Activity.Idle, 1);
        Poll(vm3, tab3, Activity.Idle, 7);
        Assert.Empty(_notified);

        vm3.Notifications = true;
        vm3.Clock = () => T0.AddSeconds(10);
        vm3.UpdateChannel(tab3, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(9).ToUnixTimeMilliseconds()), [], []));
        var note3 = Assert.Single(_notified);
        Assert.Equal(("Atlas is done", "Finished", true), note3);
    }

    [Fact]
    public void ClickingADoneNotificationConsumesItSoAnEarlierQuestionNotificationStillOpens() => UiSession.Run(() =>
    {
        var vm = new MainViewModel(new AppConfig
        {
            Notifications = true, IdleNotifications = true, TabStatusChannel = true,
            Tabs = [new() { Name = "Atlas", Llm = "claude" }, new() { Name = "Boreal", Llm = "codex" }],
        });
        vm.ShowNotification = (title, body, open) => _notified.Add((title, body, open));
        vm.ShowQuestionNotification = (title, body) => { _notified.Add((title, body, true)); return null; };
        vm.ChannelNotifyAfter = 0;
        var session = new TabSession(Path.Combine(_root, "sessions-click"), DateTime.Now);
        var atlas = vm.Tabs[0];
        var boreal = vm.Tabs[1];
        foreach (var t in new[] { atlas, boreal })
        {
            t.LaunchedAs = t.ToConfig(forLaunch: true);
            t.Session = session;
            t.Track = session.NewTrack(statusChannel: true);
            t.SetState(TabState.Running, null, activity: Activity.Idle);
        }

        // Atlas asks a question first, then Boreal finishes (#627).
        var q = new TabQuestion("q1", "Which branch?", ["main"], false, T0.AddSeconds(1).ToUnixTimeMilliseconds());
        vm.UpdateChannel(atlas, new TabChannelState(null, [q], []));
        Poll(vm, boreal, Activity.Busy, 0);
        Poll(vm, boreal, Activity.Idle, 1);
        Poll(vm, boreal, Activity.Idle, 7);
        Assert.Same(boreal, vm.DoneClickTarget());
        Assert.Same(atlas, vm.QuestionTarget());

        var window = new MainWindow(vm);
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // First click handles Boreal's done notification and consumes it.
            // On Windows (TerminalFocus.Supported with default hidden WSL), GoToApproval opens the embedded terminal view on Boreal;
            // on Linux/macOS it stays on the main page with Boreal's status peek.
            window.OpenLatestQuestion();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(vm.DoneClickTarget());
            Assert.Null(window.QuestionPanel);
            if (window.TerminalViewTab is not null)
                Assert.Same(boreal, window.TerminalViewTab);

            // Second click handles Atlas's earlier unanswered question notification instead of jumping back to Boreal.
            window.OpenLatestQuestion();
            Dispatcher.UIThread.RunJobs();
            if (window.TerminalViewTab is not null)
            {
                Assert.Same(atlas, window.TerminalViewTab);
            }
            else
            {
                Assert.NotNull(window.QuestionPanel);
                Assert.Same(atlas, window.QuestionPanel!.DataContext);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void DoneClickTargetClearsWhenTheTabResumesWorkingOrCloses()
    {
        // Resumes working via NoticeIdle poll and does not resurrect when idle again.
        var (vm1, tab1) = Setup();
        Poll(vm1, tab1, Activity.Busy, 0);
        Poll(vm1, tab1, Activity.Idle, 1);
        Poll(vm1, tab1, Activity.Idle, 7);
        Assert.Same(tab1, vm1.DoneClickTarget());
        Poll(vm1, tab1, Activity.Busy, 10);
        Assert.Null(vm1.DoneClickTarget());
        Poll(vm1, tab1, Activity.Idle, 11);
        Assert.Null(vm1.DoneClickTarget());

        // Resumes working via SetState (CPU Working) and does not resurrect when idle again.
        var (vm2, tab2) = Setup();
        vm2.Clock = () => T0.AddSeconds(5);
        vm2.UpdateChannel(tab2, new TabChannelState(new AgentStatus(AgentState.Done, "Done", T0.AddSeconds(4).ToUnixTimeMilliseconds()), [], []));
        Assert.Same(tab2, vm2.DoneClickTarget());
        tab2.SetState(TabState.Running, null, activity: Activity.Working);
        Assert.Null(vm2.DoneClickTarget());
        tab2.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Null(vm2.DoneClickTarget());

        // Resumes working via channel status Working.
        var (vm3, tab3) = Setup();
        vm3.Clock = () => T0.AddSeconds(5);
        vm3.UpdateChannel(tab3, new TabChannelState(new AgentStatus(AgentState.Done, "Done", T0.AddSeconds(4).ToUnixTimeMilliseconds()), [], []));
        Assert.Same(tab3, vm3.DoneClickTarget());
        vm3.UpdateChannel(tab3, new TabChannelState(new AgentStatus(AgentState.Working, "Next task", T0.AddSeconds(6).ToUnixTimeMilliseconds()), [], []));
        Assert.Null(vm3.DoneClickTarget());

        // Tab closes.
        var (vm4, tab4) = Setup();
        Poll(vm4, tab4, Activity.Busy, 0);
        Poll(vm4, tab4, Activity.Idle, 1);
        Poll(vm4, tab4, Activity.Idle, 7);
        Assert.Same(tab4, vm4.DoneClickTarget());
        tab4.SetState(TabState.Closed, null);
        Assert.Null(vm4.DoneClickTarget());

        // Tab CLI exits.
        var (vm5, tab5) = Setup();
        Poll(vm5, tab5, Activity.Busy, 0);
        Poll(vm5, tab5, Activity.Idle, 1);
        Poll(vm5, tab5, Activity.Idle, 7);
        Assert.Same(tab5, vm5.DoneClickTarget());
        tab5.SetState(TabState.CliExited, 0);
        Assert.Null(vm5.DoneClickTarget());

        // Channel done reported just before the turn finishes (still Busy) stays clickable briefly, then clears on next work.
        var (vm6, tab6) = Setup();
        tab6.SetState(TabState.Running, null, activity: Activity.Busy);
        var now = T0.AddSeconds(5);
        vm6.Clock = () => now;
        vm6.UpdateChannel(tab6, new TabChannelState(new AgentStatus(AgentState.Done, "Done", now.ToUnixTimeMilliseconds()), [], []));
        Assert.Same(tab6, vm6.DoneClickTarget());
        tab6.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Same(tab6, vm6.DoneClickTarget());
        tab6.SetState(TabState.Running, null, activity: Activity.Busy);
        Assert.Null(vm6.DoneClickTarget());
    }

    private sealed class CaptureSound : ISoundPlayer
    {
        public List<SoundEffect> Played { get; } = [];
        public void Play(SoundEffect effect) => Played.Add(effect);
    }

    [Fact]
    public void ChannelDoneWithoutOpenQuestionPlaysFinishedSoundIndependentOfNotifications()
    {
        // Notifications on: toast and Finished sound both fire (#639).
        var (vm1, tab1) = Setup(notifications: true, idleNotifications: true);
        var sound1 = new CaptureSound();
        vm1.Sound = sound1;
        vm1.Clock = () => T0.AddSeconds(5);
        vm1.UpdateChannel(tab1, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(4).ToUnixTimeMilliseconds()), [], []));
        Assert.Single(_notified);
        Assert.Equal([SoundEffect.Finished], sound1.Played);

        // Notifications off: no toast and no click target, but Finished sound still plays (#639).
        _notified.Clear();
        var (vm2, tab2) = Setup(notifications: false, idleNotifications: true);
        var sound2 = new CaptureSound();
        vm2.Sound = sound2;
        vm2.Clock = () => T0.AddSeconds(5);
        vm2.UpdateChannel(tab2, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(4).ToUnixTimeMilliseconds()), [], []));
        Assert.Empty(_notified);
        Assert.Null(vm2.DoneClickTarget());
        Assert.Equal([SoundEffect.Finished], sound2.Played);
    }

    [Fact]
    public void ChannelDoneFinishedSoundRespectsIdleNotificationsVisibilityAndDuplicateWindow()
    {
        // IdleNotifications off: no Finished sound.
        var (vm1, tab1) = Setup(notifications: true, idleNotifications: false);
        var sound1 = new CaptureSound();
        vm1.Sound = sound1;
        vm1.Clock = () => T0.AddSeconds(5);
        vm1.UpdateChannel(tab1, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(4).ToUnixTimeMilliseconds()), [], []));
        Assert.Empty(sound1.Played);

        // Window visible (!AllowInfoNotification): no Finished sound.
        var (vm2, tab2) = Setup(notifications: true, idleNotifications: true);
        var sound2 = new CaptureSound();
        vm2.Sound = sound2;
        vm2.WindowVisible = () => true;
        vm2.Clock = () => T0.AddSeconds(5);
        vm2.UpdateChannel(tab2, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(4).ToUnixTimeMilliseconds()), [], []));
        Assert.Empty(sound2.Played);

        // IdleNoticeJustSent: fallback already played Finished; late channel done within the duplicate window does not play again
        // even after the sound throttle has elapsed.
        var (vm3, tab3) = Setup(notifications: true, idleNotifications: true);
        var sound3 = new CaptureSound();
        var soundTime = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        vm3.Sound = sound3;
        vm3.SoundClock = () => soundTime;
        Poll(vm3, tab3, Activity.Busy, 0);
        Poll(vm3, tab3, Activity.Idle, 1);
        Poll(vm3, tab3, Activity.Idle, 7);
        Assert.Equal([SoundEffect.Finished], sound3.Played);

        soundTime = soundTime.Add(SoundCatalog.Throttle).AddSeconds(1);
        vm3.Clock = () => T0.AddSeconds(15);
        vm3.UpdateChannel(tab3, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(14).ToUnixTimeMilliseconds()), [], []));
        Assert.Equal([SoundEffect.Finished], sound3.Played);

        // Notifications off with sound on: the fallback's sound-only notice still marks the completion, so a channel done
        // 5-30 s later does not play the Finished sound a second time (#654).
        _notified.Clear();
        var (vm4, tab4) = Setup(notifications: false, idleNotifications: true);
        var sound4 = new CaptureSound();
        var soundTime4 = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        vm4.Sound = sound4;
        vm4.SoundClock = () => soundTime4;
        Poll(vm4, tab4, Activity.Busy, 0);
        Poll(vm4, tab4, Activity.Idle, 1);
        Poll(vm4, tab4, Activity.Idle, 7);
        Assert.Equal([SoundEffect.Finished], sound4.Played);
        Assert.Empty(_notified);

        soundTime4 = soundTime4.Add(SoundCatalog.Throttle).AddSeconds(1);
        vm4.Clock = () => T0.AddSeconds(20);
        vm4.UpdateChannel(tab4, new TabChannelState(new AgentStatus(AgentState.Done, "Finished", T0.AddSeconds(19).ToUnixTimeMilliseconds()), [], []));
        Assert.Equal([SoundEffect.Finished], sound4.Played);
        Assert.Empty(_notified);
    }

    [Fact]
    public void ChannelDoneWithOpenQuestionAndBlockedDoNotPlayFinishedSound()
    {
        var (vm, tab) = Setup(notifications: true, idleNotifications: true);
        var sound = new CaptureSound();
        vm.Sound = sound;
        vm.ShowQuestionNotification = (title, body) => { _notified.Add((title, body, true)); return null; };
        vm.Clock = () => T0.AddSeconds(5);

        // Blocked without open question: toast only, no Finished sound.
        vm.UpdateChannel(tab, new TabChannelState(new AgentStatus(AgentState.Blocked, "Need input", T0.AddSeconds(2).ToUnixTimeMilliseconds()), [], []));
        Assert.DoesNotContain(SoundEffect.Finished, sound.Played);

        // Done with open question: Question sound for the question, no Finished sound.
        var q = new TabQuestion("q1", "Ship it?", ["Yes"], false, T0.AddSeconds(3).ToUnixTimeMilliseconds());
        vm.UpdateChannel(tab, new TabChannelState(new AgentStatus(AgentState.Done, "Ready to ship", T0.AddSeconds(4).ToUnixTimeMilliseconds()), [q], []));
        Assert.DoesNotContain(SoundEffect.Finished, sound.Played);
        Assert.Contains(SoundEffect.Question, sound.Played);
    }
}
