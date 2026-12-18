using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary><see cref="Later"/> saves a choice without restarting; only the Agent and Model picker offers it, for a tab that still starts.</summary>
public enum RestartChoice { Cancel, Now, Later }

/// <summary>
/// Asks before a changed tab is restarted while its CLI works on a turn (or when that cannot be told):
/// now (the turn is interrupted) or not at all (#619: there is no wait for an idle CLI).
/// </summary>
public partial class ConfirmRestartWindow : ZoomableWindow
{
    // Required by the XAML previewer.
    public ConfirmRestartWindow() : this(new TabViewModel(new TabConfig(), new MainViewModel(new AppConfig()), 0)) { }

    public ConfirmRestartWindow(TabViewModel tab)
    {
        var name = tab.Name.Trim();
        // A one-shot run is busy until it exits; its activity is not a turn that can be told.
        var known = tab.Activity is Activity.Busy or Activity.Working && !StartCommands.RunsOnce(tab.LaunchedAs);
        Heading = Loc.Format("restartConfirm.heading", name);
        Body = Loc.Get(known ? "restartConfirm.busy" : "restartConfirm.unknown");
        Detail = tab.RestartTip;
        InitializeDialog();
    }

    internal ConfirmRestartWindow(TabViewModel tab, TabConfig next, bool askContext)
    {
        ShowLater = tab.IsStarting;
        var known = tab.Activity is Activity.Busy or Activity.Working && !StartCommands.RunsOnce(tab.LaunchedAs);
        Heading = Loc.Format(ShowLater ? "agentPicker.restart.startingHeading" : "agentPicker.restart.heading", tab.Name.Trim());
        Body = Loc.Get(ShowLater ? "agentPicker.restart.starting" : tab.Activity == Activity.Idle ? "agentPicker.restart.idle" : known ? "restartConfirm.busy" : "restartConfirm.unknown");
        var modelText = TerminalViewModel.ModelOf(next.Llm, next.Model, next.Effort);
        Detail = Loc.Format("agentPicker.draft", Loc.Display("llm", next.Llm) + (next.Account.Length > 0 ? " · " + (Accounts.Find(tab.Owner.AccountsFor(next.Llm), next.Llm, next.Account)?.Name ?? next.Account) : ""), modelText.Length > 0 ? modelText : next.Model);
        ShowContext = askContext;
        InitializeDialog();
    }

    /// <summary>One question for several busy changed tabs ("Restart all").</summary>
    public ConfirmRestartWindow(IReadOnlyList<TabViewModel> tabs)
    {
        var known = tabs.All(t => t.Activity is Activity.Busy or Activity.Working && !StartCommands.RunsOnce(t.LaunchedAs));
        Heading = Loc.FormatCount("restartConfirm.headingMany", tabs.Count);
        Body = Loc.FormatCount(known ? "restartConfirm.busyMany" : "restartConfirm.unknownMany", tabs.Count);
        Detail = string.Join(", ", tabs.Select(t => t.Name.Trim()));
        InitializeDialog();
    }

    private void InitializeDialog()
    {
        DataContext = this;
        InitializeComponent();
        Opened += (_, _) => CancelRestart.Focus();
    }

    public string Heading { get; }
    public string Body { get; }
    public string Detail { get; }
    public bool ShowContext { get; }
    public bool ShowLater { get; }
    public bool SendContext { get; set; } = true;

    private void OnNow(object? sender, RoutedEventArgs e) => Close(RestartChoice.Now);
    private void OnLater(object? sender, RoutedEventArgs e) => Close(RestartChoice.Later);
    private void OnCancel(object? sender, RoutedEventArgs e) => Close(RestartChoice.Cancel);
}
