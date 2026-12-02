using Avalonia;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// "Meddelanden från agenten" in the usage detail view (#351): the tab's latest channel status and its questions with answers,
/// newest first, live while open; an open question is answered through the same code as the main window's question panel; an
/// explanation without a channel or messages. Everything lives in a temporary session folder, never in real user data.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class UsageDetailMessagesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-detail-messages").FullName;
    private readonly string _language = Loc.Language;

    public UsageDetailMessagesTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        Directory.Delete(_root, recursive: true);
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string Status(long at, string state, string text) => JsonSerializer.Serialize(new { v = 1, at, kind = "status", state, text }) + "\n";

    private static string Question(long at, string id, string text, string[] options, bool free) =>
        JsonSerializer.Serialize(new { v = 1, at, kind = "question", id, text, options, free }) + "\n";

    private (MainViewModel Vm, TabViewModel Tab, TabSession Session) Setup(bool channel = true, bool track = true)
    {
        var vm = new MainViewModel(new AppConfig { TabStatusChannel = channel, Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true }] });
        vm.ShowNotification = (_, _, _) => { };
        vm.ChannelNotifyAfter = 0;
        var tab = vm.Tabs[0];
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        tab.Session = session;
        if (track) tab.Track = session.NewTrack(statusChannel: channel);
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        return (vm, tab, session);
    }

    private static void Write(TabSession session, TabViewModel tab, string events) =>
        File.AppendAllText(Path.Combine(session.Directory, TabChannel.EventsFile(tab.TrackId!)), events);

    private static void Poll(MainViewModel vm, TabSession session, TabViewModel tab) => vm.UpdateChannel(tab, session.ReadChannel(tab.TrackId!));

    private static T Run<T>(MainViewModel vm, TabViewModel tab, Func<MainWindow, UsageDetailViewModel, T> work) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var window = new MainWindow(vm) { Height = 700 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            window.OpenUsageDetail(tab);
            Dispatcher.UIThread.RunJobs();
            var view = window.GetVisualDescendants().OfType<UsageDetailView>().Single();
            return work(window, (UsageDetailViewModel)view.DataContext!);
        }
        finally { window.Close(); }
    });

    private static List<string> Texts(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();

    [Fact]
    public void ShowsTheLatestStatusAndQuestionsNewestFirstAndFollowsTheChannelLive()
    {
        var (vm, tab, session) = Setup();
        Write(session, tab, Status(Now - 60_000, "working", "Running tests")
            + Question(Now - 50_000, "q1", "Which branch?", ["main", "dev"], false));
        Poll(vm, session, tab);
        var result = Run(vm, tab, (window, detail) =>
        {
            var before = (detail.MessageStatusLabel, detail.MessageStatusText, detail.Messages.Select(m => m.Text).ToList(), detail.MessagesEmptyText);
            var shown = Texts(window);
            // A new status and a newer question arrive while the view is open; the first question is answered by the app.
            Write(session, tab, Status(Now - 1000, "blocked", "Need the branch") + Question(Now - 500, "q2", "Delete the cache?", ["yes", "no"], false));
            Poll(vm, session, tab);
            Dispatcher.UIThread.RunJobs();
            var after = (detail.MessageStatusLabel, detail.Messages.Select(m => m.Text).ToList(), detail.AgentBlocked);
            return (before, shown, after, Texts(window));
        });
        Assert.Equal(("Arbetar", "Running tests", ""), (result.before.MessageStatusLabel, result.before.MessageStatusText, result.before.MessagesEmptyText));
        Assert.Equal(["Which branch?"], result.before.Item3);
        Assert.Contains("Meddelanden från agenten", result.shown);
        Assert.Contains("Which branch?", result.shown);
        Assert.Contains("Running tests", result.shown);
        Assert.Equal("Blockerad", result.after.MessageStatusLabel);
        Assert.Equal(["Delete the cache?", "Which branch?"], result.after.Item2);
        Assert.True(result.after.AgentBlocked);
        Assert.Contains("Need the branch", result.Item4);
    }

    [Fact]
    public void AnOpenQuestionIsAnsweredInTheViewByTheSameCodeAsThePanelAndWritesTheAnswerFile()
    {
        var (vm, tab, session) = Setup();
        var at = Now - 5000;
        Write(session, tab, Question(at, "q1", "Which branch?", ["main", "dev"], true));
        Poll(vm, session, tab);
        var panelQuestion = Assert.Single(tab.GroupQuestions);
        var (items, answered, text, sent, option) = Run(vm, tab, (window, detail) =>
        {
            var item = Assert.Single(detail.Messages);
            // The very view model the question panel binds, so the panel's answer code (once, atomically) is what runs.
            Assert.Same(panelQuestion, item.Open);
            var buttons = window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("question-option") && b.IsEffectivelyVisible).ToList();
            var box = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Watermark?.ToString() == Loc.Get("question.free.watermark") && t.IsEffectivelyVisible);
            box.Text = "release/2.4";
            Dispatcher.UIThread.RunJobs();
            var send = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary") && Equals(b.Content, Loc.Get("question.send")) && b.IsEffectivelyVisible
                && b.DataContext is AgentMessageItem); // #353's Skicka (to the agent) is another primary button in the view.
            send.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var now = Assert.Single(detail.Messages);
            return (buttons.Count, now.IsAnswered, Texts(window), TabChannel.ReadAnswer(Path.Combine(session.Directory, TabChannel.AnswersDirectory(tab.TrackId!), "q1")), now.AnswerText);
        });
        Assert.Equal(2, items);
        Assert.True(answered);
        Assert.Equal("release/2.4", sent!.Text);
        Assert.Equal(at, sent.QuestionAt);
        Assert.Contains(text, t => t.StartsWith("Svar: release/2.4"));
        Assert.StartsWith("Svar: release/2.4", option);
        Assert.Empty(tab.GroupQuestions);
    }

    [Fact]
    public void AnOptionButtonAnswersAndAnAnsweredQuestionKeepsItsAnswerInTheList()
    {
        var (vm, tab, session) = Setup();
        Write(session, tab, Question(Now - 5000, "q1", "Merge?", ["Yes", "No"], false));
        Poll(vm, session, tab);
        var (answer, state) = Run(vm, tab, (window, detail) =>
        {
            var no = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("question-option") && Equals(b.Content, "No") && b.IsEffectivelyVisible);
            no.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            return (detail.Messages[0].AnswerText, detail.Messages[0].StateText);
        });
        Assert.StartsWith("Svar: No", answer);
        Assert.Equal("Besvarad", state);
        Assert.Equal("No", TabChannel.ReadAnswer(Path.Combine(session.Directory, TabChannel.AnswersDirectory(tab.TrackId!), "q1"))!.Text);
    }

    /// <summary>The number of PropertyChanged handlers on a view model.</summary>
    private static int Handlers(Observable o) =>
        (typeof(Observable).GetField(nameof(Observable.PropertyChanged), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(o) as Delegate)?.GetInvocationList().Length ?? 0;

    [Fact]
    public void AnOpenQuestionIsFollowedOnceHoweverOftenTheChannelIsReadAndNotAfterTheViewCloses()
    {
        var (vm, tab, session) = Setup();
        Write(session, tab, Question(Now - 5000, "q1", "Merge?", ["Yes", "No"], false));
        Poll(vm, session, tab);
        var question = Assert.Single(tab.GroupQuestions);
        var before = Handlers(question);
        var model = new UsageDetailViewModel(vm, tab);
        var item = Assert.Single(model.Messages);
        for (var i = 0; i < 5; i++) Poll(vm, session, tab);
        Assert.Same(item, Assert.Single(model.Messages));
        Assert.Equal(before + 1, Handlers(question));
        // A newer question rebuilds the list; the kept one is still followed once.
        Write(session, tab, Question(Now - 500, "q2", "Tag?", ["Yes", "No"], false));
        Poll(vm, session, tab);
        Assert.Equal(2, model.Messages.Count);
        Assert.Equal(before + 1, Handlers(question));
        model.Dispose();
        Assert.Equal(before, Handlers(question));
    }

    [Fact]
    public void TheCardsRunFromTheAgentsMessagesAndTheCommandBoxToTheUsageAndItsChart()
    {
        var (vm, tab, _) = Setup();
        var heads = Run(vm, tab, (window, _) => window.GetVisualDescendants().OfType<UsageDetailView>().Single().GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Classes.Contains("sectionhead") && t.IsEffectivelyVisible)
            .OrderBy(t => t.TranslatePoint(new Point(0, 0), window)!.Value.Y).Select(t => t.Text ?? "").ToList());
        Assert.Equal(new[] { "usage.detail.messages.title", "usage.detail.command.title", "usage.detail.performance", "usage.detail.current", "usage.title" }.Select(Loc.Get), heads);
    }

    [Fact]
    public void ExplainsWhyThereIsNothingToShow()
    {
        var off = Setup(channel: false);
        var offText = Run(off.Vm, off.Tab, (_, d) => d.MessagesEmptyText);
        Assert.Contains("Statuskanalen är av", offText);

        var none = Setup(track: false);
        Assert.Contains("ingen statuskanal", Run(none.Vm, none.Tab, (_, d) => d.MessagesEmptyText));

        var quiet = Setup();
        Write(quiet.Session, quiet.Tab, "");
        Assert.Contains("inte rapporterat", Run(quiet.Vm, quiet.Tab, (w, d) => { Assert.Contains(d.MessagesEmptyText, Texts(w)); return d.MessagesEmptyText; }));
    }

    [Fact]
    public void AStaleStatusIsMarkedLikeInTheMainWindow()
    {
        var (vm, tab, session) = Setup();
        Write(session, tab, Status(Now - 30 * 60_000, "done", "All finished"));
        Poll(vm, session, tab);
        var (stale, why, time) = Run(vm, tab, (_, d) => (d.MessageStatusStale, d.MessageStatusStaleText, d.MessageStatusTime));
        Assert.True(stale);
        Assert.NotEmpty(why);
        Assert.Contains("min", time);
    }
}
