using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// The embedded terminal view (#367) inside the main window. Its timer (about 30 times a second while it shows, as often as the
/// system allows for a second after a key, #385) plays the mirror
/// and, while the view owns the CLI's size, sends the size that fits whenever the view's size changed. It raises
/// <see cref="BackRequested"/> for Tillbaka and Ctrl+Shift+W (Esc goes to the agent), <see cref="SwitchRequested"/> for another tab
/// from the switcher, <see cref="StepRequested"/> for the previous or next tab's shortcut (<see cref="TerminalInput.TabStep"/>, #380),
/// which never reaches the agent, and <see cref="OpenInTerminalRequested"/> for a tab without a mirror.
/// </summary>
public partial class TerminalView : UserControl
{
    /// <summary>The timer's pace: <see cref="Normal"/>, and <see cref="Fast"/> while <see cref="TerminalViewModel.Typing"/> (#385).</summary>
    internal static readonly TimeSpan Normal = TimeSpan.FromMilliseconds(33), Fast = TimeSpan.FromMilliseconds(10);
    private readonly DispatcherTimer _timer = new() { Interval = Normal };
    private TerminalViewModel? _shown;
    private bool _switching;
    private Size _sized;
    private bool _picking;

    public TerminalView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Tick();
        Canvas.CloseRequested += () => BackRequested?.Invoke();
        ActualThemeVariantChanged += (_, _) => Canvas.RefreshPalette();
        // The view keeps the keyboard when the tab shows no terminal, so the tab shortcut still works there.
        Focusable = true;
        AddHandler(KeyDownEvent, OnTabKey, RoutingStrategies.Tunnel);
        // #386: an answered question gives the keyboard back to the terminal, as does Esc in the question; a question that went
        // away (answered elsewhere, or stale) while it had the keyboard does too.
        Questions.Answered += () => Dispatcher.UIThread.Post(FocusTerminal);
        Questions.Emptied += () => { if (KeyboardInMessagesOrNowhere()) FocusTerminal(); };
        Messages.AddHandler(KeyDownEvent, OnMessagesKey, RoutingStrategies.Tunnel);
    }

    internal event Action? BackRequested;
    internal event Action<TabViewModel>? SwitchRequested;
    /// <summary>The previous (-1) or next (+1) tab with a terminal was asked for by its shortcut.</summary>
    internal event Action<int>? StepRequested;
    internal event Action<TabViewModel>? OpenInTerminalRequested;
    /// <summary>
    /// The header's menu changed the tab's agent, account or model (#394), already set on the tab as the main window's boxes set it:
    /// the owner restarts it as the row's restart button does (<c>MainWindow.RestartTabAsync</c>), then gives the keyboard back.
    /// </summary>
    internal event Action<TabViewModel>? ChangeRequested;

    internal TerminalCanvas TerminalCanvas => Canvas;

    /// <summary>Shows <paramref name="model"/> with <paramref name="tabs"/> in the switcher; null stops the view.</summary>
    internal void Show(TerminalViewModel? model, IReadOnlyList<TabViewModel> tabs)
    {
        if (_shown is not null) _shown.Input -= OnInput;
        _shown = model;
        if (model is not null) model.Input += OnInput;
        _timer.Interval = Normal;
        DataContext = model;
        Canvas.Model = model;
        _switching = true;
        TabSwitch.ItemsSource = tabs;
        TabSwitch.SelectedItem = model?.Tab;
        _switching = false;
        _sized = default;
        if (model is null) { _timer.Stop(); return; }
        AutomationProperties.SetName(Canvas, Loc.Format("terminal.name", model.Title));
        Canvas.RefreshPalette();
        _timer.Start();
        Tick();
    }

    /// <summary>One step of the view's timer: the size while the view owns it, then the mirror (tests call it directly).</summary>
    internal void Tick()
    {
        if (DataContext is not TerminalViewModel model) return;
        if (_timer.Interval == Fast && !model.Typing) _timer.Interval = Normal;
        if (model.OwnsSize && Canvas.Bounds.Size is { Width: > 0, Height: > 0 } size && size != _sized)
        {
            _sized = size;
            var (cols, rows) = Canvas.GridSize(size);
            model.ViewSize(cols, rows);
        }
        model.RefreshContext();
        Canvas.Tick();
    }

    /// <summary>A key or paste went out: poll fast until its echo had time to come back (the interval restarts the timer).</summary>
    private void OnInput()
    {
        if (_timer.IsEnabled && _timer.Interval != Fast) _timer.Interval = Fast;
    }

    /// <summary>Whether the timer runs at the typing pace (tests).</summary>
    internal bool FastPace => _timer.Interval == Fast;

    /// <summary>The view owns the size again (WSL hidden): the next tick sends the size that fits.</summary>
    internal void ResendSize() => _sized = default;

    private void OnBack(object? sender, RoutedEventArgs e) => BackRequested?.Invoke();

    /// <summary>The usage tooltip (#381) fits the window, as the row's popup does (MainWindow.OnStatusTipOpening).</summary>
    private void OnUsageTipOpening(object? sender, CancelRoutedEventArgs e)
    {
        if (ToolTip.GetTip(UsageCell) is ToolTip { Content: StatusPeekView view } && TopLevel.GetTopLevel(this) is { } top)
            view.MaxHeight = Math.Max(100, top.ClientSize.Height - 48);
    }

    private void OnSwitch(object? sender, SelectionChangedEventArgs e)
    {
        if (_switching || TabSwitch.SelectedItem is not TabViewModel tab || tab == (DataContext as TerminalViewModel)?.Tab) return;
        SwitchRequested?.Invoke(tab);
    }

    /// <summary>Takes the tab shortcut before the terminal (or any other control in the view) sees it.</summary>
    private void OnTabKey(object? sender, KeyEventArgs e)
    {
        // Ctrl+Shift+A opens the agent and model menu (#394); the terminal would otherwise take every key.
        if (DataContext is TerminalViewModel && e.Key == Key.A && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            OpenAgentMenu();
            return;
        }
        if (DataContext is not TerminalViewModel || TerminalInput.TabStep(e.Key, e.KeyModifiers) is not (not 0 and var step)) return;
        e.Handled = true;
        StepRequested?.Invoke(step);
    }

    /// <summary>The keyboard goes to the shown question's first answer control (a notification's click, #386); else it stays.</summary>
    internal void FocusQuestion()
    {
        if (Questions.IsEffectivelyVisible) Questions.FocusContent();
    }

    private void OnMessagesKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        FocusTerminal();
    }

    /// <summary>The keyboard is in the status or question under the terminal, or on nothing (its control went away with the question).</summary>
    private bool KeyboardInMessagesOrNowhere() =>
        TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() switch
        {
            null => true,
            Visual focused => ReferenceEquals(focused, Messages) || Messages.IsVisualAncestorOf(focused) || focused is Control { IsEffectivelyVisible: false },
            _ => false,
        };

    private void OnClear(object? sender, RoutedEventArgs e) => ClickContext(ContextCommand.ClearKind);

    private void OnCompact(object? sender, RoutedEventArgs e) => ClickContext(ContextCommand.CompactKind);

    /// <summary>The kind the open question is about (#398).</summary>
    private string? _asking;

    /// <summary>
    /// A click on Rensa or Sammanfatta (#390, #398): sent at once on an idle tab (Sammanfatta), a wait of that kind cancelled, or the
    /// question shown below the clicked half. The keyboard goes back to the terminal unless the question opened.
    /// </summary>
    internal TerminalViewModel.ContextClick ClickContext(string kind)
    {
        if (DataContext is not TerminalViewModel model) return TerminalViewModel.ContextClick.Blocked;
        var click = model.Click(kind);
        if (click == TerminalViewModel.ContextClick.Ask) AskContext(model, kind);
        else Dispatcher.UIThread.Post(FocusTerminal);
        return click;
    }

    /// <summary>Opens the question for <paramref name="kind"/>: Rensa's confirmation on an idle tab, else wait, now or cancel.</summary>
    internal void AskContext(TerminalViewModel model, string kind)
    {
        _asking = kind;
        var idle = model.ContextIdle;
        ContextQuestionText.Text = model.Question(kind);
        ContextNow.IsVisible = !idle;
        var primary = idle ? Loc.Get("terminal.clear.yes") : Loc.Get("terminal.ctx.wait");
        ContextPrimary.Content = primary;
        AutomationProperties.SetName(ContextPrimary, primary);
        ToolTip.SetTip(ContextPrimary, idle ? null : Loc.Get("terminal.ctx.wait.tip"));
        var anchor = kind == ContextCommand.ClearKind ? ClearButton : CompactButton;
        FlyoutBase.GetAttachedFlyout(ContextButtons)?.ShowAt(anchor);
        // The default answer (wait until idle, or Rensa's confirmation) has the keyboard: Enter takes it, Esc closes the question.
        Dispatcher.UIThread.Post(() => ContextPrimary.Focus(NavigationMethod.Tab));
    }

    private void OnContextPrimary(object? sender, RoutedEventArgs e) => AnswerContext(ContextCommand.Choice.WhenIdle);
    private void OnContextNow(object? sender, RoutedEventArgs e) => AnswerContext(ContextCommand.Choice.Now);
    private void OnContextCancel(object? sender, RoutedEventArgs e) => AnswerContext(ContextCommand.Choice.Cancel);

    /// <summary>
    /// The answer to the open question; the keyboard goes back to the terminal, also when nothing was sent. The primary button is
    /// "Vänta tills ledig" on a busy tab and Rensa's confirmation on an idle one, which <see cref="TerminalViewModel.Answer"/> sends at once.
    /// </summary>
    internal bool AnswerContext(ContextCommand.Choice choice)
    {
        FlyoutBase.GetAttachedFlyout(ContextButtons)?.Hide();
        var kind = _asking;
        _asking = null;
        var done = kind is not null && DataContext is TerminalViewModel model && model.Answer(kind, choice);
        Dispatcher.UIThread.Post(FocusTerminal);
        return done;
    }

    /// <summary>Shows the header's menu (#394) as a click on the button does; <see cref="OnAgentMenuOpening"/> fills it.</summary>
    internal void OpenAgentMenu()
    {
        if (DataContext is not TerminalViewModel { Tab: not null }) return;
        AgentButton.Flyout?.ShowAt(AgentButton);
    }

    /// <summary>
    /// Fills the menu whichever way it opens (click, Ctrl+Shift+A, Enter on the button): the tab's agent choices (the Agent box's) and models
    /// (the Modell box's), the current ones chosen. Filling is no pick, and the keyboard goes into the current agent's entry.
    /// </summary>
    private void OnAgentMenuOpening(object? sender, EventArgs e)
    {
        if (DataContext is not TerminalViewModel { Tab: { } tab }) return;
        _picking = true;
        try
        {
            AgentList.ItemsSource = tab.AgentChoices;
            AgentList.SelectedItem = tab.SelectedAgentChoice;
            var models = tab.IsAi ? tab.Models : [];
            ModelList.ItemsSource = models;
            ModelList.SelectedItem = models.FirstOrDefault(m => string.Equals(m, tab.Model, StringComparison.OrdinalIgnoreCase));
            ModelSection.IsVisible = models.Count > 0;
        }
        finally { _picking = false; }
        Dispatcher.UIThread.Post(() => (AgentList.SelectedItem is { } item ? AgentList.ContainerFromItem(item) as Control : null)?.Focus(NavigationMethod.Tab));
    }

    private void OnAgentPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (!_picking && AgentList.SelectedItem is AgentChoice choice) Pick(choice, null);
    }

    private void OnModelPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (!_picking && ModelList.SelectedItem is string model) Pick(null, model);
    }

    /// <summary>
    /// A pick in the header's menu (#394): sets what the main window's boxes set (<see cref="TabViewModel.SelectedAgentChoice"/>,
    /// which resets the model as the row does, or <see cref="TabViewModel.Model"/>), then asks the owner to restart the tab like the row's
    /// restart button and gives the keyboard back to the terminal. Returns whether the tab changed.
    /// </summary>
    internal bool Pick(AgentChoice? agent, string? model)
    {
        AgentButton.Flyout?.Hide();
        if ((DataContext as TerminalViewModel)?.Tab is not { } tab) return false;
        if (agent is not null) tab.SelectedAgentChoice = agent;
        else if (model is not null) tab.Model = model;
        var changed = tab.IsChanged;
        if (changed) ChangeRequested?.Invoke(tab);
        Dispatcher.UIThread.Post(FocusTerminal);
        return changed;
    }

    private void OnOpenInTerminal(object? sender, RoutedEventArgs e)
    {
        if ((DataContext as TerminalViewModel)?.Tab is { } tab) OpenInTerminalRequested?.Invoke(tab);
    }

    /// <summary>
    /// The keyboard goes to the terminal when the view opens or switches tab; the back button can still be reached with the mouse.
    /// A tab that shows no terminal gives it to the view itself.
    /// </summary>
    internal void FocusTerminal()
    {
        if (!(Canvas.IsEffectivelyVisible && Canvas.Focus(NavigationMethod.Pointer))) Focus(NavigationMethod.Pointer);
    }
}
