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
/// #772: what a dragged pane is over in another BoosterAI window: that window's terminal view (null while it shows none) and the pane under the
/// pointer that takes a drop, or -1 for none (outside the panes, or a swap that would put Issueflow or Statistics in the main window's 1-pane
/// view, #773).
/// </summary>
internal readonly record struct PaneDropSpot(TerminalView? View, int Pane)
{
    internal bool IsPane => View is not null && Pane >= 0;
}

/// <summary>
/// The embedded terminal view (#367, #399) inside the main window: the view's own title row (Back, Layout, ?,
/// fullscreen) over a grid of <see cref="TerminalPaneView"/>s, one for the 1-pane view (#438) or one per pane of a multi-pane layout,
/// driven by one shared timer (33 ms normal, 10 ms while any pane is typing, #385, for that pane only, #687).
/// Raises <see cref="BackRequested"/> for Back and Ctrl+Shift+W (Esc goes to the agent), <see cref="SwitchRequested"/> /
/// <see cref="PaneSwitchRequested"/> when a tab switcher picks a tab, <see cref="StepRequested"/> in 1-pane mode (in multi-pane
/// mode Ctrl+PgUp/PgDn and Ctrl+(Shift+)Tab move focus between panes without leaving the view), <see cref="LayoutChosen"/> when
/// the user picks a layout, <see cref="PickerRequested"/> when the Agent and Model chooser is requested, and
/// <see cref="OpenInTerminalRequested"/> for a tab without a mirror.
/// </summary>
public partial class TerminalView : UserControl
{
    /// <summary>The timer's pace: <see cref="Normal"/>, and <see cref="Fast"/> while any pane has <see cref="TerminalViewModel.Typing"/> (#385).</summary>
    internal static readonly TimeSpan Normal = TimeSpan.FromMilliseconds(33), Fast = TimeSpan.FromMilliseconds(10);
    /// <summary>The pace while the main window is minimised or hidden (#505): panes are still drained, nothing is drawn.</summary>
    internal static readonly TimeSpan Hidden = TimeSpan.FromMilliseconds(250);
    private readonly DispatcherTimer _timer = new() { Interval = Normal };
    /// <summary>Whether the main window is visible to the user; the window sets its probe (tests set a fake).</summary>
    internal Func<bool> WindowVisible { get; set; } = () => true;
    private readonly List<TerminalViewModel> _inputModels = [];
    private readonly List<TerminalPaneView> _paneViews = [];
    private TerminalLayoutSpec _effectiveLayout = TerminalLayout.Single;
    private string _preferredLayoutId = TerminalLayout.SingleId;
    private int _focusedPaneIndex;
    private bool _active;
    private bool _maximized;

    public TerminalView()
    {
        VisiblePanesChanged += RefreshStatistics;
        InitializeComponent();
        // At high zoom the window can scroll over a layout wider than the screen. Centre
        // the card in the visible area, including when that area moves within the layout.
        QuestionLayer.EffectiveViewportChanged += (_, e) =>
        {
            var bounds = new Rect(QuestionLayer.Bounds.Size);
            var area = bounds.Intersect(e.EffectiveViewport);
            if (area.Width <= 0 || area.Height <= 0) return;
            const double gap = 16;
            QuestionCard.Margin = new Thickness(area.Left + gap, area.Top + gap,
                bounds.Right - area.Right + gap, bounds.Bottom - area.Bottom + gap);
        };
        QuestionLayer.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdatePopupCover(); };
        // #777: the next waiting question, if any, takes over at once.
        Questions.Answered += () => { HideQuestion(); ShowNextQuestion(); };
        Questions.Emptied += () => { HideQuestion(); ShowNextQuestion(); };
        QuestionLayer.AddHandler(TextInputEvent, (_, e) => e.Handled |= StillTyping(), RoutingStrategies.Tunnel);
        // A button answers when Space is released, also for a press that went to the terminal.
        QuestionLayer.AddHandler(KeyUpEvent, (_, e) => e.Handled |= JustOpened, RoutingStrategies.Tunnel);
        QuestionLayer.AddHandler(PointerPressedEvent, (_, e) => e.Handled |= JustOpened, RoutingStrategies.Tunnel);
        _timer.Tick += (_, _) => Tick();
        ActualThemeVariantChanged += (_, _) =>
        {
            foreach (var pane in _paneViews) pane.RefreshPalette();
        };
        SizeChanged += (_, e) =>
        {
            if (!_active || e.NewSize is not { Width: > 0, Height: > 0 }) return;
            ViewSizeChanged?.Invoke(e.NewSize);
            if (LayoutButton.Flyout?.IsOpen == true) LayoutList.ItemsSource = BuildLayoutChoices();
        };
        // The view keeps the keyboard when the tab shows no terminal, so the tab shortcut still works there.
        Focusable = true;
        AddHandler(KeyDownEvent, OnTabKey, RoutingStrategies.Tunnel);
        // Forward Ctrl+Plus/Minus/0 from flyout popups (separate PopupRoot top levels) to the owning ZoomableWindow (#403).
        ZoomableWindow? OwnerWindow() => TopLevel.GetTopLevel(this) as ZoomableWindow;
        ZoomableWindow.ForwardZoomKeys(LayoutMenuPanel, OwnerWindow);
        ZoomableWindow.ForwardZoomKeys(ShortcutsPanel, OwnerWindow);
        // #405: F1 toggles the shortcuts flyout from flyout popups too, and Esc/F1 inside the shortcuts flyout closes it.
        if (ShortcutsButton.Flyout is Flyout shortcutsFlyout) shortcutsFlyout.FlyoutPresenterClasses.Add("shortcuts-flyout");
        ShortcutsPanel.AddHandler(KeyDownEvent, OnShortcutsPopupKey, RoutingStrategies.Tunnel);
        void ForwardF1(InputElement popupContent, Action closeOther) =>
            popupContent.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Handled || !_active) return;
                if (e.Key == Key.F1 && (e.KeyModifiers & ~KeyModifiers.Meta) == KeyModifiers.None)
                {
                    e.Handled = true;
                    closeOther();
                    ToggleShortcuts();
                }
            }, RoutingStrategies.Tunnel);
        ForwardF1(LayoutMenuPanel, () => LayoutButton.Flyout?.Hide());
        UpdateLayoutHeader();
    }

    /// <summary>#537: the shortcut hint's line in the title row and the button each hint is about; pane hints stay by Layout.</summary>
    internal (Canvas Layer, ShimmerText Line, Func<ShortcutHint?, Control> Near) Hint => (HintLayer, HintLine, hint => hint?.Id switch
    {
        "terminal-close" => BackButton,
        "terminal-help" => ShortcutsButton,
        "fullscreen" or "fullscreen-exit" when FullScreenButton.IsVisible => FullScreenButton,
        _ => LayoutButton,
    });

    /// <summary>
    /// #761: the view is in a <see cref="DetachedTerminalWindow"/>: no Back button (Ctrl+Shift+W closes the window) and a local summary
    /// button (#801). A pane can be detached further only from a layout with several.
    /// </summary>
    internal bool Detached
    {
        get => _detached;
        init
        {
            _detached = value;
            if (value) QuestionLayer.Margin = new Thickness(-TerminalLayout.WindowEdge);
            BackButton.IsVisible = MonitorButton.IsVisible = !value;
        }
    }
    private readonly bool _detached;

    internal event Action? BackRequested;
    /// <summary>#769: a pane's issue count was clicked.</summary>
    internal event Action<TabViewModel>? IssuesRequested;
    /// <summary>#761: the ⋮ menu's Öppna i eget fönster, for the pane at the index.</summary>
    internal event Action<int>? PaneDetachRequested;
    /// <summary>#679: a pane's AI badge asked for AI monitoring's summary in its own window.</summary>
    internal event Action? MonitorSummaryRequested;
    internal event Action? FullScreenRequested;
    internal event Action<TabViewModel>? SwitchRequested;
    internal event Action<int, TabViewModel>? PaneSwitchRequested;
    internal event Action<int>? PaneClearRequested;
    /// <summary>#543: the focused pane shows the next (1) or previous (-1) of the running tabs, the terminal and the empty pane.</summary>
    internal event Action<int>? PaneStepRequested;
    internal event Action<int>? StatisticsRequested;
    internal event Action<int>? IssueflowRequested;
    internal bool IssueflowEnabled { get; set; }
    internal event Action<int, PaneShell, bool>? ShellRequested;
    internal event Action<int, TabViewModel>? PaneStartInactiveRequested;
    internal event Action? PaneTabsRefreshRequested;
    /// <summary>The previous (-1) or next (+1) tab with a terminal was asked for by its shortcut (1-pane mode).</summary>
    internal event Action<int>? StepRequested;
    internal event Action<TabViewModel>? OpenInTerminalRequested;
    internal event Action<TabViewModel>? PickerRequested;
    /// <summary>The header's ↻ restart button was clicked (#411): runs <c>MainWindow.RestartTabAsync</c> (restart, reload or cancel pending wait).</summary>
    internal event Action<TabViewModel>? RestartRequested;
    /// <summary>#433: the ⋮ menu's Stäng av, handled as an untick of the tab's checkbox on the main page.</summary>
    internal event Action<TabViewModel>? TurnOffRequested;
    internal event Action<string>? LayoutChosen;
    internal event Action<int>? FocusedPaneChanged;
    internal event Action<Size>? ViewSizeChanged;
    /// <summary>#532: the maximized pane went back to its place by the cross, the menu or the shortcut: the owner catches up with a window resize.</summary>
    internal event Action? PaneRestored;
    internal event Action? VisiblePanesChanged;
    /// <summary>#482: a pane header's status dot or usage meters asked for the usage detail page (tab, button, activation, resource history).</summary>
    internal event Action<TabViewModel, StatusPeekButton, NavigationMethod, bool>? UsageRequested;

    internal TerminalLayoutSpec EffectiveLayout => _effectiveLayout;
    internal string PreferredLayoutId => _preferredLayoutId;
    internal int FocusedPaneIndex => _focusedPaneIndex;
    internal IReadOnlyList<TerminalPaneView> PaneViews => _paneViews;
    /// <summary>
    /// #532: the focused pane of a multi-pane layout temporarily fills the whole pane grid. The layout, the panes' models and the saved
    /// configuration are untouched: the other panes are only hidden (still read, not drawn), so restoring shows the same layout again.
    /// </summary>
    internal bool IsPaneMaximized => _maximized;
    /// <summary>The focused pane; in 1-pane mode the only pane (#438). Null while the view shows nothing.</summary>
    internal TerminalPaneView? FocusedPaneView =>
        _focusedPaneIndex >= 0 && _focusedPaneIndex < _paneViews.Count ? _paneViews[_focusedPaneIndex] : null;

    internal TerminalCanvas TerminalCanvas => FocusedPaneView?.TerminalCanvas ?? throw new InvalidOperationException("The terminal view shows no pane");

    /// <summary>The area this view can get when its window grows for a layout (#764); null when the window keeps its size.</summary>
    internal Func<Size>? GrowsTo { get; init; }

    private double StatusInset => Detached ? 0 : TerminalLayout.StatusInset;

    /// <summary>Available area (DIPs) inside this view (falls back to parent/window zoomed layout size when hidden or before first layout pass).</summary>
    internal Size AvailableSize()
    {
        if (IsVisible && Bounds.Size is { Width: > 0, Height: > 0 } own) return own;
        // Before opening, the dashboard may still use the space reserved for terminal notices.
        if (TopLevel.GetTopLevel(this) is ZoomableWindow { ZoomLayoutSize: { Width: > 0, Height: > 0 } layout })
            return new Size(Math.Max(0, layout.Width - TerminalLayout.WindowHorizontalPadding), Math.Max(0, layout.Height - TerminalLayout.WindowVerticalPadding - StatusInset));
        if (Parent is Visual { Bounds.Size: { Width: > 0, Height: > 0 } parent }) return parent;
        if (TopLevel.GetTopLevel(this) is { ClientSize: { Width: > 0, Height: > 0 } client })
            return new Size(Math.Max(0, client.Width - TerminalLayout.WindowHorizontalPadding), Math.Max(0, client.Height - TerminalLayout.WindowVerticalPadding - StatusInset));
        return default;
    }

    /// <summary>Shows a single <paramref name="model"/> with <paramref name="tabs"/> in the switcher; null stops the view.</summary>
    internal void Show(TerminalViewModel? model, IReadOnlyList<TabViewModel> tabs) =>
        ShowLayout(TerminalLayout.Single, _preferredLayoutId, model is null ? [] : [model], 0, tabs);

    /// <summary>Shows <paramref name="models"/> arranged in <paramref name="effective"/> layout; empty stops the view.</summary>
    internal void ShowLayout(TerminalLayoutSpec effective, string preferredId, IReadOnlyList<TerminalViewModel?> models, int focusedIndex, IReadOnlyList<TabViewModel> tabs, IReadOnlyList<TabViewModel>? inactiveTabs = null)
    {
        ClearInputSubscriptions();
        _preferredLayoutId = TerminalLayout.Normalize(preferredId);
        _effectiveLayout = effective;

        if (models.Count == 0)
        {
            _active = false;
            _suspended = false;
            _focusedPaneIndex = 0;
            _timer.Interval = Normal;
            _timer.Stop();
            CloseShortcuts();
            DataContext = null;
            ClearPaneViews();
            HideQuestionOfHiddenTab();
            VisiblePanesChanged?.Invoke();
            UpdateLayoutHeader();
            return;
        }

        _active = true;
        _timer.Interval = Normal;
        _focusedPaneIndex = Math.Clamp(focusedIndex, 0, models.Count - 1);

        // #438: 1-pane mode is a 1×1 grid with one TerminalPaneView, so it has the same pane header as a multi-pane layout.
        var single = !effective.IsMulti;
        EnsurePaneGrid(effective);
        for (var i = 0; i < _paneViews.Count; i++)
        {
            var m = i < models.Count ? models[i] : null;
            TrackInput(m);
            _paneViews[i].IsSingle = single;
            _paneViews[i].IssueflowEnabled = IssueflowEnabled;
            _paneViews[i].CanMove = !single;
            _paneViews[i].CanDragToOtherWindow = single && _crossWindowDrag;
            _paneViews[i].CanDetach = !_detached || !single;
            _paneViews[i].Show(m, tabs, single ? null : inactiveTabs);
            _paneViews[i].IsPaneFocused = i == _focusedPaneIndex;
        }
        ApplyMaximized();
        DataContext = _focusedPaneIndex < models.Count ? models[_focusedPaneIndex] : null;
        UpdateLayoutHeader();
        if (IsShortcutsOpen) ShortcutsList.ItemsSource = BuildShortcutRows();
        _timer.Start();
        Tick();
    }

    /// <summary>Updates the switcher lists across the view without disrupting active panes.</summary>
    internal void UpdateTabs(IReadOnlyList<TabViewModel> tabs, IReadOnlyList<TabViewModel>? inactiveTabs = null)
    {
        foreach (var pane in _paneViews)
        {
            pane.IssueflowEnabled = IssueflowEnabled;
            pane.UpdateTabs(tabs, inactiveTabs);
        }
    }

    /// <summary>Updates one pane's model in place (e.g. after a tab switch or swap) and keeps the shared timer's input hooks in sync.</summary>
    internal void UpdatePane(int index, TerminalViewModel? model, IReadOnlyList<TabViewModel> tabs, IReadOnlyList<TabViewModel>? inactiveTabs = null)
    {
        if (!_effectiveLayout.IsMulti || index < 0 || index >= _paneViews.Count) return;
        var old = _paneViews[index].Model;
        _paneViews[index].Show(model, tabs, inactiveTabs);
        HideQuestionOfHiddenTab();
        if (old is not null && !_paneViews.Any(p => ReferenceEquals(p.Model, old))) UntrackInput(old);
        TrackInput(model);
        if (index == _focusedPaneIndex) DataContext = model;
        VisiblePanesChanged?.Invoke();
    }

    /// <summary>Moves active pane focus to <paramref name="index"/> in multi-pane mode without changing tabs.</summary>
    internal void SetFocusedPane(int index, bool focusKeyboard = true)
    {
        if (!_effectiveLayout.IsMulti || _paneViews.Count == 0) return;
        index = Math.Clamp(index, 0, _paneViews.Count - 1);
        var changed = index != _focusedPaneIndex;
        _focusedPaneIndex = index;
        for (var i = 0; i < _paneViews.Count; i++)
            _paneViews[i].IsPaneFocused = i == index;
        // #532: a maximized view follows the focus, so the keyboard never goes to a hidden pane.
        if (changed && _maximized) ApplyMaximized();
        if (changed) HideQuestionOfHiddenTab();
        DataContext = _paneViews[index].Model;
        if (changed) FocusedPaneChanged?.Invoke(index);
        if (focusKeyboard) FocusTerminal();
    }

    /// <summary>#532: maximizes pane <paramref name="index"/> (the focused one when null), or puts the maximized pane back in the layout.</summary>
    internal void ToggleMaximizedPane(int? index = null)
    {
        if (!_active || !_effectiveLayout.IsMulti || _paneViews.Count == 0) return;
        if (_maximized)
        {
            RestoreMaximizedPane();
            PaneRestored?.Invoke();
        }
        else
        {
            if (index is { } i) SetFocusedPane(i, focusKeyboard: false);
            _maximized = true;
            ApplyMaximized();
        }
        Dispatcher.UIThread.Post(FocusTerminal, DispatcherPriority.Loaded);
    }

    /// <summary>#532: shows every pane in its place again; does nothing while no pane is maximized.</summary>
    internal void RestoreMaximizedPane()
    {
        if (!_maximized) return;
        _maximized = false;
        ApplyMaximized();
    }

    private void ApplyMaximized()
    {
        for (var i = 0; i < _paneViews.Count && i < _effectiveLayout.Slots.Count; i++)
        {
            var pane = _paneViews[i];
            var maximized = _maximized && i == _focusedPaneIndex;
            var slot = maximized ? new TerminalPaneSlot(0, 0, _effectiveLayout.Columns, _effectiveLayout.Rows) : _effectiveLayout.Slots[i];
            Grid.SetColumn(pane, slot.Column);
            Grid.SetRow(pane, slot.Row);
            Grid.SetColumnSpan(pane, slot.ColumnSpan);
            Grid.SetRowSpan(pane, slot.RowSpan);
            pane.IsMaximized = maximized;
            pane.IsVisible = maximized || !_maximized;
        }
        HideQuestionOfHiddenTab();
        VisiblePanesChanged?.Invoke();
    }

    private void UpdateLayoutHeader()
    {
        var preferred = TerminalLayout.Get(_preferredLayoutId);
        var adapted = _effectiveLayout.Id != preferred.Id;
        // More panes than the chosen layout: the view grew to show more running tabs after a resize (#436).
        var grown = adapted && _effectiveLayout.PaneCount > preferred.PaneCount;
        LayoutButtonGlyph.LayoutId = _effectiveLayout.Id;
        ToolTip.SetTip(LayoutButton, adapted
            ? Loc.Format(grown ? "terminal.layout.tip.grown" : "terminal.layout.tip.adapted", preferred.Label, _effectiveLayout.Label)
            : Loc.Get("terminal.layout.tip"));
    }

    private void EnsurePaneGrid(TerminalLayoutSpec layout)
    {
        if (_paneViews.Count == layout.PaneCount && PaneGrid.Tag is TerminalLayoutSpec current && current.Id == layout.Id)
            return;
        ClearPaneViews();
        PaneGrid.Tag = layout;
        PaneGrid.ColumnDefinitions.Clear();
        PaneGrid.RowDefinitions.Clear();
        for (var c = 0; c < layout.Columns; c++) PaneGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (var r = 0; r < layout.Rows; r++) PaneGrid.RowDefinitions.Add(new RowDefinition(1, GridUnitType.Star));
        for (var i = 0; i < layout.Slots.Count; i++)
        {
            var pane = new TerminalPaneView { PaneIndex = i };
            pane.FocusRequested += OnPaneFocusRequested;
            pane.SwitchRequested += (p, tab) =>
            {
                if (_effectiveLayout.IsMulti) PaneSwitchRequested?.Invoke(p.PaneIndex, tab);
                else SwitchRequested?.Invoke(tab);
            };
            pane.StatisticsRequested += index => StatisticsRequested?.Invoke(index);
            pane.IssueflowRequested += index => IssueflowRequested?.Invoke(index);
            pane.ShellRequested += (index, shell, restart) => ShellRequested?.Invoke(index, shell, restart);
            pane.ClearRequested += p => PaneClearRequested?.Invoke(p.PaneIndex);
            pane.StartInactiveRequested += (p, tab) => PaneStartInactiveRequested?.Invoke(p.PaneIndex, tab);
            pane.TabsRefreshRequested += _ => PaneTabsRefreshRequested?.Invoke();
            pane.PickerRequested += (_, tab) => PickerRequested?.Invoke(tab);
            pane.RestartRequested += (_, tab) => RestartRequested?.Invoke(tab);
            pane.TurnOffRequested += (_, tab) => TurnOffRequested?.Invoke(tab);
            pane.OpenInTerminalRequested += (_, tab) => OpenInTerminalRequested?.Invoke(tab);
            pane.CloseRequested += () => BackRequested?.Invoke();
            pane.UsageRequested += (p, tab, from, method, resources) =>
            {
                // The pane whose header was used is the one Tillbaka comes back to.
                if (_effectiveLayout.IsMulti && p.PaneIndex != _focusedPaneIndex) SetFocusedPane(p.PaneIndex, focusKeyboard: false);
                UsageRequested?.Invoke(tab, from, method, resources);
            };
            pane.ShortcutsRequested += ToggleShortcuts;
            pane.QuestionRequested += p =>
            {
                SetFocusedPane(p.PaneIndex, focusKeyboard: false);
                FocusQuestion();
            };
            pane.MaximizeRequested += p => ToggleMaximizedPane(p.PaneIndex);
            // #679: the pane header's AI badge shows the AI summary (with the flagged tabs) as a notice that stays until closed.
            pane.MonitorRequested += () => { if (MonitorButton.DataContext is MainViewModel vm) vm.ShowMonitorSummary = true; MonitorSummaryRequested?.Invoke(); };
            pane.IssuesRequested += tab => IssuesRequested?.Invoke(tab);
            pane.DetachRequested += p => PaneDetachRequested?.Invoke(p.PaneIndex);
            pane.DragRequested += OnPaneDragRequested;
            pane.MoveRequested += (p, target) => PaneMoveRequested?.Invoke(p.PaneIndex, target);
            pane.MoveTargets = MoveTargetsFor;
            pane.IsUnderPopup = PopupOverPanes;
            PaneGrid.Children.Add(pane);
            _paneViews.Add(pane);
        }
    }

    // #616: dragging a pane by its handle onto another swaps the two (the owner moves the models; the panes only follow). The view follows
    // the captured pointer itself instead of the system's drag and drop, which tells neither where a drop outside the window was nor
    // that Esc ended it (#771).
    private TerminalPaneView? _dragSource;
    private IPointer? _dragPointer;
    // #772: the pane of another window the dragged pane is over, framed there.
    private PaneDropSpot? _otherWindowTarget;

    /// <summary>
    /// #772: another BoosterAI window is open, so a pane can be dragged to it also from a 1-pane view, which then shows the handle. The
    /// owner sets it when windows open and close.
    /// </summary>
    internal bool CrossWindowDrag
    {
        get => _crossWindowDrag;
        set
        {
            if (_crossWindowDrag == value) return;
            _crossWindowDrag = value;
            if (_effectiveLayout.IsMulti) return;
            foreach (var pane in _paneViews) pane.CanDragToOtherWindow = value;
        }
    }
    private bool _crossWindowDrag;

    /// <summary>#772: what lies under a screen point outside this window: another BoosterAI window (and its pane), or null for none.</summary>
    internal Func<PixelPoint, PaneDropSpot?>? OtherWindowAt { get; set; }

    /// <summary>#772: pane <c>index</c> was dropped on a pane of another BoosterAI window: the owner hands the models over.</summary>
    internal event Action<int, PaneDropSpot>? PaneDroppedInOtherWindow;

    /// <summary>#616: pane <c>from</c> and pane <c>to</c> swap places (a drop on a pane, the Flytta till menu or Alt+Left/Right on the handle).</summary>
    internal event Action<int, int>? PaneMoveRequested;

    /// <summary>The pane being dragged, null when none is.</summary>
    internal int? DraggedPaneIndex => _dragSource?.PaneIndex;

    /// <summary>#771: pane <c>index</c> was dropped outside the window, at a screen position: the owner opens it in its own window there.</summary>
    internal event Action<int, PixelPoint>? PaneDroppedOutside;

    private void OnPaneDragRequested(TerminalPaneView pane, PointerPressedEventArgs e)
    {
        if (!BeginPaneDrag(pane.PaneIndex)) return;
        _dragPointer = e.Pointer;
        var grip = pane.GripControl;
        e.Pointer.Capture(grip);
        grip.PointerMoved += OnDragMoved;
        grip.PointerReleased += OnDragReleased;
        grip.PointerCaptureLost += OnDragCaptureLost;
    }

    private void OnDragMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _dragPointer) return;
        if (OutsideWindow(e) is { } at) HoverOutside(OtherWindowAt?.Invoke(at));
        else HoverPane(PaneUnder(e));
    }

    // Only a drop on another pane, or outside the window for a pane that can have its own, does anything.
    private void OnDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _dragPointer || e.InitialPressMouseButton is not MouseButton.Left) return;
        e.Handled = true;
        if (OutsideWindow(e) is { } at) DropOutside(at, OtherWindowAt?.Invoke(at));
        else if (PaneUnder(e) is { } index) DropOnPane(index);
        EndPaneDrag();
    }

    private void OnDragCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndPaneDrag();

    private int? PaneUnder(PointerEventArgs e) =>
        _paneViews.FirstOrDefault(p => p.IsEffectivelyVisible && new Rect(p.Bounds.Size).Contains(e.GetPosition(p)))?.PaneIndex;

    /// <summary>#772: the visible pane at <paramref name="point"/> in this view's window (client DIPs); -1 for none.</summary>
    internal int PaneAt(Point point)
    {
        if (!_active || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not { } root) return -1;
        return _paneViews.FirstOrDefault(p => p.IsEffectivelyVisible && root.TranslatePoint(point, p) is { } inPane && new Rect(p.Bounds.Size).Contains(inPane))
            ?.PaneIndex ?? -1;
    }

    /// <summary>The pointer's screen position when it is outside the window, its title bar and borders included; null inside.</summary>
    private PixelPoint? OutsideWindow(PointerEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } root) return null;
        var point = e.GetPosition(root);
        if (new Rect(root.ClientSize).Contains(point)) return null;
        var at = root.PointToScreen(point);
        return root is Window window && FrameContains(window, at) ? null : at;
    }

    /// <summary>Whether the screen point <paramref name="at"/> lies on <paramref name="window"/>'s title bar or borders, as far as the platform tells.</summary>
    private static bool FrameContains(Window window, PixelPoint at) =>
        window.FrameSize is { } frame && new PixelRect(window.Position, PixelSize.FromSize(frame, window.DesktopScaling)).Contains(at);

    /// <summary>#772: whether the screen point <paramref name="at"/> lies on <paramref name="window"/>, its title bar and borders included.</summary>
    internal static bool WindowContains(Window window, PixelPoint at) =>
        new Rect(window.ClientSize).Contains(window.PointToClient(at)) || FrameContains(window, at);

    /// <summary>
    /// Starts dragging pane <paramref name="index"/> (dimmed); false while a drag is already going, and in 1-pane mode unless another window
    /// is open to drop it on (#772).
    /// </summary>
    internal bool BeginPaneDrag(int index)
    {
        if (!_effectiveLayout.IsMulti && !_crossWindowDrag || _dragSource is not null || index < 0 || index >= _paneViews.Count) return false;
        _dragSource = _paneViews[index];
        SetDragState(index, null);
        return true;
    }

    /// <summary>The drag is over (dropped, cancelled with Esc or released outside): every pane looks as before.</summary>
    internal void EndPaneDrag()
    {
        var pointer = _dragPointer;
        _dragPointer = null;
        if (pointer is not null && _dragSource?.GripControl is { } grip)
        {
            grip.PointerMoved -= OnDragMoved;
            grip.PointerReleased -= OnDragReleased;
            grip.PointerCaptureLost -= OnDragCaptureLost;
            pointer.Capture(null);
        }
        _dragSource = null;
        FrameOtherWindow(null);
        SetDragState(null, null);
    }

    /// <summary>The dragged pane is over pane <paramref name="index"/> (null: over none or itself): frames it; true if a drop there would swap.</summary>
    internal bool HoverPane(int? index)
    {
        FrameOtherWindow(null);
        if (_dragSource is not { } source || index is not { } i || i == source.PaneIndex || i < 0 || i >= _paneViews.Count)
        {
            SetDragState(_dragSource?.PaneIndex, null);
            return false;
        }
        SetDragState(source.PaneIndex, i);
        return true;
    }

    /// <summary>
    /// #771: the dragged pane is outside the window, over <paramref name="spot"/>. Over no BoosterAI window it says that a drop opens it in its
    /// own; over a pane of another (#772) that pane is framed there with what a drop does. False when a drop leaves it where it is.
    /// </summary>
    internal bool HoverOutside(PaneDropSpot? spot = null)
    {
        if (_dragSource is not { } source) return false;
        if (spot is null)
        {
            FrameOtherWindow(null);
            SetDragState(source.PaneIndex, null, outside: true);
            return source.CanLeaveWindow;
        }
        SetDragState(source.PaneIndex, null);
        var target = source.CanChangeWindow && spot.Value.IsPane ? spot : null;
        FrameOtherWindow(target, PaneLabel(source.PaneIndex));
        return target is not null;
    }

    /// <summary>
    /// The dragged pane is dropped outside the window at <paramref name="at"/>, over <paramref name="spot"/>: on no BoosterAI window it opens
    /// in its own (#771), on a pane of another the owner moves it there (#772); elsewhere on a window nothing happens.
    /// </summary>
    internal bool DropOutside(PixelPoint at, PaneDropSpot? spot = null)
    {
        if (_dragSource is not { } source) return false;
        var from = source.PaneIndex;
        if (spot is { } over)
        {
            if (!over.IsPane || !source.CanChangeWindow) return false;
            EndPaneDrag();
            PaneDroppedInOtherWindow?.Invoke(from, over);
            return true;
        }
        if (!source.CanLeaveWindow) return false;
        EndPaneDrag();
        PaneDroppedOutside?.Invoke(from, at);
        return true;
    }

    /// <summary>#772: frames the pane of another window the drag is over (null: none), and unframes the one it left.</summary>
    private void FrameOtherWindow(PaneDropSpot? spot, string label = "")
    {
        if (_otherWindowTarget is { View: { } old } && (spot is not { } next || next.View != old || next.Pane != _otherWindowTarget.Value.Pane))
            old.ShowIncomingDrop(null, "");
        _otherWindowTarget = spot;
        if (spot is { View: { } view, Pane: var pane }) view.ShowIncomingDrop(pane, label);
    }

    /// <summary>
    /// #772: a pane of another window is dragged over pane <paramref name="index"/> of this view: it is framed with what a drop does, moving
    /// <paramref name="label"/> into an empty pane or swapping it with what the pane shows. Null unframes every pane.
    /// </summary>
    internal void ShowIncomingDrop(int? index, string label)
    {
        for (var i = 0; i < _paneViews.Count; i++)
            _paneViews[i].ShowDropTarget(i != index ? null
                : _paneViews[i].Model is null ? Loc.Format("terminal.pane.dropMove", label) : Loc.Format("terminal.pane.dropHere", label));
    }

    /// <summary>The dragged pane is dropped on pane <paramref name="index"/>: the two swap; dropping on itself does nothing.</summary>
    internal bool DropOnPane(int index)
    {
        if (_dragSource is not { } source || index == source.PaneIndex || index < 0 || index >= _paneViews.Count) return false;
        var from = source.PaneIndex;
        EndPaneDrag();
        PaneMoveRequested?.Invoke(from, index);
        return true;
    }

    /// <summary>The drag's look: <paramref name="source"/> dimmed, <paramref name="target"/> framed with what the drop does. Both null clears it. <paramref name="outside"/>: the drop opens the source in its own window.</summary>
    internal void SetDragState(int? source, int? target, bool outside = false)
    {
        for (var i = 0; i < _paneViews.Count; i++)
        {
            _paneViews[i].IsDragSource = i == source;
            _paneViews[i].ShowDropTarget(i == target && source is { } from && from >= 0 && from < _paneViews.Count
                ? Loc.Format("terminal.pane.dropHere", PaneLabel(from))
                : outside && i == source && _paneViews[i].CanLeaveWindow ? Loc.Get("terminal.pane.dropOutside") : null);
        }
    }

    private string PaneLabel(int index) =>
        _paneViews[index].Model is { } model && model.Title.Length > 0 ? model.Title : Loc.Get("terminal.pane.empty.pick");

    private IReadOnlyList<(int, string)> MoveTargetsFor(TerminalPaneView pane) =>
        _paneViews.Where(p => p != pane).Select(p => (p.PaneIndex, Loc.Format("terminal.pane.moveTarget", p.PaneIndex + 1, PaneLabel(p.PaneIndex)))).ToList();

    private void ClearPaneViews()
    {
        EndPaneDrag();
        _maximized = false;
        foreach (var pane in _paneViews) pane.Show(null, []);
        _paneViews.Clear();
        PaneGrid.Children.Clear();
        PaneGrid.Tag = null;
    }

    private void OnPaneFocusRequested(TerminalPaneView pane)
    {
        if (_effectiveLayout.IsMulti && pane.PaneIndex != _focusedPaneIndex)
            SetFocusedPane(pane.PaneIndex, focusKeyboard: false);
    }

    private void TrackInput(TerminalViewModel? model)
    {
        if (model is null || _inputModels.Contains(model)) return;
        model.Input += OnInput;
        _inputModels.Add(model);
    }

    private void UntrackInput(TerminalViewModel model)
    {
        if (!_inputModels.Remove(model)) return;
        model.Input -= OnInput;
    }

    private void ClearInputSubscriptions()
    {
        foreach (var m in _inputModels) m.Input -= OnInput;
        _inputModels.Clear();
    }

    private bool _suspended;

    /// <summary>
    /// #482: hidden behind the usage detail page: the panes keep their models, sessions and sizes, and their screens are not drawn until
    /// the view shows again, when every pane sends its size once more and refreshes at once. #483: their output is still read meanwhile,
    /// so a pane's shell never blocks on a full pipe and the screen is current on return.
    /// </summary>
    internal bool Suspended
    {
        get => _suspended;
        set
        {
            if (_suspended == value) return;
            _suspended = value;
            if (value) return;
            ResendSize();
            Tick();
        }
    }

    /// <summary>
    /// One step of the view's single shared timer: the size while the view owns it, then each mirror (tests call it directly).
    /// The panes share the tick's time for playing output (#502, <see cref="PlayBudget"/>): each in turn an equal part of what is
    /// left, starting with another pane every tick, so a pane that writes much neither holds the window nor the other panes up.
    /// #687: at the typing pace only the panes typed in are polled every tick; the others keep about the normal pace (every
    /// <see cref="FastTurns"/>th tick), and the tick's time is shared by the panes it polls.
    /// </summary>
    internal void Tick()
    {
        if (!_active) return;
        using var uiActivity = UiActivity.Enter("terminal-tick");
        var visible = WindowIsVisible();
        if (!visible && !_suspended && _timer.IsEnabled && _timer.Interval != Hidden) _timer.Interval = Hidden;
        else if (visible && _timer.Interval == Hidden) _timer.Interval = Normal;
        var draw = !_suspended && visible;
        var count = _paneViews.Count;
        var budget = Budget;
        budget.Restart(visible ? PlayBudget.PerTick : PlayBudget.PerHiddenTick);
        _firstPane = count == 0 ? 0 : (_firstPane + 1) % count;
        var anyTyping = false;
        if (draw)
            foreach (var pane in _paneViews)
                if (pane.IsVisible && pane.Model?.Typing == true) anyTyping = true;
        var fast = draw && anyTyping && _timer.Interval == Fast;
        var others = !fast || _fastTurn == 0;
        _fastTurn = fast ? (_fastTurn + 1) % FastTurns : 0;
        _polled.Clear();
        for (var i = 0; i < count; i++)
        {
            var pane = _paneViews[(_firstPane + i) % count];
            if (pane.Model?.IsUtility != true && (others || pane.Model?.Typing == true)) _polled.Add(pane);
        }
        for (var i = 0; i < _polled.Count; i++)
        {
            var pane = _polled[i];
            budget.Next(_polled.Count - i);
            if (!draw || !pane.IsVisible) pane.Model?.Poll(budget);
            else pane.Tick(budget);
        }
        _polled.Clear();
        if (draw && _timer.Interval == Fast && !anyTyping) _timer.Interval = Normal;
        if (draw) ShowNextQuestion();
    }

    /// <summary>At the typing pace, the panes not typed in are polled every this many ticks: about the <see cref="Normal"/> pace (#687).</summary>
    internal const int FastTurns = 3;
    private int _firstPane, _fastTurn;
    private readonly List<TerminalPaneView> _polled = [];
    /// <summary>The ticks' time for playing output (tests give it a clock of their own).</summary>
    internal PlayBudget Budget { get; set; } = new();

    /// <summary>A pane of this view shows <paramref name="statistics"/> in a window the user can see (#754); a maximized pane hides the others.</summary>
    internal bool ShowsStatistics(PaneStatistics statistics) =>
        _active && WindowIsVisible() && _paneViews.Any(p => p.IsVisible && ReferenceEquals(p.Model?.Statistics, statistics));

    private void RefreshStatistics()
    {
        foreach (var statistics in _paneViews.Select(p => p.Model?.Statistics).OfType<PaneStatistics>().Distinct().ToList())
            statistics.Refresh();
    }

    private bool WindowIsVisible()
    {
        try { return WindowVisible(); }
        catch (Exception) { return true; }
    }

    /// <summary>The main window was shown, restored or activated: leave the slow pace at once and refresh (#505).</summary>
    internal void WindowVisibilityChanged()
    {
        RefreshStatistics();
        if (!_active || _timer.Interval != Hidden) return;
        Tick();
    }

    /// <summary>The timer's current interval (tests).</summary>
    internal TimeSpan TimerInterval => _timer.Interval;

    /// <summary>A key or paste went out in any pane: poll that pane fast until its echo had time to come back (the interval restarts the timer).</summary>
    private void OnInput()
    {
        if (_timer.IsEnabled && _timer.Interval != Fast) _timer.Interval = Fast;
    }

    /// <summary>Whether the timer runs at the typing pace (tests).</summary>
    internal bool FastPace => _timer.Interval == Fast;

    /// <summary>The view owns the size again (or panes were swapped/resized): the next tick sends each pane's size.</summary>
    internal void ResendSize()
    {
        foreach (var pane in _paneViews) pane.ResendSize();
    }

    internal void ResendPaneSize(int index)
    {
        if (index >= 0 && index < _paneViews.Count) _paneViews[index].ResendSize();
    }

    /// <summary>Builds the current Layout dropdown choices against the current available view size.</summary>
    internal IReadOnlyList<TerminalLayoutChoice> BuildLayoutChoices()
    {
        var size = AvailableSize();
        if (GrowsTo?.Invoke() is { } room) size = new Size(Math.Max(size.Width, room.Width), Math.Max(size.Height, room.Height));
        var (cellW, cellH) = TerminalCanvas.BaseCellMetrics();
        var firstPortrait = TerminalLayout.All.FirstOrDefault(l => l.Portrait);
        return TerminalLayout.All.Select(spec =>
        {
            var fits = TerminalLayout.Fits(spec, size, cellW, cellH);
            var minWin = TerminalLayout.MinWindowSize(spec, cellW, cellH, StatusInset);
            return new TerminalLayoutChoice(spec, fits, spec.Id == _effectiveLayout.Id, spec.Id == _preferredLayoutId, minWin,
                spec == firstPortrait ? Loc.Get("terminal.layout.group.portrait") : null);
        }).ToList();
    }

    internal void OpenLayoutMenu() => LayoutButton.Flyout?.ShowAt(LayoutButton);

    internal bool IsShortcutsOpen => ShortcutsButton.Flyout?.IsOpen == true;
    internal void OpenShortcuts() => ShortcutsButton.Flyout?.ShowAt(ShortcutsButton);
    internal void CloseShortcuts() => ShortcutsButton.Flyout?.Hide();
    internal void ToggleShortcuts()
    {
        if (IsShortcutsOpen) CloseShortcuts();
        else OpenShortcuts();
    }

    /// <summary>Builds the keyboard shortcuts list for the current mode (1-pane vs multi-pane) and UI language (#405).</summary>
    internal IReadOnlyList<TerminalShortcutRow> BuildShortcutRows()
    {
        var multi = _effectiveLayout.IsMulti;
        static string[] SplitKeys(string key) =>
            Loc.Get(key).Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<TerminalShortcutRow> rows =
        [
            new(["Ctrl+Tab", "Ctrl+Shift+Tab"], Loc.Get(multi ? "terminal.shortcuts.switchPane" : _detached ? "terminal.shortcuts.switchTab.detached" : "terminal.shortcuts.switchTab"), ["Ctrl+PgDn", "Ctrl+PgUp"]),
            new(["Ctrl+Alt+PgDn", "Ctrl+Alt+PgUp"], Loc.Get(multi ? "terminal.shortcuts.paneStep.multi" : "terminal.shortcuts.paneStep"), ["Ctrl+Alt+→", "Ctrl+Alt+←"]),
            new(["Ctrl+Shift+C"], Loc.Get("terminal.shortcuts.copy")),
            new(SplitKeys("terminal.shortcuts.paste.keys"), Loc.Get("terminal.shortcuts.paste")),
            new(SplitKeys("terminal.shortcuts.scroll.keys"), Loc.Get("terminal.shortcuts.scroll")),
            new(["Ctrl+Shift+A"], Loc.Get(FocusedPaneView?.Model?.IsShell == true ? "terminal.shell.pick" : multi ? "terminal.shortcuts.agent.multi" : "terminal.shortcuts.agent")),
            new(["Ctrl +", "−", "0"], Loc.Get("terminal.shortcuts.zoom")),
            new(["F11"], Loc.Get("terminal.shortcuts.fullscreen")),
            new(["Ctrl+Shift+W"], Loc.Get(_detached ? "terminal.shortcuts.close.detached" : "terminal.shortcuts.close")),
            new(["F1"], Loc.Get("terminal.shortcuts.help")),
            new(SplitKeys("terminal.shortcuts.link.keys"), Loc.Get("terminal.shortcuts.link")),
        ];
        if (multi) rows.Insert(6, new(["Ctrl+Shift+Enter"], Loc.Get("terminal.shortcuts.maximize")));
        return rows;
    }

    private void OnShortcutsOpening(object? sender, EventArgs e)
    {
        ShortcutsTitle.Text = Loc.Get("terminal.shortcuts.title");
        ShortcutsIntro.Text = Loc.Get("terminal.shortcuts.intro");
        ShortcutsList.ItemsSource = BuildShortcutRows();
        Dispatcher.UIThread.Post(() => ShortcutsPanel.Focus(NavigationMethod.Unspecified));
    }

    private void OnShortcutsClosed(object? sender, EventArgs e)
    {
        if (!_active) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_active && !IsShortcutsOpen) FocusTerminal();
        });
    }

    private void OnShortcutsPopupKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var mods = e.KeyModifiers & ~KeyModifiers.Meta;
        if (mods == KeyModifiers.None && e.Key is Key.F1 or Key.Escape)
        {
            e.Handled = true;
            CloseShortcuts();
        }
    }

    private void OnLayoutMenuOpening(object? sender, EventArgs e)
    {
        LayoutList.ItemsSource = BuildLayoutChoices();
    }

    private void OnLayoutMenuOpened(object? sender, EventArgs e) => LayoutButton.Classes.Set("open", true);
    private void OnLayoutMenuClosed(object? sender, EventArgs e) => LayoutButton.Classes.Set("open", false);

    private void OnLayoutPicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TerminalLayoutChoice { IsEnabled: true } choice }) return;
        LayoutButton.Flyout?.Hide();
        RestoreMaximizedPane();
        LayoutChosen?.Invoke(choice.Id);
        Dispatcher.UIThread.Post(FocusTerminal);
    }

    private void OnBack(object? sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void OnFullScreen(object? sender, RoutedEventArgs e) => FullScreenRequested?.Invoke();

    /// <summary>Updates the header's fullscreen toggle button visibility, glyph, tooltip and accessible name (#404).</summary>
    internal void SetFullScreenState(bool isFullScreen, bool showButton)
    {
        FullScreenButton.IsVisible = showButton;
        MainWindow.ApplyFullScreenButtonLook(FullScreenButton, FullScreenIconPath, isFullScreen);
    }

    /// <summary>Takes the view's shortcuts before the terminal (or any other control in the view) sees them.</summary>
    private void OnTabKey(object? sender, KeyEventArgs e) => HandleViewKey(e);

    /// <summary>
    /// The view's own shortcuts (F1, Esc on the shortcuts, Ctrl+Shift+W, Ctrl+Shift+A, Ctrl+Shift+Enter, the pane step, the tab step). #440: the main window also calls it
    /// from its own tunnel handler, so the keys work wherever the keyboard is (also on nothing, or on a control outside the view, where
    /// Avalonia's focus traversal would otherwise take Ctrl+Tab as Tab).
    /// </summary>
    internal void HandleViewKey(KeyEventArgs e)
    {
        if (!_active || e.Handled) return;
        var mods = e.KeyModifiers & ~KeyModifiers.Meta;
        if (e.Key == Key.Escape && _dragSource is not null)
        {
            e.Handled = true;
            EndPaneDrag();
            return;
        }
        if (QuestionLayer.IsVisible)
        {
            if (StillTyping()) { e.Handled = true; return; }
            if (mods == KeyModifiers.None && e.Key is Key.Escape or Key.F1)
            {
                e.Handled = true;
                DismissQuestion();
                if (e.Key == Key.F1) OpenShortcuts();
            }
            return;
        }
        // #405: F1 toggles the keyboard shortcuts flyout; Esc closes it while open (otherwise Esc goes to the agent).
        if (e.Key == Key.F1 && mods == KeyModifiers.None)
        {
            e.Handled = true;
            ToggleShortcuts();
            return;
        }
        if (e.Key == Key.Escape && mods == KeyModifiers.None && IsShortcutsOpen)
        {
            e.Handled = true;
            CloseShortcuts();
            return;
        }
        if (e.Key == Key.W && mods == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            BackRequested?.Invoke();
            return;
        }
        // Ctrl+Shift+A opens the agent and model menu (#394) of the active pane.
        if (e.Key == Key.A && mods == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            OpenAgentMenu();
            return;
        }
        // #532: Ctrl+Shift+Enter maximizes the active pane or restores the layout; with one pane it goes to the agent.
        if (e.Key == Key.Enter && mods == (KeyModifiers.Control | KeyModifiers.Shift) && _effectiveLayout.IsMulti)
        {
            e.Handled = true;
            ToggleMaximizedPane();
            return;
        }
        if (TerminalInput.PaneStep(e.Key, e.KeyModifiers) is not 0 and var paneStep)
        {
            e.Handled = true;
            PaneStepRequested?.Invoke(paneStep);
            return;
        }
        if (TerminalInput.TabStep(e.Key, e.KeyModifiers) is not (not 0 and var step)) return;
        e.Handled = true;
        if (_effectiveLayout.IsMulti && _paneViews.Count > 0)
        {
            var next = ((_focusedPaneIndex + step) % _paneViews.Count + _paneViews.Count) % _paneViews.Count;
            SetFocusedPane(next, focusKeyboard: true);
            return;
        }
        StepRequested?.Invoke(step);
    }

    /// <summary>Bind only to the asking tab, including when a notification chooses a different pane.</summary>
    internal void FocusQuestion()
    {
        if (FocusedPaneView?.Model?.Tab is not { HasTerminalQuestions: true } tab) return;
        _quietUntil = 0;
        OpenQuestion(tab);
    }

    /// <summary>
    /// #777: a question from a tab shown in a pane opens by itself, over all panes, as soon as this window is the active one: one tab
    /// at a time, the oldest question first. A question the user closed stays behind the pane's status line. The timer calls it, so it
    /// also catches a window that becomes active, a page that closes over the view and a tab that is switched to.
    /// </summary>
    internal void ShowNextQuestion()
    {
        if (!_active || _suspended || QuestionLayer.IsVisible || _dragSource is not null) return;
        QuestionViewModel? next = null;
        foreach (var pane in _paneViews)
        {
            if (!pane.IsVisible || pane.Model?.Tab is not { HasTerminalQuestions: true } tab) continue;
            foreach (var q in tab.OwnQuestions)
                if (q.CanAnswer && !q.PutAside && (next is null || q.Question.At < next.Question.At)) next = q;
        }
        if (next is null || !IsEffectivelyVisible || !IsEffectivelyEnabled || !WindowActive() || MenuOpen()) return;
        _quietUntil = Clock() + QuietTime;
        OpenQuestion(next.Tab);
    }

    /// <summary>Whether this view's window has the keyboard; a popup never takes it from another window or program (tests set a fake).</summary>
    internal Func<bool> WindowActive { get => _windowActive ?? (() => TopLevel.GetTopLevel(this) is Window { IsActive: true }); set => _windowActive = value; }
    private Func<bool>? _windowActive;

    /// <summary>The keyboard is in a menu or flyout above the view: the question waits until it closes.</summary>
    private bool MenuOpen() => IsShortcutsOpen || LayoutButton.Flyout?.IsOpen == true
        || TopLevel.GetTopLevel(this) is { } top && top.FocusManager?.GetFocusedElement() is Visual focused && TopLevel.GetTopLevel(focused) != top;

    /// <summary>
    /// How long a popup that opened by itself ignores keys and clicks meant for the terminal (#777), so nobody answers a question they
    /// have not seen. Every ignored key starts the time again: a sentence being typed never ends up as an answer.
    /// </summary>
    internal const int QuietTime = 600;
    /// <summary>Milliseconds that only move forward (tests set a fake).</summary>
    internal Func<long> Clock { get; set; } = () => Environment.TickCount64;
    private long _quietUntil;
    private bool JustOpened => Clock() < _quietUntil;
    private bool StillTyping()
    {
        if (!JustOpened) return false;
        _quietUntil = Clock() + QuietTime;
        return true;
    }

    /// <summary>#781: the window draws something of its own over this view (the main window's update window, #468).</summary>
    internal bool IsUnderWindowPopup
    {
        get => _isUnderWindowPopup;
        set
        {
            _isUnderWindowPopup = value;
            UpdatePopupCover();
        }
    }
    private bool _isUnderWindowPopup;

    private bool PopupOverPanes => QuestionLayer.IsVisible || _isUnderWindowPopup;

    private void UpdatePopupCover()
    {
        foreach (var pane in _paneViews) pane.IsUnderPopup = PopupOverPanes;
    }

    private void OpenQuestion(TabViewModel tab)
    {
        Questions.DataContext = tab;
        QuestionLayer.IsVisible = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (QuestionLayer.IsVisible && Questions.DataContext == tab) Questions.FocusContent();
        }, DispatcherPriority.Loaded);
    }

    private void OnDismissQuestion(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        DismissQuestion();
    }

    /// <summary>The user closed the popup without answering: what it showed does not open by itself again (#777).</summary>
    private void DismissQuestion()
    {
        if (QuestionLayer.IsVisible && Questions.DataContext is TabViewModel tab)
            foreach (var q in tab.OwnQuestions) q.PutAside = true;
        HideQuestion();
    }

    /// <summary>The asking tab left the visible panes: its question goes with it, but is not put aside.</summary>
    private void HideQuestionOfHiddenTab()
    {
        if (Questions.DataContext is TabViewModel asking && !_paneViews.Any(p => p.IsVisible && p.Model?.Tab == asking)) HideQuestion();
    }

    private void HideQuestion()
    {
        if (!QuestionLayer.IsVisible) return;
        QuestionLayer.IsVisible = false;
        Questions.DataContext = null;
        FocusTerminal();
    }

    /// <summary>#433: opens the focused pane's ⋮ More actions menu (Rensa, Sammanfatta, Stäng av).</summary>
    internal void OpenMoreMenu() => FocusedPaneView?.OpenMoreMenu();

    /// <summary>
    /// A click on Rensa or Sammanfatta (#390, #398) in the focused pane: sent at once on an idle tab (Sammanfatta), a wait of that kind
    /// cancelled, or the question shown below the ⋮ button. The keyboard goes back to the terminal unless the question opened.
    /// </summary>
    internal TerminalViewModel.ContextClick ClickContext(string kind) =>
        FocusedPaneView?.ClickContext(kind) ?? TerminalViewModel.ContextClick.Blocked;

    /// <summary>Opens the focused pane's question for <paramref name="kind"/>: Rensa's confirmation on an idle tab, else wait, now or cancel.</summary>
    internal void AskContext(TerminalViewModel model, string kind) => FocusedPaneView?.AskContext(model, kind);

    /// <summary>The answer to the focused pane's open question (<see cref="TerminalPaneView.AnswerContext"/>).</summary>
    internal bool AnswerContext(ContextCommand.Choice choice) => FocusedPaneView?.AnswerContext(choice) ?? false;

    /// <summary>Shows the focused pane's agent and model menu (#394) as a click on its button does.</summary>
    internal void OpenAgentMenu() => FocusedPaneView?.OpenAgentMenu();

    internal ToggleButton SummaryButton => MonitorButton;

    /// <summary>
    /// The keyboard goes to the active terminal when the view opens, switches tab or moves focus between panes.
    /// A tab that shows no terminal gives it to the pane or view itself.
    /// </summary>
    internal void FocusTerminal()
    {
        if (QuestionLayer.IsVisible) return;
        if (FocusedPaneView is { } pane) pane.FocusTerminal();
        else Focus(NavigationMethod.Pointer);
    }
}

/// <summary>One keycap token inside a keyboard shortcuts row (#405).</summary>
public sealed record ShortcutKeyToken(string Text, bool ShowSeparator);

/// <summary>One row in the terminal view's keyboard shortcuts flyout (#405).</summary>
public sealed class TerminalShortcutRow(IReadOnlyList<string> keys, string description, IReadOnlyList<string>? altKeys = null)
{
    public IReadOnlyList<ShortcutKeyToken> Keys { get; } = Tokenize(keys);
    public IReadOnlyList<ShortcutKeyToken> AltKeys { get; } = altKeys is { Count: > 0 } ? Tokenize(altKeys) : [];
    public bool HasAltKeys => AltKeys.Count > 0;
    public string Description { get; } = description;
    public string AccessibleName { get; } = $"{string.Join(" / ", altKeys is { Count: > 0 } ? keys.Concat(altKeys) : keys)}: {description}";

    private static IReadOnlyList<ShortcutKeyToken> Tokenize(IReadOnlyList<string> items) =>
        items.Select((text, i) => new ShortcutKeyToken(text, i > 0)).ToList();
}
