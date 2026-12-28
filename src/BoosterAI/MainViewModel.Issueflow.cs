namespace BoosterAI;

/// <summary>
/// What BoosterAI and Issueflow know together (#765): the dashboard's notifications (#766), the GitHub repository each tab works in and
/// its issues and comments (#767). All of it needs the token validated for Issueflow, and none of it is saved.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Reads issues with Issueflow's token; tests replace it.</summary>
    internal GitHubIssues Issues { get; set; } = new(GitHubIssues.CreateHttp(), () => IssueflowCredentials.Current.ValidatedToken);
    /// <summary>The repository of a folder (file access, off the UI thread); tests replace it.</summary>
    internal Func<string, Func<string, string?>, string?> FindRepository { get; set; } = GitRepository.Find;

    /// <summary>The notifications kept for the AI summary, oldest first.</summary>
    internal IReadOnlyList<IssueflowNotice> RecentIssueflowNotices => _issueflowNotices;
    private readonly List<IssueflowNotice> _issueflowNotices = [];
    internal const int MaxIssueflowNotices = 50;

    /// <summary>Settings → General → Issueflow: BoosterAI loads the dashboard in the background and shows its notifications.</summary>
    public bool IssueflowNotices
    {
        get => _cfg.IssueflowNotices;
        set
        {
            if (_cfg.IssueflowNotices == value) return;
            _cfg.IssueflowNotices = value;
            if (!value) _issueflowNotices.Clear();
            Raise();
            IssueflowNoticesChanged?.Invoke();
        }
    }
    /// <summary>The setting changed: the app loads the dashboard, or leaves it to its pane.</summary>
    internal event Action? IssueflowNoticesChanged;

    /// <summary>A token for Issueflow can only be saved on Windows, so the choices that need one show there (and in screenshots).</summary>
    public static bool IssueflowAvailable => OperatingSystem.IsWindows() || Screenshot.Active;

    /// <summary>Settings → AI assistance: the AI summary also gets the tabs' issues, their comments and Issueflow's notifications (#768).</summary>
    public bool AssistantMonitorIssues
    {
        get => _cfg.AssistantMonitorIssues;
        set { if (_cfg.AssistantMonitorIssues == value) return; _cfg.AssistantMonitorIssues = value; Raise(); }
    }

    /// <summary>
    /// A notification from the dashboard (#766). It shows as a desktop notification also while BoosterAI is visible, since no part of
    /// the main window tells it, and may start a new AI summary. The same event (tag) is taken once.
    /// </summary>
    internal void ReceiveIssueflowNotice(IssueflowNotice notice)
    {
        if (!_cfg.IssueflowNotices || _disposed) return;
        if (notice.Tag.Length > 0 && _issueflowNotices.Any(n => n.Tag == notice.Tag)) return;
        _issueflowNotices.Add(notice);
        if (_issueflowNotices.Count > MaxIssueflowNotices) _issueflowNotices.RemoveAt(0);
        if (_cfg.Notifications) ShowNotification(notice.Title, notice.Body, false);
        if (_cfg.AssistantMonitorIssues) MonitorEvent();
    }

    /// <summary>Another token, or none: nothing read or received with the old one stays.</summary>
    internal void IssueflowAccountChanged()
    {
        _issueflowNotices.Clear();
        foreach (var tab in Tabs) tab.ForgetIssues();
        _ = Issues.ClearAsync();
    }

    /// <summary>
    /// Finds the repository <paramref name="tab"/> works in, off the UI thread. For running tabs only: reading a stopped WSL
    /// distribution's files would start it.
    /// </summary>
    internal Func<string?> RepositoryLookup(TabViewModel tab)
    {
        var (distro, home, find) = (_cfg.WslDistro, _wslHome, FindRepository);
        var folder = PathMapping.ToLocalPath(tab.Directory, distro, home);
        return () => folder is null ? null : find(folder, path => PathMapping.ToLocalPath(path, distro, home));
    }
}
