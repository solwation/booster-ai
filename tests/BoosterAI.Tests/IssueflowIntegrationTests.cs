using System.Net;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>GitHub's issue endpoints from memory: no network, and every request is checked to be a read with the token.</summary>
internal sealed class FakeIssuesApi : HttpMessageHandler
{
    internal sealed record Item(int Number, string Title, string[] Labels, int Comments = 0, bool Pull = false, bool Closed = false, string Body = "");
    internal List<Item> Items { get; } = [];
    internal Dictionary<int, string[]> Comments { get; } = [];
    internal List<string> Seen { get; } = [];
    internal Func<HttpResponseMessage>? Answer { get; set; }
    internal string? ETag { get; set; }
    internal static readonly DateTimeOffset Updated = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    internal static string Json(Item i) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["number"] = i.Number, ["title"] = i.Title, ["state"] = i.Closed ? "closed" : "open", ["comments"] = i.Comments, ["body"] = i.Body,
        ["updated_at"] = Updated.ToString("o"), ["labels"] = i.Labels.Select(l => new { name = l }), ["assignees"] = Array.Empty<object>(),
    }.Concat(i.Pull ? [new("pull_request", new { })] : []).ToDictionary(p => p.Key, p => p.Value));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("api.github.com", request.RequestUri!.Host);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal("BoosterAI", request.Headers.UserAgent.ToString());
        var path = request.RequestUri.PathAndQuery;
        Seen.Add(path);
        if (Answer is { } answer) return Task.FromResult(answer());
        if (ETag is not null && request.Headers.TryGetValues("If-None-Match", out var known) && known.Single() == ETag)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
        var parts = request.RequestUri.AbsolutePath.Trim('/').Split('/');
        string body;
        if (parts.Length == 6)
            body = JsonSerializer.Serialize(Comments[int.Parse(parts[4])].Select(c => new { body = c, created_at = Updated.ToString("o"), user = new { login = "example" } }));
        else if (parts.Length == 5)
        {
            if (Items.FirstOrDefault(i => i.Number == int.Parse(parts[4])) is not { } one) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            body = Json(one);
        }
        else
            body = "[" + string.Join(",", Items.Where(i => !i.Closed && (!path.Contains("labels=in-progress") || i.Labels.Contains("in-progress"))).Take(100).Select(Json)) + "]";
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (ETag is not null) response.Headers.TryAddWithoutValidation("ETag", ETag);
        return Task.FromResult(response);
    }

    internal GitHubIssues Client(Func<string?>? token = null, Func<DateTimeOffset>? clock = null) =>
        new(new HttpClient(this), token ?? (() => "example-token"), clock ?? (() => Updated));
}

public sealed class GitRepositoryTests
{
    [Theory]
    [InlineData("https://github.com/octo/app.git", "octo/app")]
    [InlineData("https://github.com/octo/app", "octo/app")]
    [InlineData("https://user:secret@github.com/octo/app.git", "octo/app")]
    [InlineData("git@github.com:octo/my.app.git", "octo/my.app")]
    [InlineData("ssh://git@github.com/octo/app.git", "octo/app")]
    [InlineData("ssh://git@ssh.github.com:443/octo/app.git", "octo/app")]
    [InlineData("https://gitlab.com/octo/app.git", null)]
    [InlineData("https://github.com.example.org/octo/app.git", null)]
    [InlineData("https://example.org/github.com/octo/app.git", null)]
    [InlineData("https://github.com/octo/..", null)]
    [InlineData("https://github.com/octo/app/issues", null)]
    [InlineData("/srv/git/app.git", null)]
    public void OnlyGitHubAddressesGiveARepository(string url, string? expected) => Assert.Equal(expected, GitRepository.FromUrl(url));

    [Fact]
    public void TheOriginIsFoundFromASubfolderAWorktreeAndNotFromAnotherRemote()
    {
        var root = Directory.CreateTempSubdirectory("booster-git-").FullName;
        try
        {
            var repo = Path.Combine(root, "repo");
            var deep = Directory.CreateDirectory(Path.Combine(repo, "src", "app")).FullName;
            var worktree = Directory.CreateDirectory(Path.Combine(root, "tree")).FullName;
            var own = Directory.CreateDirectory(Path.Combine(repo, ".git", "worktrees", "tree")).FullName;
            File.WriteAllText(Path.Combine(repo, ".git", "config"),
                "[core]\n\tbare = false\n[remote \"upstream\"]\n\turl = https://github.com/other/app.git\n[remote \"origin\"]\n\turl = git@github.com:octo/app.git\n");
            File.WriteAllText(Path.Combine(own, "commondir"), "../..\n");
            File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: /inside/wsl/tree\n");
            Assert.Equal("octo/app", GitRepository.Find(repo, p => p));
            Assert.Equal("octo/app", GitRepository.Find(deep, p => p));
            Assert.Equal("octo/app", GitRepository.Find(worktree, p => p == "/inside/wsl/tree" ? own : null));
            Assert.Null(GitRepository.Find(worktree, _ => null));
            Assert.Null(GitRepository.Find(Path.Combine(root, "missing"), p => p));
        }
        finally { Directory.Delete(root, true); }
    }
}

public sealed class GitHubIssuesTests
{
    [Fact]
    public async Task OpenIssuesLeaveOutPullRequestsAndAreKeptForTwoMinutes()
    {
        var api = new FakeIssuesApi { ETag = "\"one\"" };
        api.Items.AddRange([new(3, "Sign-in", ["In Progress"]), new(4, "A pull request", [], Pull: true), new(5, "Later", ["bug"]), new(6, "Thread", ["orkester"])]);
        var now = FakeIssuesApi.Updated;
        var github = api.Client(clock: () => now);
        var (issues, problem) = await github.OpenAsync("octo/app");
        Assert.Equal(IssuesProblem.None, problem);
        Assert.Equal([3, 5, 6], issues!.Open.Select(i => i.Number));
        Assert.Equal([true, false, false], issues.Open.Select(i => i.InProgress));
        Assert.True(issues.Open[2].IsCoordination);
        Assert.False(issues.More);
        await github.OpenAsync("octo/app");
        Assert.Single(api.Seen);
        now += TimeSpan.FromMinutes(3);
        Assert.Same(issues.Open, (await github.OpenAsync("octo/app")).Issues!.Open);
        Assert.Equal(2, api.Seen.Count); // asked with the ETag, answered "not modified"
    }

    [Theory]
    [InlineData("in-progress", true)]
    [InlineData("status: in progress", true)]
    [InlineData("integration-ready", true)]
    [InlineData("WIP", true)]
    [InlineData("not in progress", false)]
    [InlineData("priority: medium", false)]
    public void WorkLabelsFollowIssueflow(string label, bool expected) =>
        Assert.Equal(expected, new RepositoryIssue(1, "", [label], [], default, 0).InProgress);

    [Fact]
    public async Task AFullPageAlsoAsksForWorkInProgress()
    {
        var api = new FakeIssuesApi();
        for (var n = 1; n <= 100; n++) api.Items.Add(new(n, "Backlog", []));
        api.Items.Add(new(101, "Quiet work", ["in-progress"]));
        var issues = (await api.Client().OpenAsync("octo/app")).Issues!;
        Assert.True(issues.More);
        Assert.Contains(issues.Open, i => i.Number == 101 && i.InProgress);
        Assert.Equal(2, api.Seen.Count);
    }

    [Fact]
    public async Task WithoutATokenNothingIsAskedAndAnotherTokenForgetsEverything()
    {
        var api = new FakeIssuesApi();
        api.Items.Add(new(1, "Private", []));
        string? token = null;
        var github = api.Client(() => token);
        Assert.Equal(IssuesProblem.NoToken, (await github.OpenAsync("octo/app")).Problem);
        Assert.Empty(api.Seen);
        token = "first";
        Assert.NotNull((await github.OpenAsync("octo/app")).Issues);
        token = "second";
        api.Answer = () => new(HttpStatusCode.NotFound);
        Assert.Equal((null, IssuesProblem.NoAccess), await github.OpenAsync("octo/app"));
        token = null;
        Assert.Equal((null, IssuesProblem.NoToken), await github.OpenAsync("octo/app"));
    }

    [Fact]
    public async Task AFailureKeepsTheLastAnswerAndWaits()
    {
        var api = new FakeIssuesApi();
        api.Items.Add(new(1, "Known", []));
        var now = FakeIssuesApi.Updated;
        var github = api.Client(clock: () => now);
        await github.OpenAsync("octo/app");
        now += TimeSpan.FromMinutes(3);
        api.Answer = () => throw new HttpRequestException("offline");
        var (issues, problem) = await github.OpenAsync("octo/app");
        Assert.Equal((1, IssuesProblem.Offline), (issues!.Open.Count, problem));
        await github.OpenAsync("octo/app");
        Assert.Equal(2, api.Seen.Count);

        now += TimeSpan.FromMinutes(2);
        api.Answer = () =>
        {
            var limited = new HttpResponseMessage(HttpStatusCode.Forbidden);
            limited.Headers.Add("x-ratelimit-remaining", "0");
            limited.Headers.Add("x-ratelimit-reset", (now + TimeSpan.FromMinutes(20)).ToUnixTimeSeconds().ToString());
            return limited;
        };
        (issues, problem) = await github.OpenAsync("octo/app");
        Assert.Equal((1, IssuesProblem.Quota), (issues!.Open.Count, problem));
        // The quota is the account's, so another repository waits too.
        Assert.Equal(IssuesProblem.Quota, (await github.OpenAsync("octo/other")).Problem);
        Assert.Equal(3, api.Seen.Count);
        now += TimeSpan.FromMinutes(21);
        api.Answer = null;
        Assert.Equal(IssuesProblem.None, (await github.OpenAsync("octo/app")).Problem);
    }

    [Fact]
    public void TheLatestCommentsAreAlwaysOnThePageAskedFor()
    {
        for (var count = 1; count <= 700; count++)
        {
            var (size, page) = GitHubIssues.LastPage(count);
            Assert.InRange(size, GitHubIssues.ShownComments, GitHubIssues.PageSize);
            var onPage = count - (page - 1) * size;
            Assert.InRange(onPage, Math.Min(GitHubIssues.ShownComments, count), size);
        }
    }

    [Fact]
    public async Task CommentsArePlainTextWithoutControlCharactersAndReadOnce()
    {
        var api = new FakeIssuesApi();
        api.Comments[7] = ["first\u001b[31m\r\nline", new string('x', 9000)];
        var github = api.Client();
        var issue = new RepositoryIssue(7, "T", [], [], FakeIssuesApi.Updated, 2);
        var comments = (await github.CommentsAsync("octo/app", issue)).Comments!;
        Assert.Equal("first[31m\nline", comments[0].Text);
        Assert.InRange(comments[1].Text.Length, 1, GitHubIssues.MaxText);
        await github.CommentsAsync("octo/app", issue);
        Assert.Single(api.Seen);
        await github.CommentsAsync("octo/app", issue with { UpdatedAt = issue.UpdatedAt.AddMinutes(1) });
        Assert.Equal(2, api.Seen.Count);
        Assert.Empty((await github.CommentsAsync("octo/app", issue with { Comments = 0 })).Comments!);
    }
}

public sealed class IssueNumbersTests
{
    [Theory]
    [InlineData("Fixar #12 och #7.", new[] { 12, 7 })]
    [InlineData("Fixes (#12), #12", new[] { 12 })]
    [InlineData("colour #123abc, page/#4, &#39; and C#1", new int[0])]
    [InlineData("#0 #99999999999", new int[0])]
    public void NumbersAreReadFromTheTextAsGitHubLinksThem(string text, int[] expected) => Assert.Equal(expected, IssueNumbers.None.With(text));

    [Fact]
    public void AStatusCarriesItsIssuesLikeItsCountAndStaysEqualWhenReadAgain()
    {
        static string Line(long at, string rest) => $$"""{"v":1,"at":{{at}},"kind":"status",{{rest}}}""" + "\n";
        var first = Line(1000, "\"state\":\"working\",\"text\":\"Bygger #5\",\"active_issues\":2,\"issues\":[3,4,-1,\"x\"]");
        var status = TabChannel.Parse(first, null).Status!;
        Assert.Equal([3, 4, 5], status.Issues);
        Assert.Equal(status, TabChannel.Parse(first, null).Status);
        // Without a count of its own, the next report keeps both.
        Assert.Equal([3, 4, 5, 9], TabChannel.Parse(first + Line(2000, "\"state\":\"working\",\"text\":\"Testar #9\""), null).Status!.Issues);
        Assert.Equal([8], TabChannel.Parse(first + Line(2000, "\"state\":\"working\",\"text\":\"\",\"active_issues\":1,\"issues\":[8]"), null).Status!.Issues);
        Assert.Empty(TabChannel.Parse(first + Line(2000, "\"state\":\"done\",\"text\":\"Klart: #3\",\"active_issues\":0"), null).Status!.Issues);
    }
}

public sealed class IssueflowNoticeTests
{
    private const string Origin = "https://solwation.github.io";

    [Fact]
    public void OnlyTheDashboardNotifiesAndAsPlainText()
    {
        var notice = IssueflowSession.Notice(Origin + "/", IssueflowSession.Dashboard, "app ·\n Issue\u0007 stängd", "#1 Titel\r\nKlar", "t", default)!;
        Assert.Equal(("app ·  Issue stängd", "#1 Titel\nKlar", "t"), (notice.Title, notice.Body, notice.Tag));
        Assert.Null(IssueflowSession.Notice("https://example.org", IssueflowSession.Dashboard, "T", "", "", default));
        Assert.Null(IssueflowSession.Notice(Origin, "https://example.org/", "T", "", "", default));
        Assert.Null(IssueflowSession.Notice(Origin, IssueflowSession.Dashboard, " ", "body", "", default));
        Assert.InRange(IssueflowSession.Notice(Origin, IssueflowSession.Dashboard, "T", new string('x', 5000), "", default)!.Body.Length, 1, 601);
    }

    [Fact]
    public void TheSummaryTextKeepsWithinItsBudgetAndMasksSecrets()
    {
        const string secret = "example-secret-value";
        RepositoryIssue Issue(int n, params string[] labels) => new(n, $"Title {n} " + new string('x', 140), labels, [], FakeIssuesApi.Updated, 1);
        MonitorRepository Repository(string name, int tab) => new(
            new(name, [.. Enumerable.Range(1, 12).Select(n => Issue(n, "in-progress")), .. Enumerable.Range(20, 60).Select(n => Issue(n)), Issue(99, "orkester")], true),
            [tab], [3], new Dictionary<int, IReadOnlyList<IssueComment>> { [3] = [new("a", $"use {secret} now", FakeIssuesApi.Updated)] });
        var notices = Enumerable.Range(1, 20).Select(n => new IssueflowNotice("app · Issue stängd", $"#{n}", "t" + n, FakeIssuesApi.Updated)).ToList();
        var text = MonitorIssues.Compose([Repository("octo/one", 1), Repository("octo/two", 2)], notices, [secret]);
        Assert.InRange(text.Length, 1000, MonitorIssues.Budget);
        Assert.DoesNotContain(secret, text);
        Assert.Contains("### Issues in octo/one (Flag ID 1)", text);
        Assert.Contains("### Issues in octo/two (Flag ID 2)", text);
        Assert.Contains("Reported by the agent: #3 ", text);
        Assert.Contains("#20", text);
        Assert.DoesNotContain("#99", text);
        Assert.Equal("", MonitorIssues.Compose([], [], []));
    }

    [Fact]
    public async Task TabsInOneRepositoryShareOneReading()
    {
        var api = new FakeIssuesApi();
        api.Items.AddRange([new(3, "Reported", [], 1), new(5, "Worked on", ["in-progress"], 1), new(6, "Backlog", [], 1)]);
        api.Comments[3] = ["three"]; api.Comments[5] = ["five"];
        var read = await MonitorIssues.ReadAsync(api.Client(), [(1, () => "octo/app", [3]), (2, () => "Octo/App", []), (3, () => null, [])], default);
        var one = Assert.Single(read);
        Assert.Equal([1, 2], one.Tabs);
        Assert.Equal([3, 5], one.Comments.Keys);
        Assert.Equal(3, api.Seen.Count);
        Assert.Empty(await MonitorIssues.ReadAsync(api.Client(() => null), [(1, () => "octo/app", [])], default));
    }
}

[Collection(ConfigFileCollection.Name)]
public sealed class IssueListTests
{
    private static IssueListViewModel List(GitHubIssues github, string? repository = "octo/app", params int[] reported) =>
        new(github, "Atlas", () => repository, () => reported, () => FakeIssuesApi.Updated.AddHours(1));

    [Fact]
    public Task TheListGroupsIssuesAndOpensThemInIssueflowOrOnGitHub() => UiSession.RunAsync(async () =>
    {
        var api = new FakeIssuesApi();
        api.Items.AddRange([new(3, "Reported", ["bug"], 12), new(5, "Worked on", ["in-progress"]), new(6, "Backlog", []), new(9, "Done", [], Closed: true), new(10, "Thread", ["orkester"])]);
        api.Comments[3] = [.. Enumerable.Range(1, 12).Select(n => "Comment " + n)];
        var vm = List(api.Client(), reported: [3, 9]);
        var window = new IssueListWindow(vm);
        try
        {
            window.Show();
            await vm.LoadAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([[3, 9], [5], [6]], vm.Groups.Select(g => g.Rows.Select(r => r.Issue.Number).ToArray()));
            Assert.Equal("octo/app", vm.Repository);
            Assert.False(vm.HasMessage);
            Assert.StartsWith(Loc.Get("issues.closed"), vm.Groups[0].Rows[1].Details);

            var row = vm.Groups[0].Rows[0];
            row.IsExpanded = true;
            await row.CommentsTask;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(GitHubIssues.ShownComments, row.Comments.Count);
            Assert.Equal("Comment 12", row.Comments[^1].Text);
            Assert.Equal(Loc.Format("issues.comments.latest", 10, 12), row.CommentsMessage);

            IssueflowPopup? shown = null;
            string? link = null;
            window.ShowPopup = p => shown = p;
            window.OpenLink = url => { link = url; return true; };
            Button Named(string name) => window.GetVisualDescendants().OfType<Button>().First(b => b.Name == name && b.DataContext == row);
            window.CanShowIssueflow = () => true;
            Named("OpenComments").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(IssueflowSession.Dashboard + "#popup/comments/octo/app/3", shown!.Url);
            Assert.Null(link);
            window.CanShowIssueflow = () => false;
            Named("OpenIssue").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("https://github.com/octo/app/issues/3", link);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task WhatIsMissingIsExplained() => UiSession.RunAsync(async () =>
    {
        async Task<string> Message(IssueListViewModel vm) { await vm.LoadAsync(); return vm.Message; }
        var api = new FakeIssuesApi();
        Assert.Equal(Loc.Get(IssueListViewModel.ProblemKey(IssuesProblem.NoToken)), await Message(List(api.Client(() => null))));
        Assert.Equal(Loc.Get("issues.none.repository"), await Message(List(api.Client(), null)));
        Assert.Equal(Loc.Get("issues.none.open"), await Message(List(api.Client())));
        api.Answer = () => new(HttpStatusCode.NotFound);
        Assert.Equal(Loc.Get("issues.none.access"), await Message(List(api.Client())));
        api.Answer = () => throw new HttpRequestException();
        Assert.Equal(Loc.Get("issues.none.offline"), await Message(List(api.Client())));
    });
}
