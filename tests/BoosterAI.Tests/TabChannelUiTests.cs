using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

/// <summary>The tab status channel in the main window (#249): status line, question badge, answers once, stale questions, notifications.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TabChannelUiTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-channel-ui").FullName;
    private readonly List<(string Title, string Body, bool Question)> _notified = [];
    private readonly List<string> _dismissedNotices = [];

    public TabChannelUiTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose() => TestFolder.Delete(_root);

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string Status(long at, string state, string text) =>
        JsonSerializer.Serialize(new { v = 1, at, kind = "status", state, text }) + "\n";

    private static string Question(long at, string id, string text, string[] options, bool free, long? expiresAt = null) =>
        expiresAt is { } exp
            ? JsonSerializer.Serialize(new { v = 1, at, kind = "question", id, text, options, free, expires_at = exp }) + "\n"
            : JsonSerializer.Serialize(new { v = 1, at, kind = "question", id, text, options, free }) + "\n";

    /// <summary>A project "Atlas" with a running subtab "Atlas-api" whose channel lives in a real session folder.</summary>
    private (MainViewModel Vm, TabViewModel Project, TabViewModel Sub, TabSession Session) Setup(bool notifications = true, bool channel = true)
    {
        var vm = new MainViewModel(new AppConfig
        {
            Notifications = notifications, TabStatusChannel = channel,
            Tabs = [new() { Name = "Atlas", Llm = "claude", SubTabs = [new() { Name = "Atlas-api", Llm = "codex" }] }],
        });
        vm.ShowNotification = (title, body, question) => _notified.Add((title, body, question));
        vm.ShowQuestionNotification = (title, body) =>
        {
            _notified.Add((title, body, true));
            return () => _dismissedNotices.Add(body);
        };
        vm.ChannelNotifyAfter = 0;
        var project = vm.Tabs[0];
        var sub = vm.Tabs[1];
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        sub.LaunchedAs = sub.ToConfig(forLaunch: true);
        sub.Session = session;
        sub.Track = session.NewTrack(statusChannel: true);
        sub.SetState(TabState.Running, null, activity: Activity.Idle);
        return (vm, project, sub, session);
    }

    private static void Write(TabSession session, TabViewModel row, string events) =>
        File.AppendAllText(Path.Combine(session.Directory, TabChannel.EventsFile(row.TrackId!)), events);

    private static void Poll(MainViewModel vm, TabSession session, TabViewModel row) => vm.UpdateChannel(row, session.ReadChannel(row.TrackId!));

    private static string AnswerFile(TabSession session, TabViewModel row, string id) =>
        Path.Combine(session.Directory, TabChannel.AnswersDirectory(row.TrackId!), id);

    private sealed class CaptureSound : ISoundPlayer
    {
        public List<SoundEffect> Played { get; } = [];
        public void Play(SoundEffect effect) => Played.Add(effect);
    }

    [Fact]
    public void ANewQuestionPlaysTheQuestionSoundOnceAndNotOnReread()
    {
        var (vm, _, sub, session) = Setup();
        var sound = new CaptureSound();
        vm.Sound = sound;
        Write(session, sub, Question(Now - 1000, "q1", "Which branch?", ["main"], false));
        Poll(vm, session, sub);
        Poll(vm, session, sub);
        Assert.Equal([SoundEffect.Question], sound.Played);
    }

    [Fact]
    public void QuestionsKnownBeforeAnsweredOrCancelledPlayNoSound()
    {
        var (vm, _, sub, session) = Setup();
        var sound = new CaptureSound();
        vm.Sound = sound;
        // One clock reading: Now moves between reads, and the cancellation must name the question's exact time.
        var now = Now;
        var asked = now - 3000;
        // Known when read (older than the start of the reading), and one that is already withdrawn.
        vm.ChannelNotifyAfter = now - 2000;
        Write(session, sub, Question(asked, "old", "Old?", [], true));
        Write(session, sub, Question(now - 1500, "gone", "Gone?", [], true));
        Write(session, sub, JsonSerializer.Serialize(new { v = 1, at = now - 1000, kind = "question-cancelled", id = "gone", question_at = now - 1500 }) + "\n");
        Poll(vm, session, sub);
        Assert.Empty(sound.Played);
    }

    [Fact]
    public void TheQuestionSoundFollowsItsOwnSwitchAndTheMainOne()
    {
        foreach (var (effects, question) in new[] { (true, false), (false, true) })
        {
            var (vm, _, sub, session) = Setup();
            vm.Sound = new CaptureSound();
            vm.SoundEffects = effects;
            vm.QuestionSound = question;
            Write(session, sub, Question(Now - 1000, "q1", "Which branch?", [], true));
            Poll(vm, session, sub);
            Assert.Empty(((CaptureSound)vm.Sound).Played);
        }
    }

    [Fact]
    public void TheQuestionSoundDoesNotDependOnNotifications()
    {
        var (vm, _, sub, session) = Setup(notifications: false);
        var sound = new CaptureSound();
        vm.Sound = sound;
        Write(session, sub, Question(Now - 1000, "q1", "Which branch?", [], true));
        Poll(vm, session, sub);
        Assert.Equal([SoundEffect.Question], sound.Played);
    }

    [Fact]
    public void StatusAndQuestionAreShownOnTheTabAndItsProject()
    {
        var (vm, project, sub, session) = Setup();
        Assert.False(sub.HasAgentStatus);
        Assert.False(project.HasQuestionBadge);
        Write(session, sub, Status(Now - 2000, "blocked", "Need the branch\nfor the fix") + Question(Now - 1000, "q1", "Which branch?", ["main", "dev"], true));
        Poll(vm, session, sub);

        Assert.True(sub.HasAgentStatus);
        Assert.True(sub.AgentBlocked);
        Assert.Equal("Blocked: Need the branch for the fix", sub.AgentStatusText);
        Assert.Contains("Need the branch\nfor the fix", sub.AgentStatusTip);
        Assert.Contains("Atlas-api", sub.AgentStatusName);
        Assert.False(project.HasAgentStatus);

        Assert.True(sub.HasQuestionBadge);
        Assert.True(project.HasQuestionBadge);
        Assert.Equal("?", project.QuestionBadgeText);
        Assert.Equal("Atlas-api: Which branch?", project.QuestionBadgeTip);
        Assert.Equal("Atlas: 1 question from the agent. Open the question", project.QuestionBadgeName);
        var q = Assert.Single(project.GroupQuestions);
        Assert.Same(q, Assert.Single(sub.GroupQuestions));
        Assert.Equal("Which branch?", q.Text);
        Assert.Equal(["main", "dev"], q.Options.Select(o => o.Text));
        Assert.Equal("Answer dev", q.Options[1].Name);
        Assert.True(q.Free);
        Assert.True(q.CanAnswer);
        Assert.False(q.IsStale);
        Assert.Same(sub, vm.QuestionTarget());

        // The next poll keeps the same view model, so a typed answer survives it.
        q.FreeText = "draft";
        Poll(vm, session, sub);
        Assert.Same(q, Assert.Single(sub.GroupQuestions));
        Assert.Equal("draft", q.FreeText);
    }

    [Fact]
    public void AnAnswerIsWrittenOnceAndTheBadgeDisappears()
    {
        var (vm, project, sub, session) = Setup();
        Write(session, sub, Question(Now - 1000, "q1", "Which branch?", ["main", "dev"], false));
        Poll(vm, session, sub);
        var q = Assert.Single(sub.GroupQuestions);
        var option = q.Options[1];
        Assert.False(q.Free);

        Assert.Equal(AnswerResult.Answered, option.Choose());
        var file = AnswerFile(session, sub, "q1");
        var written = File.ReadAllText(file);
        Assert.Equal("dev", TabChannel.ParseAnswer(written)!.Text);
        Assert.False(sub.HasQuestionBadge);
        Assert.False(project.HasQuestionBadge);
        Assert.Empty(project.GroupQuestions);
        Assert.Contains("Atlas-api", vm.Status);
        Assert.Equal(Loc.Get("question.receipt.saved"), Assert.Single(vm.AnswerReceipts).Message);
        vm.AdvanceAnswerReceipts(Environment.TickCount64 + 4000);
        Assert.Empty(vm.AnswerReceipts);

        // A second click, Enter or another answer does not write again.
        Assert.Null(option.Choose());
        Assert.Null(q.Options[0].Choose());
        Assert.False(q.CanAnswer);
        Assert.Equal(AnswerResult.AlreadyAnswered, session.Answer(sub.TrackId!, "q1", "main"));
        Assert.Equal(written, File.ReadAllText(file));
        Poll(vm, session, sub);
        Assert.False(sub.HasQuestionBadge);
    }

    private static string WithReceipt(string id, long at) =>
        JsonSerializer.Serialize(new { v = 1, at, kind = "question", id, text = "Continue?", receipt = true }) + "\n";

    private static string Receipt(TabAnswer a) =>
        JsonSerializer.Serialize(new { v = 1, at = Now, kind = "answer-read", id = a.Id, question_at = a.QuestionAt, answer_at = a.At }) + "\n";

    [Fact]
    public void ReadReceiptMatchesBothTimestampsAndDoesNotConfirmAnotherReply()
    {
        var (vm, _, sub, session) = Setup();
        var at = Now - 1000;
        Write(session, sub, WithReceipt("q", at) + WithReceipt("r", at));
        Poll(vm, session, sub);
        foreach (var q in sub.GroupQuestions.ToArray()) Assert.Equal(AnswerResult.Answered, q.Answer("yes"));
        Assert.Equal(2, vm.AnswerReceipts.Count);
        var a = TabChannel.ReadAnswer(AnswerFile(session, sub, "q"))!;
        Write(session, sub, Receipt(a with { QuestionAt = at - 1 }) + Receipt(a with { At = a.At - 1 }));
        Poll(vm, session, sub);
        Assert.All(vm.AnswerReceipts, r => Assert.Equal(Loc.Get("question.receipt.waiting"), r.Message));
        Write(session, sub, Receipt(a));
        Poll(vm, session, sub);
        Assert.True(vm.AnswerReceipts[0].Read);
        Assert.False(vm.AnswerReceipts[1].Read);

        var later = Environment.TickCount64 + 7000;
        vm.AdvanceAnswerReceipts(later);
        Assert.True(Assert.Single(vm.AnswerReceipts).Unconfirmed);
        vm.AdvanceAnswerReceipts(later + 4000);
        Assert.Empty(vm.AnswerReceipts);
        Poll(vm, session, sub);
        Assert.Empty(vm.AnswerReceipts);
    }

    [Fact]
    public void AnOldPanelCannotAnswerAReplacementQuestionWithTheSameId()
    {
        var (vm, _, sub, session) = Setup();
        var at = Now - 1000;
        Write(session, sub, WithReceipt("q", at));
        Poll(vm, session, sub);
        var old = Assert.Single(sub.GroupQuestions);
        Write(session, sub, WithReceipt("q", at + 1));
        Assert.Equal(AnswerResult.UnknownQuestion, old.Answer("yes"));
        Assert.False(File.Exists(AnswerFile(session, sub, "q")));
        Assert.Empty(vm.AnswerReceipts);
        Assert.Equal(at + 1, Assert.Single(sub.GroupQuestions).Question.At);
    }

    [Fact]
    public void TheReceiptShowsOverEitherPageWithoutTakingTheKeyboard() => UiSession.Run(() =>
    {
        var (vm, _, sub, session) = Setup(notifications: false);
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            var receipts = window.FindControl<ItemsControl>("Receipts")!;
            void Check(string key)
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.False(receipts.IsHitTestVisible);
                Assert.Contains(receipts.GetVisualDescendants().OfType<ShimmerText>(),
                    t => t.SweepOnChange && t.Text == Loc.Get(key) && t.IsEffectivelyVisible && t.Bounds.Width > 0);
            }
            Write(session, sub, WithReceipt("q", Now - 1000));
            Poll(vm, session, sub);
            Assert.Equal(AnswerResult.Answered, Assert.Single(sub.GroupQuestions).Answer("yes"));
            Check("question.receipt.waiting");
            window.OpenTerminalView(sub);
            vm.ShowSampleMonitor(compact: true);
            Check("question.receipt.waiting");
            var focus = window.FocusManager!.GetFocusedElement();
            Write(session, sub, Receipt(TabChannel.ReadAnswer(AnswerFile(session, sub, "q"))!));
            Poll(vm, session, sub);
            Check("question.receipt.read");
            Assert.Same(focus, window.FocusManager.GetFocusedElement());
            vm.AdvanceAnswerReceipts(Environment.TickCount64 + 4000);
            window.UpdateLayout();
            Assert.True(window.FindControl<MonitorToastView>("MonitorToast")!.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TerminalStarGlimmersOnlyOnTheCompactSummaryWithMotionEnabled(bool motion) => UiSession.Run(() =>
    {
        var before = MonitorToastView.Animate;
        var (vm, _, sub, _) = Setup(notifications: false);
        MonitorToastView.Animate = motion;
        var window = new MainWindow(vm);
        try
        {
            window.Show();
            window.OpenTerminalView(sub);
            var toast = window.FindControl<MonitorToastView>("MonitorToast")!;
            var star = toast.FindControl<Panel>("SummarySparkle")!;
            var preview = toast.FindControl<TextBlock>("PreviewText")!;
            void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            Layout();
            Assert.False(star.IsEffectivelyVisible);
            Assert.False(AnimationPace.IsRunning(star));
            vm.ShowSampleMonitor(compact: true);
            Layout();
            Assert.True(star.IsEffectivelyVisible);
            Assert.Equal(motion, AnimationPace.IsRunning(star));
            Assert.Equal(vm.MonitorSummaryName, Avalonia.Automation.AutomationProperties.GetName(toast.Frame));
            Assert.DoesNotContain(toast.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text == Loc.Get("monitor.flag.text"));

            var position = preview.TranslatePoint(default, window);
            double At(double seconds, string part)
            {
                AnimationPace.Now = () => TimeSpan.FromSeconds(seconds);
                AnimationPace.Tick();
                Layout();
                Assert.Equal(position, preview.TranslatePoint(default, window));
                return toast.FindControl<Avalonia.Controls.Shapes.Path>(part)!.Opacity;
            }
            foreach (var (part, peak) in new[] { ("BottomGlint", 0.35), ("StarLight", 0.7), ("TopGlint", 1.05) })
            {
                var rest = At(0, part);
                Assert.Equal(motion, At(peak, part) > rest);
                Assert.Equal(rest, At(2, part));
                Assert.Equal(motion, At(4 + peak, part) > rest);
            }
            vm.MonitorSummaryHover(true);
            Layout();
            Assert.False(star.IsEffectivelyVisible);
            Assert.False(AnimationPace.IsRunning(star));
            vm.MonitorSummaryHover(false);
            Layout();
            Assert.Equal(motion, AnimationPace.IsRunning(star));
            vm.AssistantMonitor = false;
            Layout();
            Assert.False(star.IsEffectivelyVisible);
            Assert.False(AnimationPace.IsRunning(star));
        }
        finally
        {
            window.Close();
            AnimationPace.UseRealClock();
            MonitorToastView.Animate = before;
        }
    });

    [Fact]
    public void HoveringTheTerminalStarRevealsTheSpeakerButtonWhichStaysOnTheWayAndHandsFocusBack() => UiSession.Run(() =>
    {
        // #732: the speaker button next to the star in the terminal's status line, for the pointer, the keyboard and the summary button.
        var language = Loc.Language;
        Loc.Use("sv");
        var (vm, _, sub, _) = Setup(notifications: false);
        var window = new MainWindow(vm) { Width = 1000, Height = 600 };
        try
        {
            window.Show();
            window.OpenTerminalView(sub);
            var toast = window.FindControl<MonitorToastView>("MonitorToast")!;
            var star = toast.FindControl<Panel>("SummarySparkle")!;
            var mute = toast.Mute;
            void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            Point Center(Visual v) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), window)!.Value;
            vm.ShowSampleMonitor(compact: true);
            Layout();
            var starAt = Center(star);
            var away = new Point(500, 500);

            // Read-aloud off in Settings (never turned on): the details open, without a speaker button.
            window.MouseMove(starAt);
            Layout();
            Assert.True(vm.MonitorSummaryExpanded);
            Assert.False(mute.IsEffectivelyVisible);
            window.MouseMove(away);
            Layout();
            Assert.True(star.IsEffectivelyVisible);

            vm.AssistantReadAloud = true;
            Layout();
            Assert.False(mute.IsEffectivelyVisible);
            var focused = window.FocusManager!.GetFocusedElement();
            Assert.NotNull(focused);
            window.MouseMove(starAt);
            Layout();
            Assert.True(mute.IsEffectivelyVisible);
            Assert.Equal("Tysta uppläsning", toast.FindControl<TextBlock>("MuteText")!.Text);
            Assert.Equal("Tysta uppläsning", Avalonia.Automation.AutomationProperties.GetName(mute));
            Assert.Equal(vm.SpeechMuteTip, ToolTip.GetTip(mute));
            Assert.True(toast.FindControl<Avalonia.Controls.Shapes.Path>("SpeakerOn")!.IsEffectivelyVisible);
            // The details and the flagged-tab list stay as they were (the button only joins the header).
            Assert.True(toast.Summary.IsEffectivelyVisible);
            Assert.True(toast.Refresh.IsEffectivelyVisible);

            // From the star to the button in small steps: it never disappears on the way.
            var target = Center(mute);
            for (var i = 1; i <= 10; i++)
            {
                window.MouseMove(starAt + (target - starAt) * (i / 10.0));
                Layout();
                Assert.True(mute.IsEffectivelyVisible, $"step {i}");
            }
            window.MouseDown(target, Avalonia.Input.MouseButton.Left);
            window.MouseUp(target, Avalonia.Input.MouseButton.Left);
            Layout();
            Assert.True(vm.AssistantSpeechMuted);
            Assert.True(mute.IsEffectivelyVisible);
            Assert.Equal("Slå på uppläsning", toast.FindControl<TextBlock>("MuteText")!.Text);
            Assert.True(toast.FindControl<Avalonia.Controls.Shapes.Path>("SpeakerOff")!.IsEffectivelyVisible);
            Assert.False(toast.FindControl<Avalonia.Controls.Shapes.Path>("SpeakerOn")!.IsEffectivelyVisible);
            // A pointer click gives the keyboard back (the terminal), so the next key never toggles the button again.
            Assert.Same(focused, window.FocusManager.GetFocusedElement());
            Assert.False(mute.IsFocused);

            // Leaving collapses to the star; the setting stays.
            window.MouseMove(away);
            Layout();
            Assert.False(mute.IsEffectivelyVisible);
            Assert.True(vm.AssistantSpeechMuted);

            // Touch has no hover: a tap on the star's line keeps the details open, with the button, until collapsed.
            var touch = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), Avalonia.Input.PointerType.Touch, true);
            star.RaiseEvent(new Avalonia.Input.PointerPressedEventArgs(star, touch, window, new Point(5, 5), 0,
                new Avalonia.Input.PointerPointProperties(Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PointerUpdateKind.LeftButtonPressed),
                Avalonia.Input.KeyModifiers.None));
            Layout();
            Assert.True(vm.MonitorSummaryPinned);
            Assert.True(mute.IsEffectivelyVisible);
            vm.ShowMonitorSummary = false;
            Layout();
            Assert.False(mute.IsEffectivelyVisible);

            // Keyboard: the summary button, opened with Space, puts focus on the speaker button (the terminal keeps Tab for the agent).
            var summaryButton = window.FindControl<TerminalView>("TerminalPage")!.SummaryButton;
            Assert.True(summaryButton.Focus(Avalonia.Input.NavigationMethod.Tab));
            window.KeyPress(Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Space, " ");
            window.KeyRelease(Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Space, " ");
            Layout();
            Assert.True(vm.ShowMonitorSummary);
            Assert.True(mute.IsEffectivelyVisible);
            Assert.True(mute.IsTabStop);
            Assert.True(mute.IsFocused);
            Assert.Contains(":focus-visible", mute.Classes);
            window.KeyPress(Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Space, " ");
            window.KeyRelease(Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Space, " ");
            Layout();
            Assert.False(vm.AssistantSpeechMuted);
            Assert.True(mute.IsFocused);
            Assert.Equal("Tysta uppläsning", toast.FindControl<TextBlock>("MuteText")!.Text);

            // Touch: a tap on the summary button (a click, not the keyboard) opens the details with the button and leaves focus alone.
            vm.ShowMonitorSummary = false;
            Layout();
            Assert.False(mute.IsEffectivelyVisible);
            var buttonAt = Center(summaryButton);
            window.MouseDown(buttonAt, Avalonia.Input.MouseButton.Left);
            window.MouseUp(buttonAt, Avalonia.Input.MouseButton.Left);
            Layout();
            Assert.True(vm.ShowMonitorSummary);
            Assert.True(mute.IsEffectivelyVisible);
            Assert.False(mute.IsFocused);

            // Read-aloud switched off in Settings hides it again.
            vm.AssistantReadAloud = false;
            Layout();
            Assert.False(mute.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
            Loc.Use(language);
        }
    });

    [Fact]
    public void TerminalSummarySurvivesTwoIndependentPaneReportsAndUpdatesInPlace() => UiSession.Run(() =>
    {
        var (vm, project, sub, session) = Setup(notifications: false);
        project.LaunchedAs = project.ToConfig(forLaunch: true);
        project.Session = session;
        project.Track = session.NewTrack(statusChannel: true);
        project.SetState(TabState.Running, null, activity: Activity.Working);
        var now = DateTimeOffset.UtcNow;
        vm.Clock = () => now;
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        window.Show();
        try
        {
            void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            window.OpenTerminalView(project);
            window.SetTerminalLayout(TerminalLayout.Grid2x2Id);
            Layout();
            vm.ShowSampleMonitor(compact: true);
            var first = vm.MonitorSummary;
            now = now.AddMinutes(1);
            vm.MonitorToastTick();
            foreach (var row in new[] { project, sub })
            {
                Write(session, row, Status(now.ToUnixTimeMilliseconds(), "working", "Testing " + row.Name));
                Poll(vm, session, row);
                Layout();
                var pane = Assert.Single(window.TerminalViewControl.PaneViews, p => p.Model?.Tab == row);
                var local = pane.FindControl<Grid>("StatusLine")!;
                Assert.True(local.IsEffectivelyVisible);
                Assert.Contains(local.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == row.AgentStatusText);
            }
            var toast = window.FindControl<MonitorToastView>("MonitorToast")!;
            var preview = toast.FindControl<TextBlock>("PreviewText")!;
            Assert.True(preview.IsEffectivelyVisible);
            Assert.Equal(first, preview.Text);
            Assert.False(window.FindControl<Border>("StatusNotice")!.IsEffectivelyVisible);
            vm.MonitorSummaryHover(true);
            Layout();
            Assert.True(toast.Summary.IsEffectivelyVisible);
            vm.MonitorSummaryHover(false);
            vm.ShowSampleMonitor(longText: true);
            Layout();
            Assert.NotEqual(first, vm.MonitorSummary);
            Assert.Equal(vm.MonitorSummary, toast.Summary.Text);
            Assert.False(toast.Summary.IsEffectivelyVisible);
            Assert.True(vm.HasMonitorFlagRows);
            vm.MonitorSummaryHover(true);
            Layout();
            Assert.True(toast.Summary.IsEffectivelyVisible);
            vm.CloseMonitorSummary();
            Layout();
            Assert.True(preview.IsEffectivelyVisible);
            Assert.Equal(vm.MonitorSummary, preview.Text);
            Assert.InRange(toast.Frame.Bounds.Width, 100, 680);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void TerminalSummaryOwnsTheStripUntilTheSettingIsSwitchedOff() => UiSession.Run(() =>
    {
        var (vm, _, sub, session) = Setup(notifications: false);
        var now = DateTimeOffset.UtcNow;
        vm.Clock = () => now;
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            var notice = window.FindControl<Border>("StatusNotice")!;
            var toast = window.FindControl<MonitorToastView>("MonitorToast")!;
            void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            window.OpenTerminalView(sub);
            Write(session, sub, Status(now.ToUnixTimeMilliseconds(), "working", "Running tests"));
            Poll(vm, session, sub);
            Layout();
            Assert.True(notice.IsEffectivelyVisible);
            var position = notice.TranslatePoint(default, window)!.Value.Y;
            vm.AssistantMonitor = true;
            Layout();
            Assert.False(notice.IsEffectivelyVisible);
            Assert.False(toast.IsEffectivelyVisible);
            Assert.Contains("Running tests", sub.AgentStatusText);
            vm.ShowSampleMonitor(compact: true);
            Layout();
            Assert.False(notice.IsEffectivelyVisible);
            Assert.True(toast.IsEffectivelyVisible);
            Assert.InRange(Math.Abs(toast.Frame.TranslatePoint(default, window)!.Value.Y - position), 0, 2);
            var preview = toast.FindControl<TextBlock>("PreviewText")!;
            Assert.True(preview.IsEffectivelyVisible);
            Assert.Equal(vm.MonitorSummary, preview.Text);
            Assert.InRange(toast.Frame.Bounds.Width, 100, 680);
            Assert.False(toast.Close.IsEffectivelyVisible);
            Assert.False(toast.FindControl<TextBlock>("Label")!.IsEffectivelyVisible);
            now = now.AddSeconds(35);
            vm.MonitorToastTick();
            Write(session, sub, Status(now.ToUnixTimeMilliseconds(), "working", "Packaging"));
            Poll(vm, session, sub);
            Layout();
            Assert.False(notice.IsEffectivelyVisible);
            Assert.True(preview.IsEffectivelyVisible);
            Assert.True(sub.ShowTerminalStatus);
            Assert.Contains("Packaging", sub.AgentStatusText);
            vm.ToggleMonitorSummary();
            Layout();
            Assert.True(toast.Summary.IsEffectivelyVisible);
            vm.CloseMonitorSummary();
            Layout();
            Assert.True(preview.IsEffectivelyVisible);
            Assert.False(notice.IsEffectivelyVisible);
            window.CloseTerminalView();
            Layout();
            Assert.False(toast.IsEffectivelyVisible);
            window.OpenTerminalView(sub);
            Layout();
            Assert.True(preview.IsEffectivelyVisible);
            vm.AssistantMonitorLine = false;
            Write(session, sub, Status(now.ToUnixTimeMilliseconds(), "working", "Publishing"));
            Poll(vm, session, sub);
            Layout();
            Assert.False(toast.IsEffectivelyVisible);
            Assert.True(notice.IsEffectivelyVisible);
            vm.AssistantMonitorLine = true;
            Layout();
            Assert.True(preview.IsEffectivelyVisible);
            Assert.False(notice.IsEffectivelyVisible);
            vm.AssistantMonitor = false;
            Write(session, sub, Status(now.ToUnixTimeMilliseconds(), "done", "Finished"));
            Poll(vm, session, sub);
            Layout();
            Assert.True(notice.IsEffectivelyVisible);
            Assert.False(toast.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void FreshIssueCountSurvivesTheSeenTimeoutButIsNotAppendedToTheSummary() => UiSession.Run(() =>
    {
        var (vm, _, sub, session) = Setup(notifications: false);
        var now = DateTimeOffset.UtcNow;
        vm.Clock = () => now;
        sub.SetState(TabState.Running, null, activity: Activity.Working);
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            window.OpenTerminalView(sub);
            vm.ShowSampleMonitor(compact: true);
            vm.SetMainWindowFocused(true);
            void Read() => vm.UpdateChannel(sub, session.ReadChannel(sub.TrackId!, now.ToUnixTimeMilliseconds()));
            var start = now;
            Write(session, sub, JsonSerializer.Serialize(new { v = 1, at = now.ToUnixTimeMilliseconds(),
                kind = "status", state = "working", text = "Testing", active_issues = 2 }) + "\n");
            Read();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var pane = Assert.Single(window.TerminalViewControl.PaneViews, p => p.Model?.Tab == sub);
            var picker = pane.FindControl<ComboBox>("TabSwitch")!;
            var badge = Assert.Single(picker.GetVisualDescendants().OfType<Border>(), b => b.Name == "IssueBadge");
            Assert.True(badge.IsEffectivelyVisible);
            Assert.StartsWith(Loc.FormatCount("agent.status.issues", 2), (string)ToolTip.GetTip(badge)!);
            Assert.Contains(badge.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "2");
            // #769: a real click on the count asks for the issues and leaves the tab switcher closed.
            var asked = new List<TabViewModel>();
            pane.IssuesRequested += asked.Add;
            window.MouseDown(badge.TranslatePoint(new(badge.Bounds.Width / 2, badge.Bounds.Height / 2), window)!.Value, Avalonia.Input.MouseButton.Left);
            window.MouseUp(badge.TranslatePoint(new(badge.Bounds.Width / 2, badge.Bounds.Height / 2), window)!.Value, Avalonia.Input.MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([sub], asked);
            Assert.False(picker.IsDropDownOpen);
            foreach (var list in window.OwnedWindows.OfType<IssueListWindow>().ToList()) list.Close();
            var status = pane.FindControl<Grid>("StatusLine")!;
            Assert.Contains(status.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Working: Testing");
            now += TabViewModel.StatusSeenHideAfter;
            Read();
            Assert.False(sub.ShowTerminalStatus);
            Assert.True(badge.IsEffectivelyVisible);
            Write(session, sub, Status(now.ToUnixTimeMilliseconds(), "working", "Packaging"));
            Read();
            var toast = window.FindControl<MonitorToastView>("MonitorToast")!;
            vm.MonitorSummaryHover(true);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(toast.Summary.IsEffectivelyVisible);
            Assert.DoesNotContain(toast.GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text?.Contains(Loc.FormatCount("agent.status.issues", 2)) == true);
            Assert.Contains(Loc.FormatCount("agent.status.issues", 2), sub.AgentStatusText);
            now = start + TabChannelAgent.StatusReminderAfter;
            Read();
            vm.MonitorCountdownTick();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(sub.ActiveIssues);
            Assert.False(badge.IsEffectivelyVisible);
            Assert.Contains("Packaging", sub.AgentStatusText);
            foreach (var count in new[] { 1, 0 })
            {
                sub.SetChannel(sub.Channel with { Status = new AgentStatus(AgentState.Working, "Testing", now.ToUnixTimeMilliseconds(), count) });
                Dispatcher.UIThread.RunJobs();
                Assert.True(badge.IsEffectivelyVisible);
                Assert.StartsWith(Loc.FormatCount("agent.status.issues", count), (string)ToolTip.GetTip(badge)!);
                Assert.Contains(badge.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == count.ToString());
            }
            now += TabChannelAgent.StatusReminderAfter;
            sub.SetChannel(sub.Channel);
            Assert.False(badge.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void OnlyNewStatusInTheOpenTerminalSweepsAndTheHeaderRemainsAfterExpiry() => UiSession.Run(() =>
    {
        var (vm, _, sub, session) = Setup(notifications: false);
        var now = DateTimeOffset.UtcNow;
        vm.Clock = () => now;
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            var notice = window.FindControl<Border>("StatusNotice")!;
            void Report(long at, string text)
            {
                Write(session, sub, Status(at, "working", text));
                Poll(vm, session, sub);
            }
            Report(now.ToUnixTimeMilliseconds() - 2000, "Outside");
            window.OpenTerminalView(sub);
            Assert.False(notice.IsVisible);
            Report(now.ToUnixTimeMilliseconds() - 1000, "Before the view opened");
            Assert.False(notice.IsVisible);
            Report(now.ToUnixTimeMilliseconds(), "Running tests");
            Assert.True(notice.IsVisible);
            Assert.Equal(sub.AgentStatusText, window.FindControl<ShimmerText>("StatusMessage")!.Text);
            vm.AdvanceAnswerReceipts(Environment.TickCount64 + 4000);
            Assert.False(notice.IsVisible);
            Assert.True(sub.ShowTerminalStatus);
            Poll(vm, session, sub);
            now = now.AddSeconds(1);
            Report(now.ToUnixTimeMilliseconds(), "Running tests");
            Assert.False(notice.IsVisible);
            vm.SetMainWindowFocused(true);
            now += TabViewModel.StatusSeenHideAfter;
            Poll(vm, session, sub);
            Assert.False(sub.ShowTerminalStatus);
            Write(session, sub, JsonSerializer.Serialize(new { v = 1, at = now.ToUnixTimeMilliseconds(),
                kind = "status", state = "working", text = "Running tests", active_issues = 1 }) + "\n");
            Poll(vm, session, sub);
            Assert.False(notice.IsVisible); // Updating only the badge never replays the status.
            Assert.True(sub.ShowIssueBadge);
            Report(now.ToUnixTimeMilliseconds(), "Packaging");
            Assert.True(notice.IsVisible);
            Assert.Equal("Working: Packaging", window.FindControl<ShimmerText>("StatusMessage")!.Text);
            window.CloseTerminalView();
            Assert.False(notice.IsVisible);
            window.OpenTerminalView(sub);
            Poll(vm, session, sub);
            Assert.False(notice.IsVisible);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void OnlyTheLatestFreshStatusCanFollowReceiptsAndHiddenPanesNeverReplay() => UiSession.Run(() =>
    {
        var (vm, project, sub, session) = Setup(notifications: false);
        var now = DateTimeOffset.UtcNow;
        vm.Clock = () => now;
        project.LaunchedAs = project.ToConfig(forLaunch: true);
        project.Session = session;
        project.Track = session.NewTrack(statusChannel: true);
        project.SetState(TabState.Running, null, activity: Activity.Working);
        vm.SetSampleTerminalLayout("split-h");
        var window = new MainWindow(vm) { Width = 1600, Height = 920 };
        window.Show();
        try
        {
            window.OpenTerminalView(project);
            var view = window.TerminalViewControl;
            Assert.Equal(2, view.PaneViews.Count);
            var notice = window.FindControl<Border>("StatusNotice")!;
            void Report(TabViewModel tab, string text, long offset = 0)
            {
                now = now.AddMilliseconds(10);
                Write(session, tab, Status(now.ToUnixTimeMilliseconds() + offset, "working", text));
                Poll(vm, session, tab);
            }
            void Answer(string id)
            {
                Write(session, sub, Question(Now - 1000, id, "Continue?", [], true));
                Poll(vm, session, sub);
                Assert.Equal(AnswerResult.Answered, Assert.Single(sub.GroupQuestions).Answer("yes"));
                Assert.False(notice.IsVisible);
            }
            Report(project, "Building");
            Assert.True(notice.IsVisible);
            Answer("q1");
            Report(project, "Testing");
            Report(sub, "Packaging");
            Report(project, "Late older report", -15);
            Assert.False(notice.IsVisible);
            vm.AdvanceAnswerReceipts(Environment.TickCount64 + 4000);
            Assert.True(notice.IsVisible);
            Assert.Equal(sub.Name, window.FindControl<TextBlock>("StatusSource")!.Text);
            Assert.Equal(sub.AgentStatusText, window.FindControl<ShimmerText>("StatusMessage")!.Text);
            view.ToggleMaximizedPane();
            Assert.False(notice.IsVisible);
            Report(sub, "Hidden");
            view.RestoreMaximizedPane();
            Poll(vm, session, sub);
            Assert.False(notice.IsVisible);
            Answer("q2");
            Report(sub, "Too late");
            now = now.AddSeconds(20);
            vm.AdvanceAnswerReceipts(Environment.TickCount64 + 4000);
            Assert.False(notice.IsVisible);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ThreeReceiptsFitAboveTheHeaderAndTheHintAtMinimumWidth() => UiSession.Run(() =>
    {
        var (vm, _, sub, session) = Setup(notifications: false);
        var window = new MainWindow(vm) { Width = 900, Height = 600 };
        window.Show();
        try
        {
            sub.Name = "A very long project name that needs an ellipsis";
            window.OpenTerminalView(sub);
            window.ShowSampleHint(null);
            var at = Now - 1000;
            Write(session, sub, WithReceipt("q1", at) + WithReceipt("q2", at) + WithReceipt("q3", at));
            Poll(vm, session, sub);
            foreach (var question in sub.GroupQuestions.ToArray()) Assert.Equal(AnswerResult.Answered, question.Answer("yes"));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var receipts = window.FindControl<ItemsControl>("Receipts")!;
            var messages = receipts.GetVisualDescendants().OfType<ShimmerText>().ToList();
            Assert.Equal(3, messages.Count);
            Rect Bounds(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
            var header = Bounds(window.TerminalViewControl.FindControl<Grid>("TopRow")!);
            var hint = Bounds(Assert.IsType<ShimmerText>(window.HintText));
            foreach (var message in messages)
            {
                var bounds = Bounds(message);
                Assert.Equal(Loc.Get("question.receipt.waiting.short"), message.Text);
                Assert.DoesNotContain(message.TextLayout.TextLines, l => l.HasCollapsed);
                Assert.True(bounds.Width > 100 && bounds.Left >= 0 && bounds.Right <= window.Bounds.Width);
                Assert.True(bounds.Top >= 0 && bounds.Bottom <= header.Top && bounds.Bottom <= hint.Top, $"Receipt {bounds}, header {header}, hint {hint}");
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void FreeTextIsSentOnceAndRejectedWhenEmpty()
    {
        var (vm, _, sub, session) = Setup();
        Write(session, sub, Question(Now - 1000, "name", "What should the release be called?", [], true));
        Poll(vm, session, sub);
        var q = Assert.Single(sub.GroupQuestions);
        Assert.False(q.HasOptions);
        Assert.False(q.CanSend);
        Assert.Null(q.SendFreeText());
        q.FreeText = "  Aurora  ";
        Assert.True(q.CanSend);
        Assert.Equal(AnswerResult.Answered, q.SendFreeText());
        Assert.Equal("Aurora", TabChannel.ReadAnswer(AnswerFile(session, sub, "name"))!.Text);
        Assert.Null(q.SendFreeText());
        Assert.False(sub.HasQuestionBadge);
    }

    [Fact]
    public void AnAnswerSentElsewhereFirstIsReportedAndClearsTheQuestion()
    {
        var (vm, _, sub, session) = Setup();
        Write(session, sub, Question(Now - 1000, "q1", "Go?", ["yes", "no"], false));
        Poll(vm, session, sub);
        var q = Assert.Single(sub.GroupQuestions);
        // Another BoosterAI window answered between this window's poll and the click.
        Assert.Equal(AnswerResult.Answered, session.Answer(sub.TrackId!, "q1", "no"));
        Assert.Equal(AnswerResult.AlreadyAnswered, q.Options[0].Choose());
        Assert.Equal("The question has already been answered.", q.Message);
        Assert.Equal("no", TabChannel.ReadAnswer(AnswerFile(session, sub, "q1"))!.Text);
        Assert.False(sub.HasQuestionBadge);
    }

    [Fact]
    public void AnExpiredQuestionIsRemovedAtTheNextReadingAndStaysAway()
    {
        var (vm, project, sub, session) = Setup();
        Write(session, sub, Question(Now - 60_000, "old", "Still there?", ["yes"], false, expiresAt: Now - 1000)
            + Question(Now - 1000, "q2", "Delete the cache?", ["yes", "no"], false, expiresAt: Now + 600_000));
        Poll(vm, session, sub);

        // #328: the expired question never reaches the panel or the badge; the current one is untouched.
        var open = Assert.Single(project.GroupQuestions);
        Assert.Equal("q2", open.Question.Id);
        Assert.True(open.CanAnswer);
        Assert.Equal("?", project.QuestionBadgeText);
        Assert.Equal("Atlas-api: Delete the cache?", project.QuestionBadgeTip);
        Poll(vm, session, sub);
        Assert.Same(open, Assert.Single(sub.GroupQuestions));
        Assert.False(File.Exists(AnswerFile(session, sub, "old")));
    }

    [Fact]
    public void WithdrawalClearsTheMatchingQuestionAndItsNotification()
    {
        var (vm, project, sub, session) = Setup();
        var askedAt = Now - 1000;
        Write(session, sub, Question(askedAt, "q1", "Still there?", ["yes"], false)
            + Question(askedAt, "q2", "Another question", ["yes"], false));
        Poll(vm, session, sub);
        var withdrawn = sub.TerminalQuestions[0];

        Write(session, sub, JsonSerializer.Serialize(new { v = 1, at = Now, kind = "question-cancelled", id = "q1", question_at = askedAt }) + "\n");
        Poll(vm, session, sub);
        Assert.False(withdrawn.CanAnswer);
        Assert.Equal("q2", Assert.Single(sub.TerminalQuestions).Question.Id);
        Assert.Equal("q2", Assert.Single(project.GroupQuestions).Question.Id);
        Assert.Equal(["Still there?"], _dismissedNotices);
        Poll(vm, session, sub);
        Assert.Equal(["Still there?"], _dismissedNotices);
    }

    [Fact]
    public void InPlaceRestartClearsTheQuestionAndItsNotification()
    {
        var (vm, project, sub, session) = Setup();
        var old = Question(Now - 1000, "q1", "Still there?", ["yes"], false);
        Write(session, sub, old);
        Poll(vm, session, sub);
        Assert.True(sub.HasTerminalQuestions);

        File.WriteAllText(Path.Combine(session.Directory, sub.TrackId + ".log"),
            $"{Now} cli-start events={System.Text.Encoding.UTF8.GetByteCount(old)}\n");
        Poll(vm, session, sub);

        Assert.False(project.HasQuestionBadge);
        Assert.False(sub.HasTerminalQuestions);
        Assert.Null(vm.QuestionTarget());
        Assert.Equal(["Still there?"], _dismissedNotices);
    }

    [Fact]
    public void AQuestionThatExpiresWhileShownIsRemovedAtTheNextPoll()
    {
        var (vm, project, sub, session) = Setup();
        var expires = Now + 1500;
        Write(session, sub, Question(Now - 1000, "q1", "Go on?", ["yes"], false, expiresAt: expires));
        Poll(vm, session, sub);
        var q = Assert.Single(sub.GroupQuestions);
        Assert.True(q.CanAnswer);

        while (Now < expires) Thread.Sleep(50);
        // Before the next reading it can no longer be answered, and nothing is written.
        Assert.False(q.CanAnswer);
        Assert.Null(q.Options[0].Choose());
        Assert.False(File.Exists(AnswerFile(session, sub, "q1")));

        Poll(vm, session, sub);
        Assert.False(sub.HasQuestionBadge);
        Assert.False(project.HasQuestionBadge);
        Assert.Null(vm.QuestionTarget());
        Assert.Equal(["Go on?"], _dismissedNotices);
    }

    [Fact]
    public void QuestionsOfAClosedTabAreRemovedAtOnceAndStayAway()
    {
        var (vm, project, sub, session) = Setup();
        Write(session, sub, Question(Now - 2000, "q1", "Which branch?", ["main"], false)
            + Question(Now - 1000, "q2", "Delete the cache?", ["yes", "no"], false, expiresAt: Now + 600_000));
        Poll(vm, session, sub);
        Assert.Equal("?2", project.QuestionBadgeText);
        Assert.Equal("2 questions waiting for an answer", project.QuestionBadgeTip);
        var open = sub.GroupQuestions.Single(q => q.Question.Id == "q2");

        // #328: the state change removes them; no Remove click is needed.
        sub.SetState(TabState.Closed, null);
        Assert.False(sub.HasQuestionBadge);
        Assert.False(project.HasQuestionBadge);
        Assert.Empty(project.GroupQuestions);
        Assert.False(open.CanAnswer);
        Assert.Null(open.Options[0].Choose());
        Assert.False(File.Exists(AnswerFile(session, sub, "q2")));
        Assert.Null(vm.QuestionTarget());

        // A later reading of the same track does not bring them back.
        Poll(vm, session, sub);
        Assert.False(sub.HasQuestionBadge);
    }

    [Fact]
    public void ARestartedTabStartsWithoutTheOldQuestions()
    {
        var (vm, _, sub, session) = Setup();
        Write(session, sub, Question(Now - 1000, "q1", "Go?", ["yes"], false));
        Poll(vm, session, sub);
        Assert.True(sub.HasQuestionBadge);
        sub.Track = session.NewTrack(statusChannel: true);
        Assert.False(sub.HasQuestionBadge);
    }

    [Fact]
    public void NothingIsShownWhileTheSettingIsOff()
    {
        var (vm, project, sub, session) = Setup();
        Write(session, sub, Status(Now - 2000, "done", "Finished") + Question(Now - 1000, "q1", "Go?", ["yes"], false));
        Poll(vm, session, sub);
        Assert.True(sub.HasAgentStatus);
        Assert.True(project.HasQuestionBadge);
        vm.TabStatusChannel = false;
        Assert.False(sub.HasAgentStatus);
        Assert.False(sub.HasQuestionBadge);
        Assert.False(project.HasQuestionBadge);
        Assert.Empty(project.GroupQuestions);
        Assert.Null(vm.QuestionTarget());
        vm.TabStatusChannel = true;
        Assert.True(project.HasQuestionBadge);

        var (offVm, offProject, offSub, offSession) = Setup(channel: false);
        _notified.Clear();
        Write(offSession, offSub, Status(Now - 2000, "done", "Finished") + Question(Now - 1000, "q1", "Go?", ["yes"], false));
        Poll(offVm, offSession, offSub);
        Assert.False(offSub.HasAgentStatus);
        Assert.False(offProject.HasQuestionBadge);
        Assert.Empty(_notified);
    }

    [Fact]
    public void NewQuestionsAndDoneOrBlockedNotifyOnceAndOpenTheQuestion()
    {
        var (vm, _, sub, session) = Setup();
        vm.SetMainWindowFocused(true);
        Write(session, sub, Status(Now - 3000, "working", "Building"));
        Poll(vm, session, sub);
        Assert.Empty(_notified);
        vm.SetMainWindowFocused(false);

        Write(session, sub, Question(Now - 2000, "q1", "Which branch?", ["main"], true));
        Poll(vm, session, sub);
        Poll(vm, session, sub);
        Assert.Equal([("Atlas-api has a question", "Which branch?", true)], _notified);

        Write(session, sub, Status(Now - 1000, "blocked", "Waiting for the answer"));
        Poll(vm, session, sub);
        Poll(vm, session, sub);
        Assert.Equal(("Atlas-api is blocked", "Waiting for the answer", true), _notified[^1]);
        Assert.Equal(2, _notified.Count);

        Assert.Equal(AnswerResult.Answered, sub.GroupQuestions[0].Options[0].Choose());
        Write(session, sub, Status(Now, "done", ""));
        Poll(vm, session, sub);
        Assert.Equal(("Atlas-api is done", "Done", true), _notified[^1]);
        Assert.Same(sub, vm.DoneClickTarget());
        Assert.Equal(3, _notified.Count);
    }

    [Fact]
    public void NotificationsFollowTheSettingAndSkipEventsFromBeforeStart()
    {
        var (vm, _, sub, session) = Setup(notifications: false);
        Write(session, sub, Question(Now - 1000, "q1", "Go?", ["yes"], false));
        Poll(vm, session, sub);
        Assert.Empty(_notified);
        Assert.True(sub.HasQuestionBadge);
        Assert.Same(sub, vm.QuestionTarget());

        var (later, _, laterSub, laterSession) = Setup();
        later.ChannelNotifyAfter = Now;
        Write(laterSession, laterSub, Status(Now - 5000, "done", "Old") + Question(Now - 5000, "q1", "Old?", ["yes"], false));
        Poll(later, laterSession, laterSub);
        Assert.Empty(_notified);
        Assert.True(laterSub.HasQuestionBadge);
    }

    [Fact]
    public void ChangedStatusTextNotifiesOnceWhileUnfocusedAndNotOnRepoll()
    {
        var (vm, _, sub, session) = Setup();
        Write(session, sub, Status(Now - 1000, "working", "Step 1"));
        Poll(vm, session, sub);
        Poll(vm, session, sub);
        Assert.Single(_notified);
        Assert.Equal(("Atlas-api has a new status", "Step 1", false), _notified[0]);
    }

    [Fact]
    public void StatusTextFromBeforeStartNeverNotifies()
    {
        var (vm, _, sub, session) = Setup();
        vm.ChannelNotifyAfter = Now;
        Write(session, sub, Status(Now - 5000, "working", "Old"));
        Poll(vm, session, sub);
        Assert.Empty(_notified);
    }

    [Fact]
    public void StatusTextChangedWhileFocusedNeverNotifiesAfterwards()
    {
        var (vm, _, sub, session) = Setup();
        var clock = DateTimeOffset.UtcNow;
        vm.Clock = () => clock;
        vm.SetMainWindowFocused(true);
        Write(session, sub, Status(Now - 1000, "working", "Seen"));
        Poll(vm, session, sub);
        vm.SetMainWindowFocused(false);
        clock = clock.AddMinutes(5);
        Poll(vm, session, sub);
        Assert.Empty(_notified);
    }

    [Fact]
    public void StatusTextIsThrottledToOneNotificationAMinuteWithTheLatestText()
    {
        var (vm, _, sub, session) = Setup();
        var clock = DateTimeOffset.UtcNow;
        vm.Clock = () => clock;
        Write(session, sub, Status(Now - 3000, "working", "A"));
        Poll(vm, session, sub);
        clock = clock.AddSeconds(20);
        Write(session, sub, Status(Now - 2000, "working", "B"));
        Poll(vm, session, sub);
        clock = clock.AddSeconds(20);
        Write(session, sub, Status(Now - 1000, "working", "C"));
        Poll(vm, session, sub);
        Assert.Equal(["A"], _notified.Select(n => n.Body));
        clock = clock.AddSeconds(25);
        Poll(vm, session, sub);
        Assert.Equal(["A", "C"], _notified.Select(n => n.Body));
        Poll(vm, session, sub);
        Assert.Equal(2, _notified.Count);
    }

    [Fact]
    public void DoneIsImmediateAndNotDoubledByTheStatusTextNotification()
    {
        var (vm, _, sub, session) = Setup();
        var clock = DateTimeOffset.UtcNow;
        vm.Clock = () => clock;
        Write(session, sub, Status(Now - 3000, "working", "A"));
        Poll(vm, session, sub);
        clock = clock.AddSeconds(5);
        Write(session, sub, Status(Now - 1000, "done", "All done"));
        Poll(vm, session, sub);
        Poll(vm, session, sub);
        clock = clock.AddMinutes(5);
        Poll(vm, session, sub);
        Assert.Equal(["A", "All done"], _notified.Select(n => n.Body));
        Assert.Equal("Atlas-api is done", _notified[1].Title);
    }

    [Fact]
    public void ExpiresAtIsOptionalAndMustFollowTheQuestion()
    {
        var parsed = TabChannel.Parse(
            Question(1000, "a", "A?", ["x"], false, expiresAt: 5000)
            + Question(1000, "b", "B?", ["x"], false, expiresAt: 500)
            + Question(1000, "c", "C?", ["x"], false), null);
        Assert.Equal([5000L, null, null], parsed.Open.Select(q => q.ExpiresAt));
    }

    [Fact]
    public void AQuestionNotificationClickOpensTheQuestion()
    {
        Assert.Contains($"launch=\"{Notifier.QuestionUri}\"", Notifier.ToastScript("T", "B", openQuestion: true));
        Assert.Contains($"launch=\"{Notifier.ShowUri}\"", Notifier.ToastScript("T", "B"));
    }

    [Fact]
    public void SeenStatusHidesAfterAMinuteAndNewTextShowsAgain()
    {
        var (vm, _, sub, session) = Setup();
        var clock = DateTimeOffset.UtcNow;
        vm.Clock = () => clock;
        vm.SetMainWindowFocused(true);
        Write(session, sub, Status(Now - 1000, "done", "Finished"));
        Poll(vm, session, sub);
        Assert.True(sub.ShowAgentStatus);
        clock = clock.AddSeconds(59);
        Poll(vm, session, sub);
        Assert.True(sub.ShowAgentStatus);
        clock = clock.AddSeconds(2);
        Poll(vm, session, sub);
        Assert.False(sub.ShowAgentStatus);
        // The same text re-read (even with a new time) stays hidden.
        Write(session, sub, Status(Now, "done", "Finished"));
        Poll(vm, session, sub);
        Assert.False(sub.ShowAgentStatus);
        // New text shows at once and restarts the minute.
        Write(session, sub, Status(Now + 1, "working", "Next step"));
        Poll(vm, session, sub);
        Assert.True(sub.ShowAgentStatus);
        clock = clock.AddSeconds(59);
        Poll(vm, session, sub);
        Assert.True(sub.ShowAgentStatus);
        clock = clock.AddSeconds(2);
        Poll(vm, session, sub);
        Assert.False(sub.ShowAgentStatus);
    }

    [Fact]
    public void StatusThatArrivedUnfocusedCountsFromFocus()
    {
        var (vm, _, sub, session) = Setup();
        var clock = DateTimeOffset.UtcNow;
        vm.Clock = () => clock;
        vm.SetMainWindowFocused(false);
        Write(session, sub, Status(Now - 1000, "working", "Unseen"));
        Poll(vm, session, sub);
        clock = clock.AddMinutes(10);
        Poll(vm, session, sub);
        Assert.True(sub.ShowAgentStatus);
        vm.SetMainWindowFocused(true);
        Assert.True(sub.ShowAgentStatus);
        clock = clock.AddSeconds(59);
        Poll(vm, session, sub);
        Assert.True(sub.ShowAgentStatus);
        clock = clock.AddSeconds(2);
        vm.SetMainWindowFocused(true);
        Assert.False(sub.ShowAgentStatus);
    }

    [Fact]
    public void BlockedStatusAndOpenQuestionNeverHide()
    {
        var (vm, _, sub, session) = Setup();
        var clock = DateTimeOffset.UtcNow;
        vm.Clock = () => clock;
        vm.SetMainWindowFocused(true);
        Write(session, sub, Status(Now - 1000, "blocked", "Need input"));
        Poll(vm, session, sub);
        clock = clock.AddMinutes(10);
        Poll(vm, session, sub);
        Assert.True(sub.ShowAgentStatus);

        Write(session, sub, Status(Now, "done", "Done now"));
        Poll(vm, session, sub);
        clock = clock.AddSeconds(61);
        Poll(vm, session, sub);
        Assert.False(sub.ShowAgentStatus);
        Write(session, sub, Question(Now + 1, "q1", "Which one?", ["a", "b"], false));
        Poll(vm, session, sub);
        clock = clock.AddMinutes(10);
        Poll(vm, session, sub);
        Assert.True(sub.ShowAgentStatus);
    }

    [Theory]
    // #288: the reminder threshold makes any status old; a disagreement with the tab counts after the grace period.
    [InlineData(AgentState.Working, Activity.Working, 179, StatusStaleness.Current)]
    [InlineData(AgentState.Working, Activity.Working, 180, StatusStaleness.Old)]
    [InlineData(AgentState.Done, Activity.Idle, 600, StatusStaleness.Old)]
    [InlineData(AgentState.Working, Activity.Idle, 10, StatusStaleness.Current)]
    [InlineData(AgentState.Working, Activity.Idle, 30, StatusStaleness.NotWorking)]
    [InlineData(AgentState.Working, Activity.Watching, 30, StatusStaleness.NotWorking)]
    [InlineData(AgentState.Working, Activity.Busy, 30, StatusStaleness.Current)]
    [InlineData(AgentState.Working, Activity.Unknown, 30, StatusStaleness.Current)]
    [InlineData(AgentState.Done, Activity.Busy, 30, StatusStaleness.WorkingAgain)]
    [InlineData(AgentState.Idle, Activity.Busy, 30, StatusStaleness.WorkingAgain)]
    [InlineData(AgentState.Done, Activity.Working, 30, StatusStaleness.Current)]
    [InlineData(AgentState.Done, Activity.Busy, 10, StatusStaleness.Current)]
    [InlineData(AgentState.Blocked, Activity.Busy, 3600, StatusStaleness.Current)]
    public void StalenessFollowsTheThresholdAndTheTabsActivity(AgentState state, Activity activity, int ageSeconds, StatusStaleness expected)
    {
        var now = DateTimeOffset.UtcNow;
        var status = new AgentStatus(state, "x", now.AddSeconds(-ageSeconds).ToUnixTimeMilliseconds());
        Assert.Equal(expected, TabViewModel.Staleness(status, activity, openQuestion: false, now));
        Assert.Equal(StatusStaleness.Current, TabViewModel.Staleness(status, activity, openQuestion: true, now));
        Assert.Equal(TimeSpan.FromMinutes(3), TabChannelAgent.StatusReminderAfter);
    }

    [Fact]
    public void AStaleStatusIsDimmedWithItsAgeAndACurrentOneIsNot()
    {
        var (vm, _, sub, session) = Setup();
        var clock = DateTimeOffset.UtcNow;
        vm.Clock = () => clock;
        var at = clock.AddSeconds(-5).ToUnixTimeMilliseconds();
        sub.SetState(TabState.Running, null, activity: Activity.Busy);
        Write(session, sub, Status(at, "working", "Running the tests"));
        Poll(vm, session, sub);
        Assert.False(sub.AgentStatusStale);
        Assert.Equal("", sub.AgentStatusAge);
        Assert.Equal("Atlas-api: the agent reports Working: Running the tests", sub.AgentStatusName);
        Assert.DoesNotContain("Stale", sub.AgentStatusTip);

        // Still working, but silent for 12 minutes: old, with its age beside the unchanged line.
        var raised = new List<string?>();
        sub.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        clock = clock.AddMinutes(12);
        Poll(vm, session, sub);
        Assert.True(sub.AgentStatusStale);
        Assert.Equal("Working: Running the tests", sub.AgentStatusText);
        Assert.Equal("12m ago", sub.AgentStatusAge);
        Assert.Contains(nameof(TabViewModel.AgentStatusAge), raised);
        Assert.Contains("Stale: no new status from the agent for more than 3 min.", sub.AgentStatusTip);
        Assert.Equal("Atlas-api: stale status from the agent, Working: Running the tests, 12m ago", sub.AgentStatusName);
        // The same reading a poll later raises nothing new; a minute later the age moves on.
        raised.Clear();
        Poll(vm, session, sub);
        Assert.DoesNotContain(nameof(TabViewModel.AgentStatusAge), raised);
        clock = clock.AddMinutes(1);
        Poll(vm, session, sub);
        Assert.Equal("13m ago", sub.AgentStatusAge);

        // A new status is current again.
        Write(session, sub, Status(clock.AddSeconds(-1).ToUnixTimeMilliseconds(), "working", "Building"));
        Poll(vm, session, sub);
        Assert.False(sub.AgentStatusStale);
        Assert.Equal("", sub.AgentStatusAge);

        // Working while the tab has gone idle is stale after the grace period, even though it is recent.
        sub.SetState(TabState.Running, null, activity: Activity.Idle);
        clock = clock.AddSeconds(30);
        Poll(vm, session, sub);
        Assert.True(sub.AgentStatusStale);
        Assert.Contains("Stale: the tab is no longer working.", sub.AgentStatusTip);
        Assert.Equal("just now", sub.AgentStatusAge);
    }

    [Fact]
    public void BlockedAndOpenQuestionsNeverTurnStale()
    {
        var (vm, _, sub, session) = Setup();
        var clock = DateTimeOffset.UtcNow;
        vm.Clock = () => clock;
        Write(session, sub, Status(clock.AddMinutes(-30).ToUnixTimeMilliseconds(), "blocked", "Need the branch"));
        Poll(vm, session, sub);
        Assert.True(sub.AgentBlocked);
        Assert.False(sub.AgentStatusStale);
        Write(session, sub, Status(clock.AddMinutes(-20).ToUnixTimeMilliseconds(), "working", "Waiting")
            + Question(clock.AddMinutes(-20).ToUnixTimeMilliseconds(), "q1", "Which branch?", ["main"], false));
        Poll(vm, session, sub);
        Assert.True(sub.AgentWorking);
        Assert.False(sub.AgentStatusStale);
        Assert.True(sub.ShowAgentStatus);
    }
}
