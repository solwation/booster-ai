using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The agent's channel status and open questions in the embedded terminal view (#386): shown under the terminal, answered in place
/// through the same answer file as the question panel, following a tab switch, stale ones hidden, and the keyboard staying with
/// the terminal until a question is clicked and going back after the answer.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewMessagesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview-msg").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _hider = TerminalHider.Supported;

    public TerminalViewMessagesTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TerminalHider.Supported = _hider;
        TestFolder.Delete(_root);
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string Status(long at, string state, string text) =>
        JsonSerializer.Serialize(new { v = 1, at, kind = "status", state, text }) + "\n";

    private static string Question(long at, string id, string text, string[] options, bool free, long? expiresAt = null) =>
        expiresAt is { } exp
            ? JsonSerializer.Serialize(new { v = 1, at, kind = "question", id, text, options, free, expires_at = exp }) + "\n"
            : JsonSerializer.Serialize(new { v = 1, at, kind = "question", id, text, options, free }) + "\n";

    private static void Write(TabSession session, TabViewModel row, string events) =>
        File.AppendAllText(Path.Combine(session.Directory, TabChannel.EventsFile(row.TrackId!)), events);

    private static void Poll(MainViewModel vm, TabSession session, TabViewModel row) => vm.UpdateChannel(row, session.ReadChannel(row.TrackId!));

    private static string AnswerFile(TabSession session, TabViewModel row, string id) =>
        Path.Combine(session.Directory, TabChannel.AnswersDirectory(row.TrackId!), id);

    private static Point Center(Visual v, TopLevel window) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), window)!.Value;

    private static void Click(TopLevel window, Visual v)
    {
        var at = Center(v, window);
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Settle(MainWindow window)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>What the view shows: the header status line's text (null when hidden), the clickable question indicator text (null when hidden), and open questions when the flyout is open.</summary>
    private static (string? Status, string? Indicator, List<string> Questions) Shown(MainWindow window)
    {
        Settle(window);
        var view = window.TerminalViewControl;
        var line = view.PaneViews[0].FindControl<Grid>("StatusLine")!;
        var status = line.IsEffectivelyVisible
            ? line.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("agent-status-text")).Text : null;
        var qBtn = view.PaneViews[0].FindControl<Button>("QuestionButton")!;
        var indicator = qBtn.IsEffectivelyVisible
            ? view.PaneViews[0].FindControl<TextBlock>("QuestionButtonText")!.Text : null;
        var panel = view.PaneViews[0].FindControl<QuestionPanelView>("Questions")!;
        var questions = qBtn.Flyout?.IsOpen == true && panel.IsEffectivelyVisible
            ? panel.GetVisualDescendants().OfType<SelectableTextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList() : [];
        return (status, indicator, questions);
    }

    private static void OpenQuestionFlyout(MainWindow window)
    {
        Settle(window);
        window.TerminalViewControl.OpenQuestion();
        Settle(window);
    }

    /// <summary>The keyboard is on the terminal (the canvas, or the view itself for a tab without a mirror), not in the messages.</summary>
    private static bool KeyboardOnTerminal(MainWindow window)
    {
        var focused = window.FocusManager?.GetFocusedElement();
        var view = window.TerminalViewControl;
        return ReferenceEquals(focused, view) || ReferenceEquals(focused, view.FocusedPaneView) || ReferenceEquals(focused, view.TerminalCanvas);
    }

    /// <summary>Atlas and Boreal run with a status channel in a real session folder; Cirrus never started.</summary>
    private T Run<T>(Func<MainWindow, MainViewModel, TabSession, T> work) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        TerminalHider.Supported = false;
        var vm = new MainViewModel(new AppConfig
        {
            TabStatusChannel = true, Notifications = false,
            Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true },
                new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
                new() { Name = "Cirrus", Directory = "/srv/cirrus", Llm = "claude", Enabled = true }],
        });
        vm.ShowNotification = (_, _, _) => { };
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        foreach (var tab in vm.Tabs.Take(2))
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.Session = session;
            tab.Track = session.NewTrack(statusChannel: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
        }
        var window = new MainWindow(vm);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try { return work(window, vm, session); }
        finally { window.Close(); }
    });

    [Fact]
    public void StatusAndQuestionShowLiveAndFollowTheTabSwitch()
    {
        var (empty, atlas, atlasOpen, boreal, back, keyboard) = Run((window, vm, session) =>
        {
            var (a, b) = (vm.Tabs[0], vm.Tabs[1]);
            window.OpenTerminalView(a);
            var empty = Shown(window);
            // A new reading while the view shows: it appears at once.
            Write(session, a, Status(Now - 2000, "blocked", "Need the branch\nfor the fix") + Question(Now - 1000, "q1", "Which branch?", ["main", "dev"], true));
            Write(session, b, Status(Now - 1000, "working", "Running the tests"));
            Poll(vm, session, a);
            Poll(vm, session, b);
            var atlas = Shown(window);
            var keyboard = KeyboardOnTerminal(window);
            OpenQuestionFlyout(window);
            var atlasOpen = Shown(window);
            window.StepTerminalView(1);
            var boreal = Shown(window);
            window.StepTerminalView(-1);
            return (empty, atlas, atlasOpen, boreal, Shown(window), keyboard);
        });
        Assert.Null(empty.Status);
        Assert.Null(empty.Indicator);
        Assert.Empty(empty.Questions);
        Assert.Equal("Blockerad: Need the branch for the fix", atlas.Status);
        Assert.Equal("Det finns en fråga", atlas.Indicator);
        Assert.Empty(atlas.Questions); // collapsed until clicked (#417)
        Assert.Equal(["Which branch?"], atlasOpen.Questions);
        // Showing the indicator takes nothing from the terminal.
        Assert.True(keyboard);
        Assert.Equal("Arbetar: Running the tests", boreal.Status);
        Assert.Null(boreal.Indicator);
        Assert.Empty(boreal.Questions);
        Assert.Equal(atlas.Status, back.Status);
        Assert.Equal("Det finns en fråga", back.Indicator);
    }

    [Fact]
    public void TheTabShortcutCyclesThroughTheMainPageAndTheTabsWithATerminal()
    {
        // #387: main page, Atlas, Boreal (Cirrus never started), round; Ctrl+PgUp/PgDn walk the same cycle.
        var (seen, idle) = Run((window, vm, _) =>
        {
            Settle(window);
            var seen = new List<string>();
            void Press(Key key, RawInputModifiers mods, PhysicalKey physical)
            {
                window.KeyPress(key, mods, physical, null);
                Settle(window);
                seen.Add(window.TerminalViewTab?.Name ?? (window.MainPage.IsVisible ? "main" : "?"));
            }
            Press(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab);
            Press(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab);
            Press(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab);
            Press(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Tab);
            Press(Key.PageUp, RawInputModifiers.Control, PhysicalKey.PageUp);
            Press(Key.PageUp, RawInputModifiers.Control, PhysicalKey.PageUp);
            Press(Key.PageDown, RawInputModifiers.Control, PhysicalKey.PageDown);
            Press(Key.PageDown, RawInputModifiers.Control, PhysicalKey.PageDown);
            Press(Key.PageDown, RawInputModifiers.Control, PhysicalKey.PageDown);
            // Without a tab with a terminal the main page stays.
            foreach (var tab in vm.Tabs.Take(2)) tab.SetState(TabState.Closed, null);
            Settle(window);
            var idle = new List<string>();
            window.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab, null);
            Settle(window);
            idle.Add(window.TerminalViewTab?.Name ?? (window.MainPage.IsVisible ? "main" : "?"));
            window.KeyPress(Key.PageUp, RawInputModifiers.Control, PhysicalKey.PageUp, null);
            Settle(window);
            idle.Add(window.TerminalViewTab?.Name ?? (window.MainPage.IsVisible ? "main" : "?"));
            return (seen, idle);
        });
        Assert.Equal(["Atlas", "Boreal", "main", "Boreal", "Atlas", "main", "Atlas", "Boreal", "main"], seen);
        Assert.Equal(["main", "main"], idle);
    }

    [Fact]
    public void AnOptionWritesTheAnswerFileAndTheKeyboardGoesBackToTheTerminal()
    {
        var (before, answer, after, keyboard) = Run((window, vm, session) =>
        {
            var a = vm.Tabs[0];
            Write(session, a, Question(Now - 1000, "q1", "Which branch?", ["main", "dev"], false));
            Poll(vm, session, a);
            window.OpenTerminalView(a);
            OpenQuestionFlyout(window);
            var before = Shown(window);
            var dev = window.TerminalViewControl.PaneViews[0].FindControl<QuestionPanelView>("Questions")!.GetVisualDescendants().OfType<Button>()
                .Single(btn => btn.Classes.Contains("question-option") && btn.Content as string == "dev");
            dev.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var after = Shown(window);
            var file = AnswerFile(session, a, "q1");
            return (before, File.Exists(file) ? TabChannel.ParseAnswer(File.ReadAllText(file))?.Text : null, after, KeyboardOnTerminal(window));
        });
        Assert.Equal(["Which branch?"], before.Questions);
        Assert.Equal("dev", answer);
        Assert.Null(after.Indicator);
        Assert.Empty(after.Questions);
        Assert.True(keyboard);
    }

    [Fact]
    public void FreeTextIsTypedAfterOpeningQuestionFlyoutAndEnterSendsItAndGivesTheKeyboardBack()
    {
        var (onTerminalFirst, inQuestion, answer, keyboard) = Run((window, vm, session) =>
        {
            var a = vm.Tabs[0];
            Write(session, a, Question(Now - 1000, "q1", "Which branch?", [], true));
            Poll(vm, session, a);
            window.OpenTerminalView(a);
            Settle(window);
            var first = KeyboardOnTerminal(window);
            OpenQuestionFlyout(window);
            var box = window.TerminalViewControl.PaneViews[0].FindControl<QuestionPanelView>("Questions")!.GetVisualDescendants().OfType<TextBox>().Single();
            box.Focus();
            Settle(window);
            var inQuestion = ReferenceEquals(window.FocusManager?.GetFocusedElement(), box);
            box.Text = "release/2.4";
            var send = window.TerminalViewControl.PaneViews[0].FindControl<QuestionPanelView>("Questions")!.GetVisualDescendants().OfType<Button>()
                .Single(btn => btn.Classes.Contains("primary"));
            send.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            var file = AnswerFile(session, a, "q1");
            return (first, inQuestion, File.Exists(file) ? TabChannel.ParseAnswer(File.ReadAllText(file))?.Text : null, KeyboardOnTerminal(window));
        });
        Assert.True(onTerminalFirst);
        Assert.True(inQuestion);
        Assert.Equal("release/2.4", answer);
        Assert.True(keyboard);
    }

    [Fact]
    public void EscInTheQuestionGivesTheKeyboardBackWithoutAnswering()
    {
        var (keyboard, flyoutClosed, indicatorStillVisible) = Run((window, vm, session) =>
        {
            var a = vm.Tabs[0];
            Write(session, a, Question(Now - 1000, "q1", "Which branch?", [], true));
            Poll(vm, session, a);
            window.OpenTerminalView(a);
            Settle(window);
            OpenQuestionFlyout(window);
            var box = window.TerminalViewControl.PaneViews[0].FindControl<QuestionPanelView>("Questions")!.GetVisualDescendants().OfType<TextBox>().Single();
            box.Focus();
            Settle(window);
            box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, KeyModifiers = KeyModifiers.None });
            Settle(window);
            var qBtn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("QuestionButton")!;
            return (KeyboardOnTerminal(window), qBtn.Flyout?.IsOpen != true, qBtn.IsEffectivelyVisible);
        });
        Assert.True(keyboard);
        Assert.True(flyoutClosed);
        Assert.True(indicatorStillVisible);
    }

    [Fact]
    public void StaleStatusAndExpiredQuestionsAreHidden()
    {
        var (oldStatus, mismatch, live, gone) = Run((window, vm, session) =>
        {
            var (a, b) = (vm.Tabs[0], vm.Tabs[1]);
            // Older than the reminder threshold (#288): stale, so not shown.
            Write(session, a, Status(Now - (long)TabChannelAgent.StatusReminderAfter.TotalMilliseconds - 60_000, "done", "Finished"));
            // Working while the tab is idle, past the grace period: stale too.
            Write(session, b, Status(Now - (long)TabViewModel.StatusMismatchGrace.TotalMilliseconds - 5_000, "working", "Building"));
            Poll(vm, session, a);
            Poll(vm, session, b);
            window.OpenTerminalView(a);
            var oldStatus = Shown(window).Status;
            window.OpenTerminalView(b);
            var mismatch = Shown(window).Status;
            // An expired question (#328) never shows; one that expires while shown goes at the next reading.
            Write(session, a, Question(Now - 5000, "q0", "Too late?", ["Ja"], false, expiresAt: Now - 1000)
                + Question(Now - 1000, "q1", "Still waiting?", ["Ja"], false, expiresAt: Now + 400));
            Poll(vm, session, a);
            window.OpenTerminalView(a);
            OpenQuestionFlyout(window);
            var shown = Shown(window).Questions;
            Thread.Sleep(600);
            Poll(vm, session, a);
            return (oldStatus, mismatch, shown, Shown(window).Questions);
        });
        Assert.Null(oldStatus);
        Assert.Null(mismatch);
        Assert.Equal(["Still waiting?"], live);
        Assert.Empty(gone);
    }

    [Fact]
    public void ANotificationClickShowsTheAskingTabWithTheKeyboardInItsQuestion()
    {
        var (switched, inQuestion, same, stillInQuestion) = Run((window, vm, session) =>
        {
            var (a, b) = (vm.Tabs[0], vm.Tabs[1]);
            Write(session, a, Question(Now - 1000, "q1", "Which branch?", ["main", "dev"], true));
            Poll(vm, session, a);
            bool KeyboardInQuestion()
            {
                var qBtn = window.TerminalViewControl.PaneViews[0].FindControl<Button>("QuestionButton")!;
                var panel = window.TerminalViewControl.PaneViews[0].FindControl<QuestionPanelView>("Questions")!;
                var top = TopLevel.GetTopLevel(panel);
                return qBtn.Flyout?.IsOpen == true
                    && top?.FocusManager?.GetFocusedElement() is Visual v
                    && panel.IsVisualAncestorOf(v);
            }
            // The view shows another tab: the click switches to the asking one.
            window.OpenTerminalView(b);
            Settle(window);
            window.OpenLatestQuestion();
            Settle(window);
            var switched = window.TerminalViewTab?.Name;
            var inQuestion = KeyboardInQuestion();
            // Already on it, with the keyboard back on the terminal: the click puts it in the question again.
            window.TerminalViewControl.FocusTerminal();
            Settle(window);
            window.OpenLatestQuestion();
            Settle(window);
            return (switched, inQuestion, window.TerminalViewTab?.Name, KeyboardInQuestion());
        });
        Assert.Equal("Atlas", switched);
        Assert.True(inQuestion);
        Assert.Equal("Atlas", same);
        Assert.True(stillInQuestion);
    }

    [Fact]
    public void MultiPaneShowsCompactQuestionIndicatorInHeaderAndOpensFlyout()
    {
        var (p0Indicator, p1Indicator, p0FlyoutQuestions) = Run((window, vm, session) =>
        {
            window.Width = 1600;
            window.Height = 960;
            var (a, b) = (vm.Tabs[0], vm.Tabs[1]);
            Write(session, a, Question(Now - 1000, "q1", "Deploy now?", ["Yes", "No"], false));
            Poll(vm, session, a);
            window.OpenTerminalView(a);
            window.SetTerminalLayout("split-h");
            Settle(window);
            var p0 = window.TerminalViewControl.PaneViews[0];
            var p1 = window.TerminalViewControl.PaneViews[1];
            var q0Btn = p0.FindControl<Button>("QuestionButton")!;
            var q1Btn = p1.FindControl<Button>("QuestionButton")!;
            var ind0 = q0Btn.IsEffectivelyVisible ? p0.FindControl<TextBlock>("QuestionButtonText")!.Text : null;
            var ind1 = q1Btn.IsEffectivelyVisible ? p1.FindControl<TextBlock>("QuestionButtonText")!.Text : null;
            p0.FocusQuestion();
            Settle(window);
            var panel = p0.FindControl<QuestionPanelView>("Questions")!;
            var texts = q0Btn.Flyout?.IsOpen == true
                ? panel.GetVisualDescendants().OfType<SelectableTextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList()
                : [];
            return (ind0, ind1, texts);
        });
        Assert.Equal("Det finns en fråga", p0Indicator);
        Assert.Null(p1Indicator);
        Assert.Equal(["Deploy now?"], p0FlyoutQuestions);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void HeaderQuestionFlyoutAnswersTheCurrentTabWithoutInheritedContext(bool multi, bool trimmed)
    {
        Run((window, vm, session) =>
        {
            // #450 (reopened): published builds are trimmed (TrimMode=full), so a reflection binding cannot resolve a property
            // that no code reads directly. Without the reflection accessors the header flyout opened empty in v0.90.0; compiled
            // bindings and direct assignment keep working, as they do in the trimmed release.
            var reflection = trimmed ? WithoutReflectionBindings() : null;
            try
            {
                return HeaderQuestionFlyout(window, vm, session, multi);
            }
            finally
            {
                reflection?.Invoke();
            }
        });
    }

    /// <summary>Removes the reflection bindings' property accessors (what trimming takes away); returns the restore action.</summary>
    private static Action WithoutReflectionBindings()
    {
#pragma warning disable CS0618 // BindingPlugins is the reflection bindings' only extension point.
        var accessors = Avalonia.Data.Core.Plugins.BindingPlugins.PropertyAccessors;
#pragma warning restore CS0618
        var saved = accessors.ToList();
        accessors.Clear();
        return () =>
        {
            accessors.Clear();
            foreach (var a in saved) accessors.Add(a);
        };
    }

    private static bool HeaderQuestionFlyout(MainWindow window, MainViewModel vm, TabSession session, bool multi)
    {
        {
            window.Width = 1600;
            window.Height = 960;
            var (atlas, boreal) = (vm.Tabs[0], vm.Tabs[1]);
            var at = Now - 2000;
            Write(session, atlas, Question(at, "initial", "Deploy Atlas?", ["Deploy", "Wait"], false));
            Write(session, boreal, Status(at, "blocked", "Waiting for a branch")
                + Question(at + 1, "shared-id", "Which Boreal branch?", ["main", "dev"], false));
            Poll(vm, session, atlas);
            Poll(vm, session, boreal);
            window.OpenTerminalView(atlas);
            if (multi) window.SetTerminalLayout(TerminalLayout.SplitHId);
            Settle(window);

            var pane = window.TerminalViewControl.PaneViews[0];
            var opener = pane.FindControl<Button>("QuestionButton")!;
            var panel = pane.FindControl<QuestionPanelView>("Questions")!;
            // Headless uses an overlay that normally supplies inherited context. Prevent that so the test
            // also exercises a flyout host that cannot inherit the tab from its placement target.
            pane.FindControl<StackPanel>("Messages")!.DataContext = null;

            string[] Prompt() => panel.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToArray();
            Button[] Options() => panel.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("question-option")).ToArray();
            void Open()
            {
                Assert.True(opener.IsEffectivelyVisible);
                Click(window, opener);
                Settle(window);
                Assert.True(opener.Flyout?.IsOpen);
            }
            string Cancel(long timestamp, string id, long askedAt) =>
                JsonSerializer.Serialize(new { v = 1, at = timestamp, kind = "question-cancelled", id, question_at = askedAt }) + "\n";

            Open();
            Assert.Equal(["Deploy Atlas?"], Prompt());
            Assert.Equal(["Deploy", "Wait"], Options().Select(b => b.Content as string));
            Assert.Same(atlas, panel.DataContext);

            Write(session, atlas, Cancel(at + 2, "initial", at) + Question(at + 3, "replacement", "Test Atlas first?", ["Test"], false));
            Poll(vm, session, atlas);
            Settle(window);
            Assert.True(opener.Flyout?.IsOpen);
            Assert.Equal(["Test Atlas first?"], Prompt());
            Assert.Equal("Test", Assert.Single(Options()).Content);

            Write(session, atlas, Cancel(at + 4, "replacement", at + 3));
            Poll(vm, session, atlas);
            Settle(window);
            Assert.False(opener.Flyout?.IsOpen);
            Assert.False(opener.IsEffectivelyVisible);
            Assert.False(File.Exists(AnswerFile(session, atlas, "replacement")));

            Write(session, atlas, Question(at + 5, "shared-id", "Which Atlas branch?", ["release"], false));
            Poll(vm, session, atlas);
            Settle(window);
            Open();
            Assert.Equal(["Which Atlas branch?"], Prompt());
            window.SwitchPaneTab(0, boreal);
            Settle(window);
            Assert.False(opener.Flyout?.IsOpen);
            Open();
            Assert.Equal(["Which Boreal branch?"], Prompt());
            Assert.Same(boreal, panel.DataContext);
            Assert.Equal("Blockerad: Waiting for a branch", Shown(window).Status);

            var dev = Options().Single(b => Equals(b.Content, "dev"));
            var answers = 0;
            panel.Answered += () => answers++;
            Click(TopLevel.GetTopLevel(dev)!, dev);
            Settle(window);
            Assert.Equal(1, answers);
            var answer = TabChannel.ReadAnswer(AnswerFile(session, boreal, "shared-id"));
            Assert.Equal(("shared-id", at + 1, "dev"), (answer?.Id, answer?.QuestionAt, answer?.Text));
            Assert.False(File.Exists(AnswerFile(session, atlas, "shared-id")));
            Assert.False(opener.Flyout?.IsOpen);
            Assert.False(opener.IsEffectivelyVisible);
            Assert.True(KeyboardOnTerminal(window));
            return true;
        }
    }

}
