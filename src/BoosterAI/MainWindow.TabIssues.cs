using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>The issues under each tab (#790): a click opens the issue as the issue list does; "+2 more" opens that list.</summary>
public partial class MainWindow
{
    /// <summary>Tests replace these: Issueflow's own window, else GitHub in the browser.</summary>
    internal Action<IssueflowPopup>? ShowIssuePopup { get; set; }
    internal Func<string, bool>? OpenIssueLink { get; set; }
    internal Func<bool> CanShowIssueflow { get; set; } = () => IssueflowView.CanShow;

    private void OnTabIssue(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabIssueRow row)
            IssueListWindow.OpenIssue(this, row.Repository, row.Number, row.Title, "issue", CanShowIssueflow(), ShowIssuePopup ?? (popup => IssueflowPopupWindow.Show(popup, this)), OpenIssueLink);
    }

    private void OnTabMessages(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabViewModel tab) new TabMessagesWindow(new(_vm, tab)) { ZoomState = _vm.WindowZoom }.Show(this);
    }

    private void OnMoreTabIssues(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabViewModel tab) IssueListWindow.Show(this, _vm, tab);
    }
}
