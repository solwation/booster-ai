using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The "{tab} is done" notification of a tab that stopped working with nothing left to do (#620).</summary>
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
}
