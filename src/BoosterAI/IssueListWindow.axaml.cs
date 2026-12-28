using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>
/// A tab's issues and their latest comments (#769). <b>Open</b> and <b>Comments</b> show the issue in Issueflow's own popup pages (#756), or
/// on GitHub where Issueflow cannot show. One window per tab; Escape closes it.
/// </summary>
public partial class IssueListWindow : ZoomableWindow
{
    private static readonly Dictionary<TabViewModel, IssueListWindow> Windows = [];
    private readonly CancellationTokenSource _closing = new();

    public IssueListWindow() : this(new IssueListViewModel(new GitHubIssues(new HttpClient(), () => null), "", () => null, () => [], () => DateTimeOffset.UtcNow)) { }

    internal IssueListWindow(IssueListViewModel vm)
    {
        ViewModel = vm;
        ShowPopup = popup => IssueflowPopupWindow.Show(popup, this);
        DataContext = vm;
        InitializeComponent();
        Closed += (_, _) => _closing.Cancel();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
            e.Handled = true;
            Close();
        };
    }

    internal IssueListViewModel ViewModel { get; }
    /// <summary>The reading under way, or the last one; tests await it.</summary>
    internal Task Loading { get; private set; } = Task.CompletedTask;

    /// <summary>Opens a page over this list (#778): the dashboard address and title. Tests replace it.</summary>
    internal Action<IssueflowPopup> ShowPopup { get; set; }
    internal Func<string, bool>? OpenLink { get; set; }
    internal Func<bool> CanShowIssueflow { get; set; } = () => IssueflowView.CanShow;

    /// <summary>Shows the issues of <paramref name="tab"/> over <paramref name="owner"/>; an open list for the tab comes forward and is read again.</summary>
    internal static IssueListWindow Show(Window owner, MainViewModel vm, TabViewModel tab)
    {
        if (Windows.TryGetValue(tab, out var open))
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
        }
        else
        {
            open = Windows[tab] = new IssueListWindow(new IssueListViewModel(vm, tab));
            open.Closed += (_, _) => Windows.Remove(tab);
            open.Show(owner);
        }
        open.Load();
        return open;
    }

    /// <summary>Another token, or none: open lists show only what it may read.</summary>
    internal static void ReloadOpen()
    {
        foreach (var window in Windows.Values.ToList()) window.Load();
    }

    private void Load() => Loading = ViewModel.LoadAsync(_closing.Token);

    private void OnRefresh(object? sender, RoutedEventArgs e) => Load();
    private void OnOpenIssue(object? sender, RoutedEventArgs e) => Open(sender, "issue");
    private void OnOpenComments(object? sender, RoutedEventArgs e) => Open(sender, "comments");

    private void Open(object? sender, string view)
    {
        if ((sender as Control)?.DataContext is not IssueRowViewModel row) return;
        OpenIssue(this, row.Repository, row.Issue.Number, row.Title, view, CanShowIssueflow(), ShowPopup, OpenLink);
    }

    /// <summary>An issue's page ("issue" or "comments") in Issueflow's own window over <paramref name="owner"/>, or on GitHub.</summary>
    internal static void OpenIssue(Window owner, string repository, int number, string title, string view, bool issueflow, Action<IssueflowPopup> popup, Func<string, bool>? link)
    {
        var id = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (issueflow) popup(new(IssueflowSession.Dashboard + $"#popup/{view}/{repository}/{id}", "#" + id + " " + title, IssueflowSession.PopupWidth, IssueflowSession.PopupHeight));
        else LinkFailedWindow.OpenLink(owner, $"https://github.com/{repository}/issues/{id}", link);
    }
}
