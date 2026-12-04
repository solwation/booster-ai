using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;
using Process = System.Diagnostics.Process;
using System.Text;
using System.Text.Json;
using BoosterAI;
using Xunit;

/// <summary>"Waiting for approval" (#295): claude's permission prompt in the tab log, the row's state and badge, the notification once.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ApprovalTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-approval").FullName;
    private readonly List<(string Title, string Body, bool Open)> _notified = [];

    public ApprovalTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Input(string message) => Convert.ToBase64String(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { hook_event_name = "Notification", message, notification_type = "permission_prompt" })));

    private static string Waiting(long at = 300) => $"100 cli-start\n200 busy\n{at} approval msg={Input("Claude needs your permission to use Bash")}\n";

    [Fact]
    public void ApprovalWaitsUntilTheTurnGoesOn()
    {
        var log = TabLog.Parse(Waiting());
        Assert.Equal(300, log.ApprovalAt);
        Assert.Equal("Claude needs your permission to use Bash", log.ApprovalMessage);
        // A prompt in the middle of a turn is never idle, also after an idle that came first.
        Assert.Equal(Activity.Busy, log.Activity);
        Assert.Equal(Activity.Busy, TabLog.Parse("100 cli-start\n200 idle\n300 approval\n").Activity);
        Assert.Equal(300, TabLog.Parse("100 cli-start\n300 approval\n").ApprovalAt);
        Assert.Null(TabLog.Parse("100 cli-start\n300 approval\n").ApprovalMessage);

        foreach (var clear in new[] { "400 resumed", "400 busy", "400 idle", "400 waiting", "400 cli-exit rc=0", "400 cli-start", "300 input-typed", "400 input-typed" })
        {
            var cleared = TabLog.Parse(Waiting() + clear + "\n");
            Assert.Null(cleared.ApprovalAt);
            Assert.Null(cleared.ApprovalMessage);
        }
        // A key typed before the prompt was reported (bs_pty logs the key's own time) leaves it waiting.
        Assert.Equal(300, TabLog.Parse(Waiting() + "299 input-typed\n").ApprovalAt);
        // A later prompt waits again.
        Assert.Equal(600, TabLog.Parse(Waiting() + "400 resumed\n600 approval\n").ApprovalAt);
        // Without a prompt the log reads as before.
        Assert.Equal(TabLog.Parse("100 cli-start\n200 busy\n300 idle\n"), TabLog.Parse("100 cli-start\n200 busy\n300 idle\n400 resumed\n"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("not base64!", null)]
    [InlineData("eyJtZXNzYWdlIjoxfQ==", null)] // {"message":1}
    [InlineData("eyJtZXNz", null)] // cut off
    public void AnUnreadableMessageIsNull(string? base64, string? expected) => Assert.Equal(expected, TabLog.ApprovalText(base64));

    [Fact]
    public void TheMessageIsOneShortLine() =>
        Assert.Equal(200, TabLog.ApprovalText(Input("Claude needs\nyour " + new string('x', 400)))!.Length);

    /// <summary>The log of a real Claude Code 2.1.332 permission prompt that was approved (docs/DETAILS.md, #295 verification).</summary>
    [Fact]
    public void ARealPromptIsReadAndCleared()
    {
        const string input = "eyJzZXNzaW9uX2lkIjoiMDAwMCIsImN3ZCI6Ii9zcnYvYXRsYXMiLCJob29rX2V2ZW50X25hbWUiOiJOb3RpZmljYXRpb24iLCJtZXNzYWdlIjoiQ2xhdWRlIG5lZWRzIHlvdXIgcGVybWlzc2lvbiIsIm5vdGlmaWNhdGlvbl90eXBlIjoicGVybWlzc2lvbl9wcm9tcHQifQ==";
        var text = $"1795889200000 cli-start\n1795889208811 busy\n1795889216340 approval msg={input}\n";
        var waiting = TabLog.Parse(text);
        Assert.Equal(1795889216340, waiting.ApprovalAt);
        Assert.Equal("Claude needs your permission", waiting.ApprovalMessage);
        var done = TabLog.Parse(text + "1795889217563 resumed\n1795889218837 idle\n");
        Assert.Null(done.ApprovalAt);
        Assert.Equal(Activity.Idle, done.Activity);
    }

    private static JsonElement Hooks(string json) => JsonDocument.Parse(json).RootElement.GetProperty("hooks");

    [Fact]
    public void ClaudeReportsOnlyPermissionPrompts()
    {
        var hooks = Hooks(TabSession.HooksJson("/s/it's/tab1.log"));
        var notification = Assert.Single(hooks.GetProperty("Notification").EnumerateArray());
        Assert.Equal("permission_prompt", notification.GetProperty("matcher").GetString());
        var command = notification.GetProperty("hooks")[0].GetProperty("command").GetString()!;
        Assert.Contains("approval msg=", command);
        Assert.Contains("'/s/it'\\''s/tab1.approval'", command);
        foreach (var name in new[] { "PostToolUse", "PostToolUseFailure", "PermissionDenied" })
            Assert.Contains(" resumed", Assert.Single(hooks.GetProperty(name).EnumerateArray()).GetProperty("hooks")[0].GetProperty("command").GetString());
        foreach (var name in new[] { "UserPromptSubmit", "Stop" })
            Assert.Contains("rm -f '/s/it'\\''s/tab1.approval'", hooks.GetProperty(name)[0].GetProperty("hooks")[0].GetProperty("command").GetString());
        // With the status channel the reminder runs after every tool call too, first, as before (#288).
        var post = Hooks(TabSession.HooksJson("/s/tab1.log", statusReminder: true)).GetProperty("PostToolUse")[0].GetProperty("hooks");
        Assert.Equal([TabChannelAgent.ReminderHookCommand, hooks.GetProperty("PostToolUse")[0].GetProperty("hooks")[0].GetProperty("command").GetString()!
            .Replace("/s/it'\\''s/", "/s/")], post.EnumerateArray().Select(h => h.GetProperty("command").GetString()));
    }

    /// <summary>The hook commands as Claude runs them (sh -c, the hook input on stdin): approval with its message, resumed once.</summary>
    [LinuxFact]
    public void HooksLogTheApprovalAndItsAnswerOnce()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Path.Combine(_root, "it's here");
        Directory.CreateDirectory(dir);
        var logPath = Path.Combine(dir, "tab1.log");
        var hooks = Hooks(TabSession.HooksJson(logPath));
        string Command(string name) => hooks.GetProperty(name)[0].GetProperty("hooks")[0].GetProperty("command").GetString()!;
        void Run(string name, string input)
        {
            var psi = new ProcessStartInfo("sh") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = dir };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(Command(name));
            using var p = Process.Start(psi)!;
            try
            {
                try { p.StandardInput.Write(input); p.StandardInput.Close(); } catch (IOException) { }
                Assert.Equal("", p.StandardOutput.ReadToEnd());
                Assert.Equal("", p.StandardError.ReadToEnd());
                Assert.True(p.WaitForExit(10_000));
                Assert.Equal(0, p.ExitCode);
            }
            finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        }
        var flag = Path.Combine(dir, "tab1.approval");
        // No prompt open: a tool call logs nothing (no line per tool call).
        Run("PostToolUse", "{}");
        Assert.False(File.Exists(logPath));

        Run("UserPromptSubmit", "{}");
        Run("Notification", JsonSerializer.Serialize(new { hook_event_name = "Notification", message = "Claude needs your permission to use Bash", notification_type = "permission_prompt" }));
        Assert.True(File.Exists(flag));
        var waiting = TabLog.Parse("1 cli-start\n" + File.ReadAllText(logPath));
        Assert.NotNull(waiting.ApprovalAt);
        Assert.Equal("Claude needs your permission to use Bash", waiting.ApprovalMessage);

        Run("PostToolUse", "{}");
        Run("PostToolUseFailure", "{}");
        Assert.False(File.Exists(flag));
        var lines = File.ReadAllLines(logPath);
        Assert.Equal(["busy", "approval", "resumed"], lines.Select(l => l.Split(' ')[1]));
        Assert.Null(TabLog.Parse("1 cli-start\n" + File.ReadAllText(logPath)).ApprovalAt);

        // The next prompt or the end of the turn drop an open flag, so no stale "resumed" follows later.
        Run("Notification", "{}");
        Run("Stop", "{\"background_tasks\":[]}");
        Assert.False(File.Exists(flag));
        Run("PermissionDenied", "{}");
        Assert.Equal(["busy", "approval", "resumed", "approval", "idle"], File.ReadAllLines(logPath).Select(l => l.Split(' ')[1]));
    }

    private (MainViewModel Vm, TabViewModel Project, TabViewModel Sub, TabSession Session) Setup(bool notifications = true, bool approvalNotifications = true)
    {
        var vm = new MainViewModel(new AppConfig
        {
            Notifications = notifications, ApprovalNotifications = approvalNotifications,
            Tabs = [new() { Name = "Atlas", Llm = "codex", SubTabs = [new() { Name = "Atlas-api", Llm = "claude" }] }],
        });
        vm.ShowNotification = (title, body, open) => _notified.Add((title, body, open));
        vm.ChannelNotifyAfter = 0;
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        var sub = vm.Tabs[1];
        sub.LaunchedAs = sub.ToConfig(forLaunch: true);
        sub.Session = session;
        sub.Track = session.NewTrack();
        sub.SetState(TabState.Running, null, activity: Activity.Busy);
        return (vm, vm.Tabs[0], sub, session);
    }

    [Fact]
    public void TheRowShowsTheWaitAndNotifiesOncePerPrompt()
    {
        var (vm, project, sub, _) = Setup();
        var id = sub.TrackId!;
        vm.UpdateApproval(sub, id, TabState.Running, TabLog.Parse("100 cli-start\n200 busy\n"));
        Assert.False(sub.AwaitingApproval);
        Assert.False(project.HasApprovalBadge);
        Assert.Empty(_notified);

        var log = TabLog.Parse(Waiting());
        vm.UpdateApproval(sub, id, TabState.Running, log);
        Assert.True(sub.AwaitingApproval);
        Assert.Equal("Waiting for approval", sub.StatusText);
        Assert.Contains("Claude needs your permission to use Bash", sub.StatusTip);
        Assert.Equal(StatusDotKind.Idle, sub.StatusDot);
        Assert.Equal("ApprovalDotBrush", sub.StatusBrushKey);
        Assert.True(sub.HasApprovalBadge);
        Assert.Equal("!", sub.ApprovalBadgeText);
        Assert.Equal("Waiting for approval: Atlas-api", sub.ApprovalBadgeName);
        // The project's badge stands for its subtab, as the "?" badge does; a click goes to the subtab.
        Assert.True(project.HasApprovalBadge);
        Assert.Same(sub, project.ApprovalTarget);
        Assert.StartsWith("Atlas-api: ", project.ApprovalBadgeTip);
        Assert.False(sub.HasQuestionBadge);
        var note = Assert.Single(_notified);
        Assert.Equal(("Atlas-api is waiting for approval", "Claude needs your permission to use Bash", true), note);
        Assert.Same(sub, vm.ApprovalClickTarget());

        // Every later poll of the same prompt: no second notification.
        vm.UpdateApproval(sub, id, TabState.Running, log);
        vm.UpdateApproval(sub, id, TabState.Running, TabLog.Parse(Waiting() + "250 input-typed\n"));
        Assert.Single(_notified);

        // Answered: the state, the badge and the click target go away.
        vm.UpdateApproval(sub, id, TabState.Running, TabLog.Parse(Waiting() + "400 resumed\n"));
        Assert.False(sub.AwaitingApproval);
        Assert.False(project.HasApprovalBadge);
        Assert.Equal("Running", sub.StatusText);
        Assert.Null(vm.ApprovalClickTarget());

        // The next prompt notifies again.
        vm.UpdateApproval(sub, id, TabState.Running, TabLog.Parse(Waiting() + "400 resumed\n500 approval\n"));
        Assert.Equal(2, _notified.Count);
        Assert.Equal("The agent waits for you to approve or deny a step in the terminal.", _notified[1].Body);

        // A CLI that no longer runs waits for nothing.
        vm.UpdateApproval(sub, id, TabState.CliExited, TabLog.Parse(Waiting(700)));
        Assert.False(sub.AwaitingApproval);
        Assert.Equal(2, _notified.Count);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void TheNotificationCanBeTurnedOff(bool notifications, bool approvalNotifications)
    {
        var (vm, _, sub, _) = Setup(notifications, approvalNotifications);
        vm.UpdateApproval(sub, sub.TrackId!, TabState.Running, TabLog.Parse(Waiting()));
        Assert.True(sub.AwaitingApproval);
        Assert.Empty(_notified);
    }

    [Fact]
    public void APromptFromBeforeThisStartOnlyShowsItsBadge()
    {
        var (vm, _, sub, _) = Setup();
        vm.ChannelNotifyAfter = 1000;
        vm.UpdateApproval(sub, sub.TrackId!, TabState.Running, TabLog.Parse(Waiting(300)));
        Assert.True(sub.HasApprovalBadge);
        Assert.Empty(_notified);
        Assert.Null(vm.ApprovalClickTarget());
    }

    [Fact]
    public void AQuestionNotifiedLaterTakesTheClick()
    {
        var (_, _, _, session) = Setup();
        var withChannel = new MainViewModel(new AppConfig { TabStatusChannel = true, Tabs = [new() { Name = "Boreal", Llm = "claude" }] });
        withChannel.ShowNotification = (title, body, open) => _notified.Add((title, body, open));
        withChannel.ChannelNotifyAfter = 0;
        var row = withChannel.Tabs[0];
        row.LaunchedAs = row.ToConfig(forLaunch: true);
        row.Session = session;
        row.Track = session.NewTrack(statusChannel: true);
        row.SetState(TabState.Running, null, activity: Activity.Busy);
        withChannel.UpdateApproval(row, row.TrackId!, TabState.Running, TabLog.Parse(Waiting()));
        Assert.Same(row, withChannel.ApprovalClickTarget());
        File.WriteAllText(Path.Combine(session.Directory, TabChannel.EventsFile(row.TrackId!)),
            JsonSerializer.Serialize(new { v = 1, at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), kind = "question", id = "q1", text = "Which branch?", options = new[] { "main" }, free = false }) + "\n");
        withChannel.UpdateChannel(row, session.ReadChannel(row.TrackId!));
        Assert.Null(withChannel.ApprovalClickTarget());
        Assert.Same(row, withChannel.QuestionTarget());
    }

    [Fact]
    public void ATabWaitingForApprovalIsNotRestartedWhenIdle()
    {
        var (vm, _, sub, _) = Setup();
        vm.UpdateApproval(sub, sub.TrackId!, TabState.Running, TabLog.Parse(Waiting()));
        sub.PendingRestart = true;
        // Even an idle reading (or the agent's blocked status, #279) does not restart it while the prompt waits.
        vm.RestartWhenIdle(sub, TabState.Running, Activity.Idle);
        Assert.True(sub.PendingRestart);
        vm.UpdateApproval(sub, sub.TrackId!, TabState.Running, TabLog.Parse(Waiting() + "400 idle\n"));
        vm.RestartWhenIdle(sub, TabState.Running, Activity.Idle);
        Assert.False(sub.PendingRestart);
    }

    [Fact]
    public void AutoClearNeverTypesIntoAWaitingPrompt()
    {
        var claude = new TabConfig { Name = "Atlas", Llm = "claude" };
        var now = DateTime.UtcNow;
        var idle = DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeMilliseconds();
        var text = $"{idle - 2000} cli-start\n{idle - 1500} input-ready protocol=2\n{idle - 1000} busy\n{idle} idle\n";
        var quiet = DateTimeOffset.FromUnixTimeMilliseconds(idle).UtcDateTime;
        Assert.NotNull(AutoClear.Due(true, 5, claude, TabState.Running, Activity.Idle, false, false, TabLog.Parse(text), quiet, null, now));
        var waiting = TabLog.Parse(text + $"{idle + 1000} approval\n");
        Assert.Equal(Activity.Busy, waiting.Activity);
        Assert.Null(AutoClear.Due(true, 5, claude, TabState.Running, Activity.Idle, false, false, waiting, quiet, null, now));
        Assert.Null(AutoClear.Due(true, 5, claude, TabState.Running, waiting.Activity, false, false, waiting, quiet, null, now));
        Assert.Null(OrchestraReload.Due(new TabConfig { Name = "Atlas", Llm = "claude", Orkester = true }, TabState.Running, waiting.Activity, false, false, waiting, quiet, null, now));
    }
}
