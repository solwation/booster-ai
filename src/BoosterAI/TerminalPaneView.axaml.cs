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
/// One interactive terminal pane (#399): hosts a <see cref="TerminalViewModel"/> and <see cref="TerminalCanvas"/> with a compact header
/// (status dot, colour stripe, tab picker/title, compact agent/account/model menu, ↻, mini usage meters, ⋮ menu and 1-line channel
/// status), per-pane questions and per-pane paste notice. Driven by <see cref="TerminalView"/>'s single shared timer. Since #438 the
/// 1-pane view is one such pane too (<see cref="IsSingle"/>), so both modes share the same header under the view's own title row.
/// </summary>
public partial class TerminalPaneView : UserControl
{
    private const double CompactChoicesCutoff = 760;
    private TerminalViewModel? _model;
    private bool _switching;
    private bool _picking;
    private Size _sized;
    private string? _asking;

    public TerminalPaneView()
    {
        InitializeComponent();
        Focusable = true;
        Canvas.CloseRequested += () => CloseRequested?.Invoke();
        ActualThemeVariantChanged += (_, _) => Canvas.RefreshPalette();
        SizeChanged += (_, e) => ArrangeChoices(e.NewSize.Width);
        AddHandler(PointerPressedEvent, OnPanePointerPressed, RoutingStrategies.Tunnel);
        GotFocus += (_, _) => FocusRequested?.Invoke(this);
        Questions.Answered += () => { QuestionButton.Flyout?.Hide(); Dispatcher.UIThread.Post(FocusTerminal); };
        Questions.Emptied += () => { QuestionButton.Flyout?.Hide(); if (KeyboardInMessagesOrNowhere()) FocusTerminal(); };
        Messages.AddHandler(KeyDownEvent, OnMessagesKey, RoutingStrategies.Tunnel);
        ZoomableWindow? OwnerWindow() => TopLevel.GetTopLevel(this) as ZoomableWindow;
        ZoomableWindow.ForwardZoomKeys(AgentMenuPanel, OwnerWindow);
        ZoomableWindow.ForwardZoomKeys(ModelMenuPanel, OwnerWindow);
        WireChoiceList(AgentList, () => { if (AgentList.SelectedItem is AgentChoice choice) Pick(choice, null); });
        WireChoiceList(ModelList, () => { if (ModelList.SelectedItem is string choice) Pick(null, choice); });
        ZoomableWindow.ForwardZoomKeys(ContextQuestion, OwnerWindow);
        ZoomableWindow.ForwardZoomKeys(Messages, OwnerWindow);
        void ForwardF1(InputElement popupContent, Action closeOther) =>
            popupContent.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Handled) return;
                if (e.Key == Key.F1 && (e.KeyModifiers & ~KeyModifiers.Meta) == KeyModifiers.None)
                {
                    e.Handled = true;
                    closeOther();
                    ShortcutsRequested?.Invoke();
                }
            }, RoutingStrategies.Tunnel);
        ForwardF1(AgentMenuPanel, () => AgentButton.Flyout?.Hide());
        ForwardF1(ModelMenuPanel, () => ModelButton.Flyout?.Hide());
        ForwardF1(ContextQuestion, () => FlyoutBase.GetAttachedFlyout(MoreButton)?.Hide());
        ForwardF1(Messages, () => QuestionButton.Flyout?.Hide());
    }

    internal int PaneIndex { get; set; }

    /// <summary>
    /// #438: the only pane of the 1-pane view. Its tab picker lists the running tabs only (no *Empty pane* entry or inactive tabs, since a
    /// pick switches the view's tab), with the 1-pane tooltip naming Ctrl+PgUp/PgDn, and it never shows the multi-pane focus frame.
    /// </summary>
    internal bool IsSingle
    {
        get => _single;
        set
        {
            _single = value;
            PaneFrame.Classes.Set("single", value);
            ToolTip.SetTip(TabSwitch, Loc.Get(value ? "terminal.switch.tip" : "terminal.pane.switch.tip"));
            NoMirrorBody.Text = Loc.Get(value ? "terminal.nomirror.body" : "terminal.pane.nomirror.body");
            if (value) IsPaneFocused = false;
        }
    }
    private bool _single;

    /// <summary>#532: this pane temporarily fills the whole pane grid: its header ends with a cross and its ⋮ menu offers to restore the layout.</summary>
    internal bool IsMaximized
    {
        get => RestoreLayoutButton.IsVisible;
        set
        {
            RestoreLayoutButton.IsVisible = value;
            var text = Loc.Get(value ? "terminal.pane.restore" : "terminal.pane.maximize");
            var tip = Loc.Get(value ? "terminal.pane.restore.tip" : "terminal.pane.maximize.tip");
            MaximizeItem.Header = text;
            AutomationProperties.SetName(MaximizeItem, text);
            AutomationProperties.SetHelpText(MaximizeItem, tip);
            ToolTip.SetTip(MaximizeItem, tip);
        }
    }
    internal TerminalViewModel? Model => _model;
    internal TerminalCanvas TerminalCanvas => Canvas;

    internal bool IsPaneFocused
    {
        get => PaneFrame.Classes.Contains("focused");
        set => PaneFrame.Classes.Set("focused", value && !_single);
    }

    internal event Action<TerminalPaneView>? FocusRequested;
    internal event Action<TerminalPaneView, TabViewModel>? SwitchRequested;
    internal event Action<TerminalPaneView>? ClearRequested;
    internal event Action<int, PaneShell, bool>? ShellRequested;
    internal event Action<TerminalPaneView, TabViewModel>? StartInactiveRequested;
    internal event Action<TerminalPaneView>? TabsRefreshRequested;
    internal event Action<TerminalPaneView, TabViewModel>? ChangeRequested;
    internal event Action<TerminalPaneView, TabViewModel>? RestartRequested;
    /// <summary>#433: the ⋮ menu's Stäng av, handled as an untick of the tab's checkbox on the main page.</summary>
    internal event Action<TerminalPaneView, TabViewModel>? TurnOffRequested;
    internal event Action<TerminalPaneView, TabViewModel>? OpenInTerminalRequested;
    internal event Action? CloseRequested;
    /// <summary>
    /// #482: the header's status dot (resource history: true) or usage meters (false) were clicked or activated with Enter/Space: the
    /// window opens the usage detail page for the tab as from the main page, with the button and the way it was activated to return to.
    /// </summary>
    internal event Action<TerminalPaneView, TabViewModel, StatusPeekButton, NavigationMethod, bool>? UsageRequested;
    internal event Action? ShortcutsRequested;
    /// <summary>#532: the ⋮ menu's Maximera / Återställ layouten, or the maximized pane's cross.</summary>
    internal event Action<TerminalPaneView>? MaximizeRequested;

    /// <summary>Binds this pane to <paramref name="model"/> (or null for an empty pane) with active and optional inactive tabs in its picker.</summary>
    internal void Show(TerminalViewModel? model, IReadOnlyList<TabViewModel> tabs, IReadOnlyList<TabViewModel>? inactiveTabs = null)
    {
        AgentButton.Flyout?.Hide(); ModelButton.Flyout?.Hide();
        _model = model;
        QuestionButton.Flyout?.Hide();
        DataContext = model;
        Canvas.Model = model;
        _sized = default;
        var hasModel = model is not null;
        TitleColor.IsVisible = model?.Tab is not null;
        ChoiceControls.IsVisible = model?.Tab is not null;
        AgentButton.IsVisible = ModelButton.IsVisible = model?.Tab is not null;
        // #532: a shell pane in a multi-pane layout has the ⋮ menu too, with Maximera only.
        var hasTab = model?.Tab is not null;
        MoreButton.IsVisible = hasTab || model?.IsShell == true && !_single;
        ClearItem.IsVisible = CompactItem.IsVisible = TurnOffItem.IsVisible = hasTab;
        MaximizeItem.IsVisible = !_single;
        AgentSeparator.IsVisible = hasTab;
        MaximizeSeparator.IsVisible = hasTab && !_single;
        UsageSlot.IsVisible = model?.Tab is not null;
        EmptyState.IsVisible = !hasModel;
        // #406: quiet at rest when a tab is shown (only its name appears beside the colour stripe); empty panes keep the frame visible so the picker stands out.
        TabSwitch.Classes.Set("quiet", hasModel);
        _picking = true;
        try
        {
            ShellSwitch.ItemsSource = model?.IsShell == true ? PaneShellSession.Choices : null;
            ShellSwitch.SelectedItem = model?.Shell;
        }
        finally { _picking = false; }
        UpdateTabs(tabs, inactiveTabs);
        if (model is not null)
        {
            AutomationProperties.SetName(Canvas, Loc.Format("terminal.name", model.Title));
            Canvas.RefreshPalette();
        }
    }

    internal void UpdateTabs(IReadOnlyList<TabViewModel> tabs, IReadOnlyList<TabViewModel>? inactiveTabs = null)
    {
        _switching = true;
        try
        {
            var choices = _single ? PaneTabChoice.BuildChoices(tabs, [], includeEmpty: false) : PaneTabChoice.BuildChoices(tabs, inactiveTabs ?? []);
            TabSwitch.ItemsSource = choices;
            TabSwitch.SelectedItem = _model?.Tab is { } current ? choices.FirstOrDefault(c => c.Tab == current)
                : _model?.IsShell == true ? choices.First(c => c.IsShell) : null;
        }
        finally { _switching = false; }
    }

    /// <summary>Driven by <see cref="TerminalView"/>'s single shared timer.</summary>
    internal void Tick(PlayBudget? budget = null)
    {
        if (_model is not { } model) return;
        if (model.OwnsSize && Canvas.Bounds.Size is { Width: > 0, Height: > 0 } size && size != _sized)
        {
            _sized = size;
            var (cols, rows) = Canvas.GridSize(size);
            model.ViewSize(cols, rows);
        }
        model.RefreshContext();
        Canvas.Tick(budget);
    }

    internal void ResendSize() => _sized = default;

    internal void RefreshPalette() => Canvas.RefreshPalette();

    internal void FocusTerminal()
    {
        if (!(Canvas.IsEffectivelyVisible && Canvas.Focus(NavigationMethod.Pointer))) Focus(NavigationMethod.Pointer);
    }

    internal void FocusQuestion()
    {
        if (_model?.Tab is not { HasTerminalQuestions: true } || QuestionButton.Flyout is not { } flyout) return;
        if (flyout.IsOpen) QueueQuestionFocus();
        else flyout.ShowAt(QuestionButton);
    }

    private void OnQuestionFlyoutOpening(object? sender, EventArgs e)
    {
        // A flyout can have a separate popup root. Use the pane's tab even when the host does not inherit it.
        Questions.DataContext = _model?.Tab;
    }

    private void OnQuestionFlyoutOpened(object? sender, EventArgs e) => QueueQuestionFocus();

    private void QueueQuestionFocus() => Dispatcher.UIThread.Post(() =>
    {
        if (QuestionButton.Flyout is { IsOpen: true }) Questions.FocusContent();
    }, DispatcherPriority.Loaded);

    private void OnQuestionFlyoutClosed(object? sender, EventArgs e)
    {
        Questions.DataContext = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (QuestionButton.Flyout is not { IsOpen: true }) FocusTerminal();
        });
    }

    private void OnPanePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        FocusRequested?.Invoke(this);
        // Clicking non-interactive pane chrome (empty placeholder, padding) focuses this pane's terminal; header buttons and questions keep their own focus.
        if (e.Source is Visual v && !IsInteractiveSubtree(v))
            Dispatcher.UIThread.Post(FocusTerminal);
    }

    private bool IsInteractiveSubtree(Visual v) =>
        ReferenceEquals(v, Canvas) || Canvas.IsVisualAncestorOf(v)
        || ReferenceEquals(v, TabSwitch) || TabSwitch.IsVisualAncestorOf(v)
        || ReferenceEquals(v, AgentButton) || AgentButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, ShellSwitch) || ShellSwitch.IsVisualAncestorOf(v)
        || ReferenceEquals(v, ShellRestart) || ShellRestart.IsVisualAncestorOf(v)
        || ReferenceEquals(v, RestartButton) || RestartButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, MoreButton) || MoreButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, RestoreLayoutButton) || RestoreLayoutButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, StatusDotHost) || StatusDotHost.IsVisualAncestorOf(v)
        || ReferenceEquals(v, UsageCell) || UsageCell.IsVisualAncestorOf(v)
        || ReferenceEquals(v, QuestionButton) || QuestionButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, OpenInTerminal) || OpenInTerminal.IsVisualAncestorOf(v);

    private void OnTabSwitchOpened(object? sender, EventArgs e) => TabsRefreshRequested?.Invoke(this);

    private void OnSwitch(object? sender, SelectionChangedEventArgs e)
    {
        if (_switching || TabSwitch.SelectedItem is not PaneTabChoice choice || !choice.IsSelectable) return;
        if (choice.IsShell)
        {
            if (_model?.IsShell != true) ShellRequested?.Invoke(PaneIndex, PaneShellSession.Choices[0], false);
            return;
        }
        if (choice.IsEmpty)
        {
            if (_model is null)
            {
                _switching = true;
                try { TabSwitch.SelectedItem = null; }
                finally { _switching = false; }
                return;
            }
            ClearRequested?.Invoke(this);
            return;
        }
        if (choice.IsInactive && choice.Tab is { } inactive)
        {
            StartInactiveRequested?.Invoke(this, inactive);
            return;
        }
        if (choice.Tab is { } tab && tab != _model?.Tab)
            SwitchRequested?.Invoke(this, tab);
    }

    /// <summary>#432: the status dot's tooltip (the row's status popup content) fits the window, as the usage tooltip does.</summary>
    private void OnStatusTipOpening(object? sender, CancelRoutedEventArgs e)
    {
        if (sender is Control target && ToolTip.GetTip(target) is ToolTip { Content: StatusPeekView view } && TopLevel.GetTopLevel(this) is { } top)
            view.MaxHeight = Math.Max(100, top.ClientSize.Height - 48);
    }

    private void OnUsageTipOpening(object? sender, CancelRoutedEventArgs e)
    {
        if (ToolTip.GetTip(UsageCell) is ToolTip { Content: StatusPeekView view } && TopLevel.GetTopLevel(this) is { } top)
            view.MaxHeight = Math.Max(100, top.ClientSize.Height - 48);
    }

    private void OnUsagePeek(object? sender, RoutedEventArgs e)
    {
        if (sender is not StatusPeekButton { DataContext: TabViewModel tab } target) return;
        ToolTip.SetIsOpen(target, false);
        UsageRequested?.Invoke(this, tab, target, target.ActivatedByKeyboard ? NavigationMethod.Tab : NavigationMethod.Pointer,
            !target.Classes.Contains("usage-cell"));
    }

    private void OnMessagesKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        QuestionButton.Flyout?.Hide();
        FocusTerminal();
    }

    private bool KeyboardInMessagesOrNowhere() =>
        TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() switch
        {
            null => true,
            Visual focused => ReferenceEquals(focused, Messages) || Messages.IsVisualAncestorOf(focused) || focused is Control { IsEffectivelyVisible: false },
            _ => false,
        };

    /// <summary>
    /// #433: the ⋮ menu's items are not in the visual tree until the menu opens, so they would only get the view model then; they carry
    /// it all the time (enable state, labels, tooltips and names stay current for automation and tests).
    /// </summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        ClearItem.DataContext = DataContext;
        CompactItem.DataContext = DataContext;
        TurnOffItem.DataContext = DataContext;
    }

    /// <summary>#433: opens the ⋮ More actions menu (Rensa, Sammanfatta, Stäng av) with the keyboard on its first enabled item.</summary>
    internal void OpenMoreMenu()
    {
        if (!MoreButton.IsEffectivelyVisible) return;
        MoreButton.Flyout?.ShowAt(MoreButton);
    }

    /// <summary>#433: Alt+Down opens the ⋮ menu, as it opens a dropdown (Enter and Space click the button, which opens it too).</summary>
    private void OnMoreKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && e.KeyModifiers == KeyModifiers.Alt)
        {
            e.Handled = true;
            OpenMoreMenu();
        }
    }

    private void OnTurnOff(object? sender, RoutedEventArgs e)
    {
        if (_model?.Tab is { } tab) TurnOffRequested?.Invoke(this, tab);
    }

    private void OnMaximize(object? sender, RoutedEventArgs e) => MaximizeRequested?.Invoke(this);

    private void OnToggleBoost(object? sender, RoutedEventArgs e) => _model?.Tab?.ToggleBoost();
    private void OnClear(object? sender, RoutedEventArgs e) => ClickContext(ContextCommand.ClearKind);
    private void OnCompact(object? sender, RoutedEventArgs e) => ClickContext(ContextCommand.CompactKind);

    internal TerminalViewModel.ContextClick ClickContext(string kind)
    {
        if (_model is not { } model) return TerminalViewModel.ContextClick.Blocked;
        var click = model.Click(kind);
        if (click == TerminalViewModel.ContextClick.Ask) AskContext(model, kind);
        else Dispatcher.UIThread.Post(FocusTerminal);
        return click;
    }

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
        // #433: the question opens below the ⋮ button once its menu has closed (a click on a menu item closes it).
        MoreButton.Flyout?.Hide();
        FlyoutBase.GetAttachedFlyout(MoreButton)?.ShowAt(MoreButton);
        Dispatcher.UIThread.Post(() => ContextPrimary.Focus(NavigationMethod.Tab));
    }

    private void OnContextPrimary(object? sender, RoutedEventArgs e) => AnswerContext(ContextCommand.Choice.WhenIdle);
    private void OnContextNow(object? sender, RoutedEventArgs e) => AnswerContext(ContextCommand.Choice.Now);
    private void OnContextCancel(object? sender, RoutedEventArgs e) => AnswerContext(ContextCommand.Choice.Cancel);

    internal bool AnswerContext(ContextCommand.Choice choice)
    {
        FlyoutBase.GetAttachedFlyout(MoreButton)?.Hide();
        var kind = _asking;
        _asking = null;
        var done = kind is not null && _model is { } model && model.Answer(kind, choice);
        Dispatcher.UIThread.Post(FocusTerminal);
        return done;
    }

    internal void OpenAgentMenu()
    {
        if (_model?.IsShell == true)
        {
            ShellSwitch.IsDropDownOpen = true;
            return;
        }
        if (_model?.Tab is null) return;
        ModelButton.Flyout?.Hide();
        AgentButton.Flyout?.ShowAt(AgentButton);
    }

    private void OnAgentMenuOpening(object? sender, EventArgs e)
    {
        if (_model?.Tab is not { } tab) return;
        _picking = true;
        try
        {
            AgentList.SetCurrentValue(ListBox.SelectedItemProperty, tab.SelectedAgentChoice);
        }
        finally { _picking = false; }
        Dispatcher.UIThread.Post(() => (AgentList.SelectedItem is { } item ? AgentList.ContainerFromItem(item) as Control : null)?.Focus(NavigationMethod.Tab));
    }

    private void OnAgentMenuOpened(object? sender, EventArgs e) => AgentButton.Classes.Set("open", true);
    private void OnAgentMenuClosed(object? sender, EventArgs e) => AgentButton.Classes.Set("open", false);

    private void ArrangeChoices(double width)
    {
        var compact = width > 0 && width < CompactChoicesCutoff;
        Grid.SetRow(ChoiceControls, compact ? 1 : 0);
        Grid.SetColumn(ChoiceControls, compact ? 0 : 3);
        Grid.SetColumnSpan(ChoiceControls, compact ? 8 : 1);
        ChoiceControls.Margin = compact ? new Thickness(0, 5, 0, 0) : default;
        ChoiceControls.ColumnDefinitions = new ColumnDefinitions(compact ? "*,*,Auto" : "Auto,Auto,Auto");
        AgentButton.HorizontalAlignment = ModelButton.HorizontalAlignment = compact ? Avalonia.Layout.HorizontalAlignment.Stretch : Avalonia.Layout.HorizontalAlignment.Left;
        AgentButton.MaxWidth = compact ? double.PositiveInfinity : 210;
        ModelButton.MaxWidth = compact ? double.PositiveInfinity : 175;
    }

    /// <summary>Arrow navigation is provisional. Only a pointer release on an item or Enter commits a change.</summary>
    private void WireChoiceList(ListBox list, Action commit)
    {
        list.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (_picking || e.InitialPressMouseButton != MouseButton.Left) return;
            var source = e.Source as Visual;
            var item = source as ListBoxItem ?? source?.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
            if (item is null || !list.GetVisualDescendants().Contains(item)) return;
            e.Handled = true; commit();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
            e.Handled = true; commit();
        }, RoutingStrategies.Tunnel);
    }

    internal void OpenModelMenu()
    {
        if (_model?.Tab is not { IsAi: true }) return;
        AgentButton.Flyout?.Hide();
        ModelButton.Flyout?.ShowAt(ModelButton);
    }

    private void OnModelMenuOpening(object? sender, EventArgs e)
    {
        if (_model?.Tab is not { } tab) return;
        _picking = true;
        try
        {
            var models = tab.IsAi ? tab.Models : [];
            ModelList.ItemsSource = models;
            ModelList.SelectedItem = models.FirstOrDefault(m => string.Equals(m, tab.Model, StringComparison.OrdinalIgnoreCase));
            CustomModel.Text = tab.Model;
        }
        finally { _picking = false; }
        Dispatcher.UIThread.Post(() => (ModelList.SelectedItem is { } item ? ModelList.ContainerFromItem(item) as Control : CustomModel)?.Focus(NavigationMethod.Tab));
    }
    private void OnModelMenuOpened(object? sender, EventArgs e) => ModelButton.Classes.Set("open", true);
    private void OnModelMenuClosed(object? sender, EventArgs e) => ModelButton.Classes.Set("open", false);
    private void OnCustomModelChanged(object? sender, TextChangedEventArgs e)
    {
        if (ApplyModel is not null) ApplyModel.IsEnabled = !string.IsNullOrWhiteSpace(CustomModel.Text);
    }
    private void OnCustomModelKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) { e.Handled = true; ApplyCustomModel(); }
    }
    private void OnApplyModel(object? sender, RoutedEventArgs e) => ApplyCustomModel();
    internal bool ApplyCustomModel() => !string.IsNullOrWhiteSpace(CustomModel.Text) && Pick(null, CustomModel.Text.Trim());

    internal bool Pick(AgentChoice? agent, string? model)
    {
        AgentButton.Flyout?.Hide(); ModelButton.Flyout?.Hide();
        if (_model?.Tab is not { } tab) return false;
        var before = (tab.Llm, tab.Account, tab.Model);
        if (agent is not null) tab.SelectedAgentChoice = agent;
        else if (model is not null) tab.Model = model;
        var changed = before != (tab.Llm, tab.Account, tab.Model) && tab.IsChanged;
        // The window restores terminal focus after its restart and handover questions close.
        if (changed) ChangeRequested?.Invoke(this, tab);
        else Dispatcher.UIThread.Post(FocusTerminal);
        return changed;
    }

    private void OnShellPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (!_picking && _model?.Shell is { } current && ShellSwitch.SelectedItem is PaneShell shell && current != shell)
            ShellRequested?.Invoke(PaneIndex, shell, false);
    }

    private void OnRestart(object? sender, RoutedEventArgs e)
    {
        if (_model?.Shell is { } shell) ShellRequested?.Invoke(PaneIndex, shell, true);
        else if (_model?.Tab is { } tab) RestartRequested?.Invoke(this, tab);
    }

    private void OnOpenInTerminal(object? sender, RoutedEventArgs e)
    {
        if (_model?.Tab is { } tab) OpenInTerminalRequested?.Invoke(this, tab);
    }
}

/// <summary>
/// One entry in a multi-pane terminal's tab picker (#416): an active tab, an "Empty pane" choice,
/// a non-selectable visual divider, or an inactive tab that ticks and starts when picked.
/// </summary>
public sealed class PaneTabChoice
{
    public enum Kind { Active, Shell, Empty, Divider, Inactive }

    public Kind ItemKind { get; init; }
    public TabViewModel? Tab { get; init; }
    public string Name { get; init; } = "";
    public Avalonia.Media.IBrush ColorBrush { get; init; } = Avalonia.Media.Brushes.Transparent;
    public bool IsTab => Tab is not null;
    public bool IsActive => ItemKind == Kind.Active;
    public bool IsShell => ItemKind == Kind.Shell;
    public bool IsSpecial => IsShell || IsEmpty;
    public bool IsEmpty => ItemKind == Kind.Empty;
    public bool IsDivider => ItemKind == Kind.Divider;
    public bool IsInactive => ItemKind == Kind.Inactive;
    public bool IsSelectable => ItemKind != Kind.Divider;
    public double ItemOpacity => IsInactive ? 0.55 : 1.0;
    public double StripeOpacity => IsInactive ? 0.45 : 1.0;

    /// <summary>
    /// The entry <paramref name="step"/> places from what the pane shows (#543), round and round: the running tabs, the terminal and the empty
    /// pane in the picker's order, never an inactive tab. <paramref name="tab"/> and <paramref name="shell"/> say what it shows; neither is an empty pane.
    /// </summary>
    public static PaneTabChoice? Step(IReadOnlyList<PaneTabChoice> choices, TabViewModel? tab, bool shell, int step)
    {
        var round = choices.Where(c => c.IsActive || c.IsSpecial).ToList();
        if (round.Count == 0) return null;
        var at = round.FindIndex(c => tab is not null ? c.Tab == tab : shell ? c.IsShell : c.IsEmpty);
        if (at < 0) return step > 0 ? round[0] : round[^1];
        return round[((at + step) % round.Count + round.Count) % round.Count];
    }

    /// <summary>The picker's entries; <paramref name="includeEmpty"/> false (the 1-pane view, #438) leaves out *Empty pane*.</summary>
    public static IReadOnlyList<PaneTabChoice> BuildChoices(IReadOnlyList<TabViewModel> activeTabs, IReadOnlyList<TabViewModel> inactiveTabs, bool includeEmpty = true)
    {
        var list = new List<PaneTabChoice>(activeTabs.Count + inactiveTabs.Count + 2);
        foreach (var tab in activeTabs)
            list.Add(new PaneTabChoice { ItemKind = Kind.Active, Tab = tab, Name = tab.Name, ColorBrush = tab.GroupColorBrush });
        list.Add(new PaneTabChoice { ItemKind = Kind.Shell, Name = Loc.Get("terminal.pane.shell") });
        if (includeEmpty) list.Add(new PaneTabChoice { ItemKind = Kind.Empty, Name = Loc.Get("terminal.pane.empty.pick") });
        if (inactiveTabs.Count > 0)
        {
            list.Add(new PaneTabChoice { ItemKind = Kind.Divider });
            foreach (var tab in inactiveTabs)
                list.Add(new PaneTabChoice { ItemKind = Kind.Inactive, Tab = tab, Name = tab.Name, ColorBrush = tab.GroupColorBrush });
        }
        return list;
    }
}
