using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary><see cref="Later"/> saves a choice without restarting; only the Agent and Model picker offers it, for a tab that still starts.</summary>
public enum RestartChoice { Cancel, Now, WhenIdle, Later }

/// <summary>
/// Asks before a changed tab is restarted while its CLI works on a turn (or when that cannot be told):
/// now (the turn is interrupted), when it is idle (only when idle can be detected), or not at all.
/// </summary>
public partial class ConfirmRestartWindow : ZoomableWindow
{
    // Required by the XAML previewer.
    public ConfirmRestartWindow() : this(new TabViewModel(new TabConfig(), new MainViewModel(new AppConfig()), 0)) { }

    public ConfirmRestartWindow(TabViewModel tab)
    {
        var name = tab.Name.Trim();
        // A one-shot run is busy until it exits, so waiting for idle would never restart it.
        CanWait = tab.Activity is Activity.Busy or Activity.Working && !StartCommands.RunsOnce(tab.LaunchedAs);
        Heading = Loc.Format("restartConfirm.heading", name);
        Body = Loc.Get(CanWait ? "restartConfirm.busy" : "restartConfirm.unknown");
        Detail = tab.RestartTip;
        InitializeDialog();
    }

    internal ConfirmRestartWindow(TabViewModel tab, TabConfig next, bool askContext)
    {
        ShowLater = tab.IsStarting;
        CanWait = ShowLater || tab.Activity is Activity.Busy or Activity.Working && !StartCommands.RunsOnce(tab.LaunchedAs);
        Heading = Loc.Format(ShowLater ? "agentPicker.restart.startingHeading" : "agentPicker.restart.heading", tab.Name.Trim());
        Body = Loc.Get(ShowLater ? "agentPicker.restart.starting" : tab.Activity == Activity.Idle ? "agentPicker.restart.idle" : CanWait ? "restartConfirm.busy" : "restartConfirm.unknown");
        var modelText = TerminalViewModel.ModelOf(next.Llm, next.Model, next.Effort);
        Detail = Loc.Format("agentPicker.draft", Loc.Display("llm", next.Llm) + (next.Account.Length > 0 ? " · " + (Accounts.Find(tab.Owner.AccountsFor(next.Llm), next.Llm, next.Account)?.Name ?? next.Account) : ""), modelText.Length > 0 ? modelText : next.Model);
        ShowContext = askContext;
        InitializeDialog();
    }

    /// <summary>One question for several busy changed tabs ("Restart all"); waiting is offered when each can wait.</summary>
    public ConfirmRestartWindow(IReadOnlyList<TabViewModel> tabs)
    {
        CanWait = tabs.All(t => t.Activity is Activity.Busy or Activity.Working && !StartCommands.RunsOnce(t.LaunchedAs));
        Heading = Loc.Format("restartConfirm.headingMany", tabs.Count);
        Body = Loc.Get(CanWait ? "restartConfirm.busyMany" : "restartConfirm.unknownMany");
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
    public bool CanWait { get; }
    public bool ShowContext { get; }
    public bool ShowLater { get; }
    public bool SendContext { get; set; } = true;

    private void OnNow(object? sender, RoutedEventArgs e) => Close(RestartChoice.Now);
    private void OnWhenIdle(object? sender, RoutedEventArgs e) => Close(RestartChoice.WhenIdle);
    private void OnLater(object? sender, RoutedEventArgs e) => Close(RestartChoice.Later);
    private void OnCancel(object? sender, RoutedEventArgs e) => Close(RestartChoice.Cancel);
}
