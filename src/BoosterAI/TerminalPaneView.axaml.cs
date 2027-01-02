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
    private const double NarrowUsageCutoff = 560;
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
        SizeChanged += (_, e) => PaneFrame.Classes.Set("narrow", e.NewSize.Width > 0 && e.NewSize.Width < NarrowUsageCutoff);
        AddHandler(PointerPressedEvent, OnPanePointerPressed, RoutingStrategies.Tunnel);
        GotFocus += (_, _) => FocusRequested?.Invoke(this);
        if (MoreButton.Flyout is MenuFlyout moreMenu) moreMenu.Opening += (_, _) => FillMoveItem();
        ZoomableWindow? OwnerWindow() => TopLevel.GetTopLevel(this) as ZoomableWindow;
        ZoomableWindow.ForwardZoomKeys(ContextQuestion, OwnerWindow);
        ContextQuestion.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Handled || e.Key != Key.F1 || (e.KeyModifiers & ~KeyModifiers.Meta) != KeyModifiers.None) return;
            e.Handled = true;
            FlyoutBase.GetAttachedFlyout(MoreButton)?.Hide();
            ShortcutsRequested?.Invoke();
        }, RoutingStrategies.Tunnel);
    }

    internal int PaneIndex { get; set; }
    internal bool IssueflowEnabled { get; set; }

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
            RefreshMirrorFallback();
            if (value) IsPaneFocused = false;
        }
    }
    private bool _single;

    private void RefreshMirrorFallback()
    {
        var windowless = _model?.Tab?.Track?.Headless == true;
        OpenInTerminal.IsVisible = !windowless;
        NoMirrorBody.Text = Loc.Get(windowless ? "terminal.nomirror.windowless"
            : _single ? "terminal.nomirror.body" : "terminal.pane.nomirror.body");
    }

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
    internal event Action<int>? StatisticsRequested;
    internal event Action<int>? WebpageRequested;
    internal event Action<int>? IssueflowRequested;
    internal event Action<int, PaneShell, bool>? ShellRequested;
    internal event Action<TerminalPaneView, TabViewModel>? StartInactiveRequested;
    internal event Action<TerminalPaneView>? TabsRefreshRequested;
    internal event Action<TerminalPaneView, TabViewModel>? PickerRequested;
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

    /// <summary>#616: the drag handle was pressed with the left button: the view starts the drag with the pointer event.</summary>
    internal event Action<TerminalPaneView, PointerPressedEventArgs>? DragRequested;
    /// <summary>#616: the pane asks to swap places with pane <c>target</c> (the Flytta till menu, or Alt+Left/Right on the handle).</summary>
    internal event Action<TerminalPaneView, int>? MoveRequested;
    /// <summary>#616: the other panes a move can go to, as (pane index, label); set by the view, read when the ⋮ menu opens.</summary>
    internal Func<TerminalPaneView, IReadOnlyList<(int Index, string Label)>>? MoveTargets { get; set; }

    /// <summary>#616: the drag handle shown (multi-pane layouts), also deciding whether the Flytta till entry exists.</summary>
    internal bool CanMove
    {
        get => MoveItem.IsVisible;
        set
        {
            MoveItem.IsVisible = value;
            UpdateGrip();
        }
    }

    /// <summary>#772: another BoosterAI window is open, so the handle shows also with one pane, to drag the pane there.</summary>
    internal bool CanDragToOtherWindow
    {
        get => _canDragToOtherWindow;
        set
        {
            _canDragToOtherWindow = value;
            UpdateGrip();
        }
    }
    private bool _canDragToOtherWindow;

    private void UpdateGrip()
    {
        PaneGrip.IsVisible = MoveItem.IsVisible || _canDragToOtherWindow;
        UpdateTitleColor();
    }

    /// <summary>#761: the ⋮ menu offers Öppna i eget fönster for what the pane shows (also Issueflow and Statistics, #773); set before <see cref="Show"/>.</summary>
    internal bool CanDetach { get; set; }
    internal event Action<TerminalPaneView>? DetachRequested;
    internal MenuItem DetachMenuItem => DetachItem;
    /// <summary>#771: what the menu can open in its own window can also be dragged out of this one.</summary>
    internal bool CanLeaveWindow => DetachItem.IsVisible;
    /// <summary>#772: what the pane shows can be dropped on a pane of another BoosterAI window (also Issueflow and Statistics, #773).</summary>
    internal bool CanChangeWindow => MainWindow.CanChangeWindow(_model);

    private void OnDetach(object? sender, RoutedEventArgs e) => DetachRequested?.Invoke(this);

    /// <summary>#649: the colour stripe shows for a tab only without the drag handle, which then carries the tab's colour itself.</summary>
    internal static bool ShowsColorStripe(bool hasTab, bool gripShown) => hasTab && !gripShown;

    private void UpdateTitleColor() => TitleColor.IsVisible = ShowsColorStripe(_model?.Tab is not null, PaneGrip.IsVisible);

    /// <summary>#616: this pane is being dragged (dimmed).</summary>
    internal bool IsDragSource
    {
        get => PaneFrame.Classes.Contains("drag-source");
        set
        {
            PaneFrame.Classes.Set("drag-source", value);
            DragShade.IsVisible = value;
            UpdateIssueflowCover();
        }
    }

    /// <summary>#616: another pane is dragged over this one: it is framed, with the label saying what the drop does. Null hides it.</summary>
    internal void ShowDropTarget(string? text)
    {
        DropOverlay.IsVisible = text is not null;
        DropText.Text = text;
        UpdateIssueflowCover();
    }

    /// <summary>#781: a question or the update window is drawn over all panes.</summary>
    internal bool IsUnderPopup
    {
        get => _isUnderPopup;
        set
        {
            _isUnderPopup = value;
            UpdateIssueflowCover();
        }
    }
    private bool _isUnderPopup;

    /// <summary>
    /// The Issueflow page's native window would cover the drag's shade and frame (#773) and a popup over the panes (#781): it hides
    /// while any of them shows.
    /// </summary>
    private void UpdateIssueflowCover()
    {
        if (WebpageHost.Child is WebpageView page) page.Covered = DragShade.IsVisible || DropOverlay.IsVisible || _isUnderPopup;
        if (IssueflowHost.Child is IssueflowView view) view.Covered = DragShade.IsVisible || DropOverlay.IsVisible || _isUnderPopup;
    }

    /// <summary>The Issueflow page is hidden for a drag over this pane (#773) or a popup over the panes (#781).</summary>
    internal bool IsIssueflowCovered => IssueflowHost.Child is IssueflowView { Covered: true };

    internal bool IsDropTargetShown => DropOverlay.IsVisible;
    internal string? DropTargetText => DropOverlay.IsVisible ? DropText.Text : null;
    internal Border GripControl => PaneGrip;
    internal Border GripFillControl => GripFill;
    internal Border TitleColorControl => TitleColor;
    internal MenuItem MoveMenuItem => MoveItem;

    private void OnGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(PaneGrip).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        FocusRequested?.Invoke(this);
        DragRequested?.Invoke(this, e);
    }

    private void OnGripKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Left or Key.Right)) return;
        e.Handled = true;
        MoveRequested?.Invoke(this, PaneIndex + (e.Key == Key.Right ? 1 : -1));
    }

    /// <summary>Builds the Flytta till entries: one per other pane, naming what it shows.</summary>
    private void FillMoveItem()
    {
        var items = new List<MenuItem>();
        foreach (var (index, label) in MoveTargets?.Invoke(this) ?? [])
        {
            var item = new MenuItem { Header = label };
            AutomationProperties.SetName(item, label);
            var target = index;
            item.Click += (_, _) => MoveRequested?.Invoke(this, target);
            items.Add(item);
        }
        MoveItem.ItemsSource = items;
        MoveItem.IsEnabled = items.Count > 0;
    }

    /// <summary>Binds this pane to <paramref name="model"/> (or null for an empty pane) with active and optional inactive tabs in its picker.</summary>
    internal void Show(TerminalViewModel? model, IReadOnlyList<TabViewModel> tabs, IReadOnlyList<TabViewModel>? inactiveTabs = null)
    {
        _model = model;
        RefreshMirrorFallback();
        DataContext = model;
        Canvas.Model = model?.IsUtility == true ? null : model;
        StatisticsHost.Content = model?.Statistics;
        StatisticsHost.IsVisible = model?.IsStatistics == true;
        if (model?.Webpage is { } state)
        {
            WebpageHost.Child ??= new WebpageView(state);
            UpdateIssueflowCover();
        }
        else WebpageHost.Child = null;
        if (model?.IsIssueflow == true)
        {
            IssueflowHost.Child ??= new IssueflowView();
            UpdateIssueflowCover();
        }
        else IssueflowHost.Child = null;
        _sized = default;
        var hasModel = model is not null;
        UpdateTitleColor();
        AgentButton.IsVisible = model?.Tab is not null;
        // #532: a shell pane in a multi-pane layout has the ⋮ menu too, with Maximera only.
        var hasTab = model?.Tab is not null;
        // #761: and Öppna i eget fönster, also with one pane; #773: for Issueflow and Statistics too.
        var detach = CanDetach && hasModel;
        MoreButton.IsVisible = hasTab || hasModel && !_single || detach;
        DetachItem.IsVisible = detach;
        ClearItem.IsVisible = CompactItem.IsVisible = TurnOffItem.IsVisible = hasTab;
        MaximizeItem.IsVisible = !_single;
        AgentSeparator.IsVisible = hasTab;
        MaximizeSeparator.IsVisible = hasTab && (!_single || detach);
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
            var choices = PaneTabChoice.BuildChoices(tabs, _single ? [] : inactiveTabs ?? [],
                includeEmpty: !_single, issueflowEnabled: IssueflowEnabled, retained: _single ? _model : null);
            TabSwitch.ItemsSource = choices;
            TabSwitch.SelectedItem = _model is null ? null : choices.FirstOrDefault(c => c.Matches(_model));
        }
        finally { _switching = false; }
    }

    /// <summary>Driven by <see cref="TerminalView"/>'s single shared timer.</summary>
    internal void Tick(PlayBudget? budget = null)
    {
        if (_model is not { IsUtility: false } model) return;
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

    internal event Action<TerminalPaneView>? QuestionRequested;
    /// <summary>The header's AI badge (#679): show AI monitoring's summary.</summary>
    internal event Action? MonitorRequested;

    /// <summary>#769: an issue number was clicked: show the tab's issues.</summary>
    internal event Action<TabViewModel>? IssuesRequested;

    private void OnIssues(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Model?.Tab is { } tab) IssuesRequested?.Invoke(tab);
    }

    private void OnMonitorBadge(object? sender, RoutedEventArgs e) => MonitorRequested?.Invoke();

    internal Button MonitorBadgeButton => MonitorBadge;

    private void OnQuestion(object? sender, RoutedEventArgs e) => QuestionRequested?.Invoke(this);

    private void OnPanePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        FocusRequested?.Invoke(this);
        // Clicking non-interactive pane chrome (empty placeholder, padding) focuses this pane's terminal; header buttons, the drag handle (#631) and questions keep their own focus.
        if (e.Source is Visual v && !IsInteractiveSubtree(v))
            Dispatcher.UIThread.Post(FocusTerminal);
    }

    private bool IsInteractiveSubtree(Visual v) =>
        ReferenceEquals(v, Canvas) || Canvas.IsVisualAncestorOf(v)
        || ReferenceEquals(v, WebpageHost) || WebpageHost.IsVisualAncestorOf(v)
        || ReferenceEquals(v, IssueflowHost) || IssueflowHost.IsVisualAncestorOf(v)
        || ReferenceEquals(v, StatisticsHost) || StatisticsHost.IsVisualAncestorOf(v)
        || ReferenceEquals(v, PaneGrip) || PaneGrip.IsVisualAncestorOf(v)
        || ReferenceEquals(v, PaneTitle) || PaneTitle.IsVisualAncestorOf(v)
        || ReferenceEquals(v, AgentButton) || AgentButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, ShellSwitch) || ShellSwitch.IsVisualAncestorOf(v)
        || ReferenceEquals(v, ShellRestart) || ShellRestart.IsVisualAncestorOf(v)
        || ReferenceEquals(v, RestartButton) || RestartButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, MoreButton) || MoreButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, RestoreLayoutButton) || RestoreLayoutButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, StopBoostButton) || StopBoostButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, StatusDotHost) || StatusDotHost.IsVisualAncestorOf(v)
        || ReferenceEquals(v, UsageCell) || UsageCell.IsVisualAncestorOf(v)
        || ReferenceEquals(v, QuestionButton) || QuestionButton.IsVisualAncestorOf(v)
        || ReferenceEquals(v, MonitorBadge) || MonitorBadge.IsVisualAncestorOf(v)
        || ReferenceEquals(v, OpenInTerminal) || OpenInTerminal.IsVisualAncestorOf(v);

    private void OnTabSwitchOpened(object? sender, EventArgs e) => TabsRefreshRequested?.Invoke(this);

    private void OnSwitch(object? sender, SelectionChangedEventArgs e)
    {
        if (_switching || TabSwitch.SelectedItem is not PaneTabChoice choice || !choice.IsSelectable) return;
        if (choice.IsStatistics)
        {
            if (_model?.IsStatistics != true) StatisticsRequested?.Invoke(PaneIndex);
            return;
        }
        if (choice.IsWebpage)
        {
            if (_model?.IsWebpage != true) WebpageRequested?.Invoke(PaneIndex);
            return;
        }
        if (choice.IsIssueflow)
        {
            if (_model?.IsIssueflow != true) IssueflowRequested?.Invoke(PaneIndex);
            return;
        }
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

    private void OnMaximize(object? sender, RoutedEventArgs e) => RequestMaximize();

    /// <summary>Maximize this pane or restore the layout, as the ⋮ menu's item does (#532); also Ctrl+Shift+Enter in Issueflow (#755).</summary>
    internal void RequestMaximize() => MaximizeRequested?.Invoke(this);

    private void OnStopBoost(object? sender, RoutedEventArgs e) => _model?.Tab?.StopBoost();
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

    private void OnAgentPicker(object? sender, RoutedEventArgs e) => OpenAgentMenu();
    internal void OpenAgentMenu()
    {
        if (_model?.IsShell == true) { ShellSwitch.IsDropDownOpen = true; return; }
        if (_model?.Tab is { } tab) PickerRequested?.Invoke(this, tab);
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
/// One entry in a multi-pane terminal's tab picker (#416): an active tab, a terminal, empty pane, statistics, Issueflow,
/// a non-selectable visual divider, or an inactive tab that ticks and starts when picked.
/// </summary>
public sealed class PaneTabChoice
{
    public enum Kind { Active, Shell, Empty, Statistics, Issueflow, Webpage, Divider, Inactive }

    public Kind ItemKind { get; init; }
    public TabViewModel? Tab { get; init; }
    public string Name { get; init; } = "";
    public Avalonia.Media.IBrush ColorBrush { get; init; } = Avalonia.Media.Brushes.Transparent;
    public bool IsTab => Tab is not null;
    public bool IsActive => ItemKind == Kind.Active;
    public bool IsShell => ItemKind == Kind.Shell;
    public bool IsStatistics => ItemKind == Kind.Statistics;
    public bool IsWebpage => ItemKind == Kind.Webpage;
    public bool IsIssueflow => ItemKind == Kind.Issueflow;
    public bool IsSpecial => IsShell || IsEmpty || IsStatistics || IsIssueflow || IsWebpage;
    public bool IsEmpty => ItemKind == Kind.Empty;
    public bool IsDivider => ItemKind == Kind.Divider;
    public bool IsInactive => ItemKind == Kind.Inactive;
    public bool IsSelectable => ItemKind != Kind.Divider;
    public double ItemOpacity => IsInactive ? 0.55 : 1.0;
    public double StripeOpacity => IsInactive ? 0.45 : 1.0;

    internal static Kind KindOf(TerminalViewModel? model) => model switch
    {
        null => Kind.Empty,
        { IsShell: true } => Kind.Shell,
        { IsStatistics: true } => Kind.Statistics,
        { IsWebpage: true } => Kind.Webpage,
        { IsIssueflow: true } => Kind.Issueflow,
        _ => Kind.Active,
    };

    internal bool Matches(TerminalViewModel? model) => IsTab ? Tab == model?.Tab : ItemKind == KindOf(model);

    /// <summary>
    /// The entry <paramref name="step"/> places from what the pane shows (#543), round and round: the running tabs, the terminal and special panes
    /// in the picker's order, never an inactive tab.
    /// </summary>
    public static PaneTabChoice? Step(IReadOnlyList<PaneTabChoice> choices, TerminalViewModel? current, int step)
    {
        var round = choices.Where(c => c.IsActive || c.IsSpecial).ToList();
        if (round.Count == 0) return null;
        var at = round.FindIndex(c => c.Matches(current));
        if (at < 0) return step > 0 ? round[0] : round[^1];
        return round[((at + step) % round.Count + round.Count) % round.Count];
    }

    /// <summary>The picker's entries; <paramref name="includeEmpty"/> false (the 1-pane view, #438) leaves out *Empty pane*.</summary>
    public static IReadOnlyList<PaneTabChoice> BuildChoices(IReadOnlyList<TabViewModel> activeTabs, IReadOnlyList<TabViewModel> inactiveTabs, bool includeEmpty = true,
        bool issueflowEnabled = false, TerminalViewModel? retained = null)
    {
        var list = new List<PaneTabChoice>(activeTabs.Count + inactiveTabs.Count + 2);
        foreach (var tab in activeTabs)
            list.Add(new PaneTabChoice { ItemKind = Kind.Active, Tab = tab, Name = tab.Name, ColorBrush = tab.GroupColorBrush });
        list.Add(new PaneTabChoice { ItemKind = Kind.Shell, Name = Loc.Get("terminal.pane.shell") });
        if (includeEmpty) list.Add(new PaneTabChoice { ItemKind = Kind.Empty, Name = Loc.Get("terminal.pane.empty.pick") });
        // A focused utility pane can become the only pane when the window shrinks.
        if (includeEmpty || retained?.IsStatistics == true)
            list.Add(new PaneTabChoice { ItemKind = Kind.Statistics, Name = Loc.Get("terminal.pane.statistics") });
        if (issueflowEnabled && (includeEmpty || retained?.IsIssueflow == true))
            list.Add(new PaneTabChoice { ItemKind = Kind.Issueflow, Name = TerminalViewModel.IssueflowTitle });
        if (includeEmpty || retained?.IsWebpage == true)
            list.Add(new PaneTabChoice { ItemKind = Kind.Webpage, Name = Loc.Get("terminal.pane.webpage") });
        if (inactiveTabs.Count > 0)
        {
            list.Add(new PaneTabChoice { ItemKind = Kind.Divider });
            foreach (var tab in inactiveTabs)
                list.Add(new PaneTabChoice { ItemKind = Kind.Inactive, Tab = tab, Name = tab.Name, ColorBrush = tab.GroupColorBrush });
        }
        return list;
    }
}
