using System.Text.Json;
using BoosterAI;
using Xunit;

/// <summary>No system notifications or sounds while the main window is visible, even unfocused (#325).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class WindowVisibilityNotifyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-visnotify").FullName;
    private readonly List<(string Title, string Body, bool Question)> _notified = [];

    public WindowVisibilityNotifyTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose() => TestFolder.Delete(_root);

    // Decision matrix: kind x (focused, visible). Visible = shown, not minimized, not fully covered.
    [Theory]
    [InlineData(NotifyKind.Info, false, false, true)]   // minimized, hidden to the tray, or fully covered: as before
    [InlineData(NotifyKind.Info, false, true, false)]   // visible but unfocused: skipped
    [InlineData(NotifyKind.Info, true, true, false)]    // focused
    [InlineData(NotifyKind.Info, true, false, false)]   // focused wins over a wrong probe
    [InlineData(NotifyKind.NeedsUser, false, false, true)]
    [InlineData(NotifyKind.NeedsUser, false, true, true)] // questions and approvals ignore visibility
    [InlineData(NotifyKind.NeedsUser, true, true, true)]  // focus rule stays with the caller, as before
    public void PolicyMatrix(NotifyKind kind, bool focused, bool visible, bool expected) =>
        Assert.Equal(expected, NotificationPolicy.Allow(kind, focused, visible));

    [Fact]
    public void SimpleVisibilityIsShownAndNotMinimized()
    {
        Assert.True(WindowVisibility.IsVisibleSimple(true, false));
        Assert.False(WindowVisibility.IsVisibleSimple(true, true));
        Assert.False(WindowVisibility.IsVisibleSimple(false, false));
    }

    [Fact]
    public void CoveredMeansNoSampleShowsTheWindow()
    {
        Assert.True(WindowVisibility.AnyPointOurs(0, 0, 1000, 800, (_, _) => true));
        Assert.False(WindowVisibility.AnyPointOurs(0, 0, 1000, 800, (_, _) => false)); // fully covered
        Assert.False(WindowVisibility.AnyPointOurs(0, 0, 1000, 800, (_, _) => null)); // off every screen
        Assert.False(WindowVisibility.AnyPointOurs(0, 0, 0, 0, (_, _) => true));       // empty rectangle
        // Half covered: the right half belongs to another window.
        Assert.True(WindowVisibility.AnyPointOurs(0, 0, 1000, 800, (x, _) => x < 500));
        // Partly off screen: only the left part is on a screen and ours.
        Assert.True(WindowVisibility.AnyPointOurs(-600, 0, 400, 800, (x, _) => x < 0 ? null : true));
        // Samples stay inside the rectangle.
        AnyOutside(0, 0, 1000, 800);
        AnyOutside(-500, 100, -100, 300);
    }

    private static void AnyOutside(int l, int t, int r, int b) =>
        WindowVisibility.AnyPointOurs(l, t, r, b, (x, y) => { Assert.InRange(x, l, r); Assert.InRange(y, t, b); return false; });

    private (MainViewModel Vm, TabViewModel Sub, TabSession Session) Setup(Func<bool> visible, List<(string, string)>? quota = null)
    {
        var vm = new MainViewModel(new AppConfig
        {
            Notifications = true, TabStatusChannel = true, QuotaWarn = true,
            Tabs = [new() { Name = "Atlas", Llm = "claude", SubTabs = [new() { Name = "Atlas-api", Llm = "codex" }] }],
        })
        { WindowVisible = visible };
        vm.ShowNotification = (title, body, question) => _notified.Add((title, body, question));
        vm.ShowQuestionNotification = (title, body) =>
        {
            _notified.Add((title, body, true));
            return null;
        };
        vm.ChannelNotifyAfter = 0;
        var sub = vm.Tabs[1];
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        sub.LaunchedAs = sub.ToConfig(forLaunch: true);
        sub.Session = session;
        sub.Track = session.NewTrack(statusChannel: true);
        sub.SetState(TabState.Running, null, activity: Activity.Idle);
        return (vm, sub, session);
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static void Write(TabSession session, TabViewModel row, object evt) =>
        File.AppendAllText(Path.Combine(session.Directory, TabChannel.EventsFile(row.TrackId!)), JsonSerializer.Serialize(evt) + "\n");

    private static void Poll(MainViewModel vm, TabSession session, TabViewModel row) => vm.UpdateChannel(row, session.ReadChannel(row.TrackId!));

    [Fact]
    public void VisibleButUnfocusedSkipsStatusDoneAndKeepsQuestions()
    {
        var visible = true;
        var (vm, sub, session) = Setup(() => visible);
        vm.SetMainWindowFocused(false);
        Write(session, sub, new { v = 1, at = Now - 3000, kind = "status", state = "working", text = "Building" });
        Poll(vm, session, sub);
        Write(session, sub, new { v = 1, at = Now - 2000, kind = "status", state = "done", text = "All green" });
        Poll(vm, session, sub);
        Assert.Empty(_notified);

        Write(session, sub, new { v = 1, at = Now - 1000, kind = "question", id = "q1", text = "Which branch?", options = new[] { "main" }, free = true });
        Poll(vm, session, sub);
        Assert.Equal([("Atlas-api has a question", "Which branch?", true)], _notified);
    }

    [Fact]
    public void SuppressedStatusIsNotQueuedNorSentWhenTheWindowIsHiddenLater()
    {
        var visible = true;
        var (vm, sub, session) = Setup(() => visible);
        vm.SetMainWindowFocused(false);
        Write(session, sub, new { v = 1, at = Now - 3000, kind = "status", state = "working", text = "Building" });
        Poll(vm, session, sub);
        Assert.Empty(_notified);
        visible = false; // minimized now: the old text is not sent late, and the same text never repeats
        Poll(vm, session, sub);
        Assert.Empty(_notified);
        // A new text notifies at once: the skipped one did not start the one-minute throttle.
        Write(session, sub, new { v = 1, at = Now - 2000, kind = "status", state = "working", text = "Testing" });
        Poll(vm, session, sub);
        Assert.Equal([("Testing", false)], _notified.Select(n => (n.Body, n.Question)));
    }

    [Fact]
    public void NotVisibleNotifiesAsBefore()
    {
        var (vm, sub, session) = Setup(() => false);
        vm.SetMainWindowFocused(false);
        Write(session, sub, new { v = 1, at = Now - 2000, kind = "status", state = "done", text = "All green" });
        Poll(vm, session, sub);
        Assert.Single(_notified);
    }

    [Fact]
    public void QuotaWarningsAndSoundsAreSkippedOnlyWhileVisible()
    {
        var quota = new List<(string, string)>();
        var sounds = new List<SoundEffect>();
        var visible = true;
        var vm = new MainViewModel(new AppConfig { Notifications = true, QuotaWarn = true, SoundEffects = true }) { WindowVisible = () => visible, Sound = new RecordingSound(sounds) };
        vm.QuotaNotify = (t, b) => quota.Add((t, b));
        Assert.False(vm.AllowInfoNotification());
        visible = false;
        Assert.True(vm.AllowInfoNotification());
        vm.SetMainWindowFocused(true);
        Assert.False(vm.AllowInfoNotification());
        vm.WindowVisible = () => throw new InvalidOperationException("probe failed");
        vm.SetMainWindowFocused(false);
        Assert.True(vm.AllowInfoNotification()); // a failing probe means notify as before
    }

    private sealed class RecordingSound(List<SoundEffect> played) : ISoundPlayer
    {
        public void Play(SoundEffect effect) => played.Add(effect);
    }
}
