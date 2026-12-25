using System.Collections.ObjectModel;
using System.Globalization;

namespace BoosterAI;

/// <summary>
/// The issues of the repository a tab works in (#769), opened from the pane's issue count: those the agent reported, then the others in
/// progress and last the backlog. Read only. Texts from GitHub are shown as plain text.
/// </summary>
public sealed class IssueListViewModel : Observable
{
    /// <summary>The most reported issues asked for one by one: closed ones, or open ones beyond the first page.</summary>
    internal const int MaxLookups = 10;

    private readonly Func<string?> _repository;
    private readonly Func<IReadOnlyList<int>> _reported;
    private readonly Func<DateTimeOffset> _clock;
    private bool _loading, _again;

    internal IssueListViewModel(MainViewModel vm, TabViewModel tab)
        : this(vm.Issues, tab.Name.Trim(), vm.RepositoryLookup(tab), () => tab.ReportedIssues, vm.Clock) { }

    internal IssueListViewModel(GitHubIssues github, string tabName, Func<string?> repository, Func<IReadOnlyList<int>> reported, Func<DateTimeOffset> clock)
    {
        (GitHub, TabName, _repository, _reported, _clock) = (github, tabName, repository, reported, clock);
        WindowTitle = Loc.Format("issues.title", tabName);
    }

    internal GitHubIssues GitHub { get; }
    public string TabName { get; }
    public string WindowTitle { get; }
    /// <summary>"owner/name", or empty until it is known.</summary>
    public string Repository { get => _repositoryName; private set { if (Set(ref _repositoryName, value)) Raise(nameof(HasRepository)); } }
    private string _repositoryName = "";
    public bool HasRepository => Repository.Length > 0;
    /// <summary>What is missing, or that the list is the last one known.</summary>
    public string Message { get => _message; private set { if (Set(ref _message, value)) Raise(nameof(HasMessage)); } }
    private string _message = "";
    public bool HasMessage => Message.Length > 0;
    public bool IsLoading { get => _loading; private set { if (Set(ref _loading, value)) Raise(nameof(CanRefresh)); } }
    public bool CanRefresh => !IsLoading;
    public ObservableCollection<IssueGroupViewModel> Groups { get; } = [];

    internal async Task LoadAsync(CancellationToken cancel = default)
    {
        if (IsLoading) { _again = true; return; }
        IsLoading = true;
        if (Groups.Count == 0) Message = Loc.Get("issues.loading");
        try
        {
            do
            {
                _again = false;
                await ReadAsync(cancel);
            }
            while (_again && !cancel.IsCancellationRequested);
        }
        catch (OperationCanceledException) { }
        finally { IsLoading = false; }
    }

    private async Task ReadAsync(CancellationToken cancel)
    {
        if (!GitHub.HasToken) { ShowNothing(ProblemKey(IssuesProblem.NoToken)); return; }
        if (await Task.Run(_repository, cancel) is not { } repository) { ShowNothing("issues.none.repository"); return; }
        Repository = repository;
        var (issues, problem) = await GitHub.OpenAsync(repository, cancel);
        if (issues is null) { ShowNothing(ProblemKey(problem)); return; }
        var reported = new List<RepositoryIssue>();
        var lookups = 0;
        foreach (var number in _reported())
        {
            if (issues.Open.FirstOrDefault(i => i.Number == number) is { } open) reported.Add(open);
            else if (lookups++ < MaxLookups && (await GitHub.IssueAsync(repository, number, cancel)).Issue is { } other) reported.Add(other);
        }
        cancel.ThrowIfCancellationRequested();
        var rest = issues.Open.Where(i => !i.IsCoordination && reported.All(r => r.Number != i.Number)).ToList();
        var expanded = Groups.SelectMany(g => g.Rows).Where(r => r.IsExpanded).Select(r => r.Issue.Number).ToHashSet();
        Groups.Clear();
        Add("issues.group.reported", reported, more: false);
        Add("issues.group.progress", rest.Where(i => i.InProgress).ToList(), more: false);
        Add("issues.group.backlog", rest.Where(i => !i.InProgress).ToList(), issues.More);
        Message = problem != IssuesProblem.None ? Loc.Format("issues.old", Loc.Get(ProblemKey(problem)))
            : Groups.Count == 0 ? Loc.Get("issues.none.open") : "";

        void Add(string key, IReadOnlyList<RepositoryIssue> list, bool more)
        {
            if (list.Count == 0) return;
            var count = list.Count.ToString(CultureInfo.InvariantCulture) + (more ? "+" : "");
            Groups.Add(new(Loc.Get(key), count, list.Select(i => new IssueRowViewModel(GitHub, repository, i, _clock) { IsExpanded = expanded.Contains(i.Number) }).ToList()));
        }
    }

    private void ShowNothing(string key)
    {
        Groups.Clear();
        Message = Loc.Get(key);
    }

    internal static string ProblemKey(IssuesProblem problem) => problem switch
    {
        IssuesProblem.NoToken => MainViewModel.IssueflowAvailable ? "issues.none.token" : "issues.none.platform",
        IssuesProblem.NoAccess => "issues.none.access",
        IssuesProblem.Quota => "issues.none.quota",
        _ => "issues.none.offline",
    };
}

public sealed record IssueGroupViewModel(string Title, string Count, IReadOnlyList<IssueRowViewModel> Rows)
{
    public string Heading => Title + " (" + Count + ")";
}

/// <summary>One issue of the list; its latest comments are read when it is first expanded.</summary>
public sealed class IssueRowViewModel : Observable
{
    private readonly GitHubIssues _github;
    private readonly Func<DateTimeOffset> _clock;
    private bool _expanded;
    private string _commentsMessage = "";

    internal IssueRowViewModel(GitHubIssues github, string repository, RepositoryIssue issue, Func<DateTimeOffset> clock) =>
        (_github, Repository, Issue, _clock) = (github, repository, issue, clock);

    internal string Repository { get; }
    internal RepositoryIssue Issue { get; }
    public string Number => "#" + Issue.Number.ToString(CultureInfo.InvariantCulture);
    public string Title => Issue.Title;
    public IReadOnlyList<string> Labels => Issue.Labels;
    public string Details => string.Join(" · ", new[]
    {
        Issue.Closed ? Loc.Get("issues.closed") : "",
        Loc.FormatCount("issues.comments", Issue.Comments),
        Loc.Format("issues.updated", HumanTime.Since(Issue.UpdatedAt, _clock())),
        string.Join(", ", Issue.Assignees),
    }.Where(t => t.Length > 0));
    public string AccessibleName => Number + " " + Title + ", " + Details + (Labels.Count > 0 ? ", " + string.Join(", ", Labels) : "");

    /// <summary>Reading of the comments under way, or the last one; tests await it.</summary>
    internal Task CommentsTask { get; private set; } = Task.CompletedTask;

    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (!Set(ref _expanded, value) || !value || Comments.Count > 0 || !CommentsTask.IsCompleted) return;
            CommentsTask = ReadCommentsAsync();
        }
    }

    public ObservableCollection<IssueCommentViewModel> Comments { get; } = [];
    public string CommentsMessage { get => _commentsMessage; private set { if (Set(ref _commentsMessage, value)) Raise(nameof(HasCommentsMessage)); } }
    public bool HasCommentsMessage => CommentsMessage.Length > 0;

    private async Task ReadCommentsAsync()
    {
        CommentsMessage = Loc.Get("issues.comments.loading");
        var (comments, problem) = await _github.CommentsAsync(Repository, Issue);
        foreach (var comment in comments ?? [])
            Comments.Add(new(comment.Author, HumanTime.Since(comment.At, _clock()), comment.Text));
        CommentsMessage = comments is null ? Loc.Get(IssueListViewModel.ProblemKey(problem))
            : comments.Count == 0 ? Loc.Get("issues.comments.none")
            : Issue.Comments > comments.Count ? Loc.Format("issues.comments.latest", comments.Count, Issue.Comments) : "";
    }
}

public sealed record IssueCommentViewModel(string Author, string When, string Text);
