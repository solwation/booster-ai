using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#790: each tab's issues with title and rough progress, under the tab and in its pane's title.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TabIssuesTests
{
    private static readonly DateTimeOffset Now = FakeIssuesApi.Updated;

    private static (MainViewModel Vm, TabViewModel Tab) Setup(FakeIssuesApi api, Func<string?>? token = null)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude" }] }) { Clock = () => Now };
        vm.Issues = api.Client(token);
        vm.FindRepository = (_, _) => "octo/app";
        vm.Tabs[0].SetState(TabState.Running, null, activity: Activity.Working);
        return (vm, vm.Tabs[0]);
    }

    private static void Report(TabViewModel tab, int[] issues, (int, int)[]? progress = null, AgentState state = AgentState.Working, int? count = null) =>
        tab.SetChannel(TabChannelState.Empty with
        {
            Status = new AgentStatus(state, "Testing", Now.ToUnixTimeMilliseconds(), count ?? issues.Length)
            { Issues = new(issues, (progress ?? []).Select(p => KeyValuePair.Create(p.Item1, p.Item2))) }
        });

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    [Fact]
    public async Task TheReportedIssuesGetTitlesAndTheBestKnownProgress()
    {
        var api = new FakeIssuesApi();
        api.Items.AddRange([
            new(3, "Sign-in", ["in-progress"], Body: "- [x] one\n- [ ] two\n* [X] three\n1. [ ] four\ntext [x] not a point\n"),
            new(4, "Header", ["integration-ready"]), new(5, "Search", [], Body: "- [ ] nothing yet\n"), new(6, "Export", [], Body: "- [x] a\n- [ ] b\n"),
            new(7, "A pull request", [], Pull: true), new(8, "Done", [], Closed: true), new(9, "Thread", ["orkester"])]);
        var (vm, tab) = Setup(api);
        using var _ = vm;
        Report(tab, [3, 4, 5, 6, 7, 8, 9], [(6, 80)]);
        await Until(() => tab.HasIssueRows);
        Assert.Equal([(3, 50), (4, 90), (5, null), (6, 80)], tab.IssueRows.Select(r => (r.Number, r.Percent)));
        Assert.Equal(["#3", "#4", "#5", "#6"], tab.PaneIssues.Select(i => i.Label));
        Assert.False(tab.IssueRows[2].HasProgress);
        Assert.Equal("", tab.IssueRows[2].ProgressText);

        // The agent's next report changes the level without asking GitHub again.
        var asked = api.Seen.Count;
        Report(tab, [6], [(6, 95)]);
        Assert.Equal((6, 95), Assert.Single(tab.IssueRows.Select(r => (r.Number, r.Percent!.Value))));
        Assert.Equal(asked, api.Seen.Count);
        // A number that the text only mentions is not worked on.
        Report(tab, [3, 5], count: 1);
        Assert.Equal([3], tab.IssueRows.Select(r => r.Number));
        // Done, closed or another account: nothing stays.
        Report(tab, [3], state: AgentState.Done);
        Assert.False(tab.HasIssueRows);
        Report(tab, [3]);
        Assert.True(tab.HasIssueRows);
        tab.SetState(TabState.Closed, null);
        tab.RaiseChannel();
        Assert.False(tab.HasIssueRows);
    }

    [Fact]
    public async Task WithoutATokenNumbersRemainButNoTitlesAreRequested()
    {
        var api = new FakeIssuesApi();
        api.Items.Add(new(3, "Sign-in", []));
        string? token = null;
        var (vm, tab) = Setup(api, () => token);
        using var _ = vm;
        Report(tab, [3]);
        await vm.RefreshTabIssuesAsync();
        Assert.Empty(api.Seen);
        Assert.False(tab.HasIssueRows);
        Assert.Equal("#3", Assert.Single(tab.PaneIssues).Description);
        token = "example-token";
        await vm.RefreshTabIssuesAsync();
        Assert.True(tab.HasIssueRows);
        token = null;
        vm.IssueflowAccountChanged();
        Assert.Equal("#3", Assert.Single(tab.PaneIssues).Description);
        Assert.False(tab.HasIssueRows);
    }

    [Fact]
    public async Task AnIssueClosedMeanwhileGoesAndTabsShareOneReading()
    {
        var api = new FakeIssuesApi();
        api.Items.AddRange([new(3, "Sign-in", []), new(4, "Header", [])]);
        var now = Now;
        var (vm, tab) = Setup(api);
        using var _ = vm;
        vm.Issues = api.Client(clock: () => now);
        Report(tab, [3, 4]);
        await Until(() => tab.IssueRows.Count == 2);
        await vm.RefreshTabIssuesAsync();
        Assert.Single(api.Seen);
        api.Items[0] = api.Items[0] with { Closed = true };
        now += GitHubIssues.Fresh;
        await vm.RefreshTabIssuesAsync();
        Assert.Equal([4], tab.IssueRows.Select(r => r.Number));
        // GitHub does not answer: the last known titles stay.
        api.Answer = () => new(System.Net.HttpStatusCode.BadGateway);
        now += GitHubIssues.Fresh;
        await vm.RefreshTabIssuesAsync();
        Assert.Equal([4], tab.IssueRows.Select(r => r.Number));
    }

    [Theory]
    [InlineData("\"≈ 20 min kvar\"", "≈ 20 min kvar")]
    [InlineData("null", null)]
    [InlineData("42", null)]
    [InlineData("\"first\\nsecond\"", null)]
    [InlineData("bad json", null)]
    public void TheTimeFromTheBoardIsPlainText(string json, string? time) =>
        Assert.Equal(time, IssueflowSession.TimeLabel(json));

    [Fact]
    public void TheListAndThePaneTitleShowAndOpenTheIssues() => UiSession.Run(() =>
    {
        Loc.Use("en");
        var (vm, tab) = Setup(new FakeIssuesApi(), () => null);
        using var _ = vm;
        var window = new MainWindow(vm) { Width = 1300, Height = 800 };
        window.Show();
        try
        {
            tab.SetSampleIssues("octo/app", Enumerable.Range(1, 6).Select(n => new RepositoryIssue(n, "Title " + n, [], [], Now, 0)));
            Report(tab, [1, 2, 3, 4, 5, 6], [(1, 40)]);
            Dispatcher.UIThread.RunJobs();
            var rows = window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("tab-issue") && b.DataContext is TabIssueRow && b.IsEffectivelyVisible).ToList();
            Assert.Equal(TabViewModel.MaxIssueRows, rows.Count);
            Assert.Equal("+2 more", tab.MoreIssueRows);
            Assert.Equal([true, false, false, false], rows.Select(r => r.GetVisualDescendants().OfType<ProgressBar>().Single().IsEffectivelyVisible));
            var opened = new List<IssueflowPopup>();
            var links = new List<string>();
            (window.ShowIssuePopup, window.OpenIssueLink, window.CanShowIssueflow) = (opened.Add, l => { links.Add(l); return true; }, () => true);
            rows[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Single(opened);
            window.CanShowIssueflow = () => false;
            rows[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(["https://github.com/octo/app/issues/2"], links);

            window.OpenTerminalView(tab);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var pane = Assert.Single(window.TerminalViewControl.PaneViews, p => p.Model?.Tab == tab);
            var title = pane.FindControl<PaneTitlePanel>("PaneTitle")!;
            var buttons = title.Children.OfType<Button>().Where(b => b.Focusable).ToList();
            Assert.Equal(["#1,", "#2,", "#3,", "#4,", "#5,", "#6"], buttons.Select(b => b.Content));
            title.ReadTime = (repo, number) => Task.FromResult<string?>(repo == "octo/app" && number == 2 ? "≈ 20 min left" : null);
            string Hover(Button link)
            {
                link.RaiseEvent(new CancelRoutedEventArgs { RoutedEvent = ToolTip.ToolTipOpeningEvent });
                return Assert.IsType<TextBlock>(Assert.IsType<ToolTip>(ToolTip.GetTip(link)).Content).Text!;
            }
            Assert.Contains("#2 Title 2", Hover(buttons[1]));
            Assert.Contains("Issueflow · ≈ 20 min left", Hover(buttons[1]));
            Assert.Contains(Loc.Get("tabIssues.noTime"), Hover(buttons[0]));
            Assert.DoesNotContain("Title 2", Hover(buttons[0]));

            title.Arrange(new Avalonia.Rect(0, 0, 140, 32));
            var shown = title.Children.OfType<Button>().Where(b => b.Focusable).ToList();
            Assert.Equal("#1,", shown[0].Content);
            Assert.Equal("…", shown[^1].Content);
            Assert.Contains("#6 Title 6", Hover(shown[^1]));
            Assert.False(buttons[^1].IsHitTestVisible);
            Assert.True(shown[^1].Bounds.Right <= 140);
            // The agent is done: the title is the tab's name alone again.
            Report(tab, [], state: AgentState.Done);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(title.Children);
        }
        finally { window.Close(); }
    });
}
