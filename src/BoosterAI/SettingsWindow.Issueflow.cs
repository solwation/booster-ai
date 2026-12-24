using Avalonia.Interactivity;

namespace BoosterAI;

public partial class SettingsWindow
{
    private IssueflowCredentials? _issueflow;

    private void ConfigureIssueflow(IssueflowCredentials credentials)
    {
        _issueflow = credentials;
        credentials.StatusChanged += RefreshIssueflow;
        IssueflowToken.TextChanged += (_, _) => RefreshIssueflow();
        // Enter runs Save's check (#747); an empty box does nothing, also while Save reads "try again".
        IssueflowToken.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            e.Handled = true;
            if (IssueflowSave.IsEnabled && !string.IsNullOrWhiteSpace(IssueflowToken.Text)) OnSaveIssueflowToken(IssueflowSave, e);
        };
        Closed += (_, _) =>
        {
            credentials.StatusChanged -= RefreshIssueflow;
            IssueflowToken.Text = null;
        };
        RefreshIssueflow();
    }

    private void RefreshIssueflow()
    {
        var credentials = _issueflow!;
        var checking = credentials.Status == IssueflowStatus.Checking;
        var entered = !string.IsNullOrWhiteSpace(IssueflowToken.Text);
        var retry = !entered && !credentials.IsValidated &&
            (credentials.HasSavedToken || credentials.Status == IssueflowStatus.StorageError);
        IssueflowToken.IsEnabled = !checking;
        IssueflowSave.Content = Loc.Get(retry ? "issueflow.settings.retry" : "issueflow.settings.save");
        IssueflowSave.IsEnabled = !checking && (entered || retry);
        IssueflowRemove.IsVisible = credentials.HasSavedToken;
        IssueflowRemove.IsEnabled = !checking;
        var message = Loc.Get(credentials.Status switch
        {
            IssueflowStatus.Checking => "issueflow.settings.checking",
            IssueflowStatus.Valid => "issueflow.settings.valid",
            IssueflowStatus.Invalid => "issueflow.settings.invalid",
            IssueflowStatus.Unavailable => "issueflow.settings.unavailable",
            IssueflowStatus.StorageError => "issueflow.settings.storageError",
            _ => "issueflow.settings.empty"
        });
        if (credentials.IsValidated && !checking && credentials.Status != IssueflowStatus.Valid)
            message += " " + Loc.Get("issueflow.settings.kept");
        IssueflowState.Text = message;
    }

    private async void OnSaveIssueflowToken(object? sender, RoutedEventArgs e)
    {
        var entered = IssueflowToken.Text?.Trim();
        IssueflowToken.Text = null;
        await _issueflow!.CheckAsync(string.IsNullOrEmpty(entered) ? null : entered);
    }

    private void OnRemoveIssueflowToken(object? sender, RoutedEventArgs e)
    {
        IssueflowToken.Text = null;
        _issueflow!.Remove();
    }

    private void OnCreateIssueflowToken(object? sender, RoutedEventArgs e) =>
        LinkFailedWindow.OpenLink(this, "https://github.com/settings/personal-access-tokens/new");
}
