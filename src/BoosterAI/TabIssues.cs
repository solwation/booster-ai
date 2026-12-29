using System.Globalization;

namespace BoosterAI;

/// <summary>
/// An issue a tab works on (#790): its title from GitHub, shown as plain text, and roughly how far it has come.
/// <paramref name="Percent"/> is null when nothing says so; then no level is shown. <paramref name="Basis"/> says what it builds on.
/// </summary>
public sealed record TabIssueRow(int Number, string Title, string Repository, int? Percent, string Basis)
{
    public string NumberText => "#" + Number.ToString(CultureInfo.InvariantCulture);
    public string Text => Title.Length == 0 ? NumberText : NumberText + " " + Title;
    public bool HasProgress => Percent is not null;
    public double Level => Percent ?? 0;
    public string ProgressText => Percent is { } p ? Loc.Format("tabIssues.progress", p) : "";
    public string Tip => Text + (HasProgress ? "\n" + ProgressText + ". " + Basis : "");
    public string AccessibleName => Text + (HasProgress ? ", " + ProgressText : "");

    /// <summary>
    /// The agent's own estimate first, since only it knows the work; else that the issue is finished and waits for integration; else the
    /// ticked points of its description. No ticked point says nothing: many tick them all at the end.
    /// </summary>
    internal static TabIssueRow From(string repository, RepositoryIssue issue, int? estimate)
    {
        var (percent, basis) = estimate is { } e ? (e, Loc.Get("tabIssues.basis.agent"))
            : issue.AwaitsIntegration ? (90, Loc.Get("tabIssues.basis.integration"))
            : issue.TasksDone > 0 ? ((int)Math.Round(100.0 * issue.TasksDone / issue.Tasks), Loc.Format("tabIssues.basis.tasks", issue.TasksDone, issue.Tasks))
            : ((int?)null, "");
        return new(issue.Number, issue.Title, repository, percent, basis);
    }
}

/// <summary>One clickable label in the pane header, including the fallback for a count without numbers.</summary>
public sealed record PaneIssue(string Label, string Description, TabIssueRow? Row);

public sealed partial class TabViewModel
{
    /// <summary>Rows under the tab on the main page; the rest are in the issue list.</summary>
    internal const int MaxIssueRows = 4;
    /// <summary>The most reported issues read one by one: those beyond the first page of open ones, or closed.</summary>
    internal const int MaxIssueLookups = 5;

    private Dictionary<int, RepositoryIssue> _issueInfo = [];
    private string _issueRepository = "";
    private IReadOnlyList<int> _issuesAsked = [];
    private bool _issuesReading, _issuesAgain;
    private int _issuesGeneration;

    /// <summary>The open issues the tab works on now, with titles (#790). Empty without Issueflow's token, or when the status is old or done.</summary>
    public IReadOnlyList<TabIssueRow> IssueRows { get; private set; } = [];
    public IReadOnlyList<TabIssueRow> ShownIssueRows => IssueRows.Take(MaxIssueRows).ToList();
    public bool HasIssueRows => IssueRows.Count > 0;
    public bool HasMoreIssueRows => IssueRows.Count > MaxIssueRows;
    public string MoreIssueRows => HasMoreIssueRows ? Loc.Format("tabIssues.more", IssueRows.Count - MaxIssueRows) : "";
    public IReadOnlyList<PaneIssue> PaneIssues { get; private set; } = [];
    private HashSet<int> _pullRequests = [];

    /// <summary>What the agent says it works on now. Its count leaves out numbers that its text only mentions.</summary>
    internal IReadOnlyList<int> WorkedIssues => ShownAgentStatus is { State: not AgentState.Done } s && !AgentStatusStale
        ? s.Issues.Take(s.ActiveIssues ?? IssueNumbers.Max).ToList() : [];

    /// <summary>The status changed or the issues were read: the rows follow, and unknown numbers are asked for once.</summary>
    internal void UpdateIssueRows()
    {
        var numbers = WorkedIssues;
        var rows = new List<TabIssueRow>();
        var header = new List<PaneIssue>();
        foreach (var number in numbers)
        {
            var issue = _issueInfo.GetValueOrDefault(number);
            if (issue is { Closed: true } or { IsCoordination: true } || _pullRequests.Contains(number)) continue;
            var estimate = ShownAgentStatus?.Issues.ProgressOf(number);
            // Show reported numbers immediately, even when titles are still loading or there is no token.
            var row = issue is null ? new TabIssueRow(number, "", "", estimate, Loc.Get("tabIssues.basis.agent"))
                : TabIssueRow.From(_issueRepository, issue, estimate);
            if (issue is not null) rows.Add(row);
            header.Add(new(row.NumberText, row.AccessibleName, row));
        }
        if (ShownAgentStatus is { State: not AgentState.Done, ActiveIssues: int count } && !AgentStatusStale && count > numbers.Count)
            header.Add(new(header.Count == 0 ? IssueCountLabel : "…", IssueCountLabel, null));
        if (!header.SequenceEqual(PaneIssues))
        {
            PaneIssues = header;
            Raise(nameof(PaneIssues));
        }
        if (!rows.SequenceEqual(IssueRows))
        {
            IssueRows = rows;
            foreach (var n in new[] { nameof(IssueRows), nameof(ShownIssueRows), nameof(HasIssueRows), nameof(HasRowDetails),
                nameof(HasMoreIssueRows), nameof(MoreIssueRows) }) Raise(n);
        }
        if (numbers.Count == 0 || numbers.SequenceEqual(_issuesAsked)) return;
        _issuesAsked = numbers;
        if (numbers.Any(n => !_issueInfo.ContainsKey(n))) _ = ReadIssuesAsync();
    }

    /// <summary>Reads the titles off the UI thread; GitHub's answers are shared and kept by <see cref="GitHubIssues"/>.</summary>
    internal async Task ReadIssuesAsync()
    {
        if (!_owner.Issues.HasToken || WorkedIssues.Count == 0) return;
        if (_issuesReading) { _issuesAgain = true; return; }
        _issuesReading = true;
        try
        {
            do
            {
                _issuesAgain = false;
                var generation = _issuesGeneration;
                var numbers = WorkedIssues;
                var found = new Dictionary<int, RepositoryIssue>();
                var pulls = new HashSet<int>();
                var repository = await Task.Run(_owner.RepositoryLookup(this));
                if (repository is not null && (await _owner.Issues.OpenAsync(repository)).Issues is { } open)
                {
                    var lookups = 0;
                    foreach (var number in numbers)
                    {
                        if (open.Open.FirstOrDefault(i => i.Number == number) is { } issue) found[number] = issue;
                        else if (lookups++ < MaxIssueLookups)
                        {
                            var (other, problem) = await _owner.Issues.IssueAsync(repository, number);
                            if (other is null && problem == IssuesProblem.None) pulls.Add(number);
                            // Without an answer the last known title stays; one GitHub refuses, or a pull request, does not show.
                            if ((other ?? (problem is IssuesProblem.Offline or IssuesProblem.Quota ? _issueInfo.GetValueOrDefault(number) : null)) is { } known) found[number] = known;
                        }
                    }
                }
                if (generation != _issuesGeneration) { _issuesAgain = true; continue; }
                (_issueInfo, _issueRepository, _pullRequests) = (found, repository ?? "", pulls);
                UpdateIssueRows();
            }
            while (_issuesAgain && _owner.Issues.HasToken && WorkedIssues.Count > 0);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { /* The tab shows its count as before; the next tick tries again. */ }
        finally { _issuesReading = false; }
    }

    /// <summary>Another token, or none: titles read with the old one do not stay.</summary>
    internal void ForgetIssues()
    {
        _issuesGeneration++;
        (_issueInfo, _issuesAsked, _pullRequests) = ([], [], []);
        UpdateIssueRows();
    }

    /// <summary>Screenshots and tests: known issues without GitHub.</summary>
    internal void SetSampleIssues(string repository, IEnumerable<RepositoryIssue> issues)
    {
        (_issueInfo, _issueRepository) = (issues.ToDictionary(i => i.Number), repository);
        UpdateIssueRows();
    }
}

public sealed partial class MainViewModel
{
    /// <summary>Every 30 seconds: the tabs' issues are read again (#790), from GitHub at most every two minutes per repository and only with a token.</summary>
    internal Task RefreshTabIssuesAsync() => _disposed || !Issues.HasToken ? Task.CompletedTask
        : Task.WhenAll(Tabs.Where(t => t.WorkedIssues.Count > 0).Select(t => t.ReadIssuesAsync()).ToList());
}
