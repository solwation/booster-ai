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
/// The embedded terminal view (#367, #399) inside the main window. Supports both the classic 1-pane view and multi-pane layouts
/// (2 side by side, 2 stacked, 3 panes, 2×2, 3×2) driven by one shared timer (33 ms normal, 10 ms while any pane is typing, #385).
/// Raises <see cref="BackRequested"/> for Back and Ctrl+Shift+W (Esc goes to the agent), <see cref="SwitchRequested"/> /
/// <see cref="PaneSwitchRequested"/> when a tab switcher picks a tab, <see cref="StepRequested"/> in 1-pane mode (in multi-pane
/// mode Ctrl+PgUp/PgDn and Ctrl+(Shift+)Tab move focus between panes without leaving the view), <see cref="LayoutChosen"/> when
/// the user picks a layout, <see cref="ChangeRequested"/> when the agent/model menu changes a tab, and
/// <see cref="OpenInTerminalRequested"/> for a tab without a mirror.
/// </summary>
public partial class TerminalView : UserControl
{
    /// <summary>The timer's pace: <see cref="Normal"/>, and <see cref="Fast"/> while any pane has <see cref="TerminalViewModel.Typing"/> (#385).</summary>
    internal static readonly TimeSpan Normal = TimeSpan.FromMilliseconds(33), Fast = TimeSpan.FromMilliseconds(10);
    private readonly DispatcherTimer _timer = new() { Interval = Normal };
    private readonly List<TerminalViewModel> _inputModels = [];
    private readonly List<TerminalPaneView> _paneViews = [];
    private TerminalViewModel? _shown;
    private TerminalLayoutSpec _effectiveLayout = TerminalLayout.Single;
    private string _preferredLayoutId = TerminalLayout.SingleId;
    private int _focusedPaneIndex;
    private bool _active;
    private bool _switching;
    private Size _sized;
    private bool _picking;
    private bool _zoomBound;

    public TerminalView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Tick();
        Canvas.CloseRequested += () => BackRequested?.Invoke();
        ActualThemeVariantChanged += (_, _) =>
        {
            Canvas.RefreshPalette();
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
        ZoomableWindow.ForwardZoomKeys(AgentMenuPanel, OwnerWindow);
        ZoomableWindow.ForwardZoomKeys(ContextQuestion, OwnerWindow);
        ZoomableWindow.ForwardZoomKeys(ShortcutsPanel, OwnerWindow);
        ZoomableWindow.ForwardZoomKeys(Messages, OwnerWindow);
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
        ForwardF1(AgentMenuPanel, () => AgentButton.Flyout?.Hide());
        ForwardF1(ContextQuestion, () => FlyoutBase.GetAttachedFlyout(MoreButton)?.Hide());
        ForwardF1(Messages, () => QuestionButton.Flyout?.Hide());
        // #386, #417: answering a question, Esc or its expiry closes the question flyout and returns focus to the terminal.
        Questions.Answered += () => { QuestionButton.Flyout?.Hide(); Dispatcher.UIThread.Post(FocusTerminal); };
        Questions.Emptied += () => { QuestionButton.Flyout?.Hide(); if (KeyboardInMessagesOrNowhere()) FocusTerminal(); };
        Messages.AddHandler(KeyDownEvent, OnMessagesKey, RoutingStrategies.Tunnel);
        UpdateLayoutHeader();
    }

    internal event Action? BackRequested;
    internal event Action? FullScreenRequested;
    internal event Action<TabViewModel>? SwitchRequested;
    internal event Action<int, TabViewModel>? PaneSwitchRequested;
    internal event Action<int>? PaneClearRequested;
    internal event Action<int, TabViewModel>? PaneStartInactiveRequested;
    internal event Action? PaneTabsRefreshRequested;
    /// <summary>The previous (-1) or next (+1) tab with a terminal was asked for by its shortcut (1-pane mode).</summary>
    internal event Action<int>? StepRequested;
    internal event Action<TabViewModel>? OpenInTerminalRequested;
    /// <summary>
    /// The header's menu changed the tab's agent, account or model (#394), already set on the tab as the main window's boxes set it:
    /// the owner restarts it as the row's restart button does (<c>MainWindow.RestartTabAsync</c>), then gives the keyboard back.
    /// </summary>
    internal event Action<TabViewModel>? ChangeRequested;
    /// <summary>The header's ↻ restart button was clicked (#411): runs <c>MainWindow.RestartTabAsync</c> (restart, reload or cancel pending wait).</summary>
    internal event Action<TabViewModel>? RestartRequested;
    /// <summary>#433: the ⋮ menu's Stäng av, handled as an untick of the tab's checkbox on the main page.</summary>
    internal event Action<TabViewModel>? TurnOffRequested;
    internal event Action<string>? LayoutChosen;
    internal event Action<int>? FocusedPaneChanged;
    internal event Action<Size>? ViewSizeChanged;

    internal TerminalLayoutSpec EffectiveLayout => _effectiveLayout;
    internal string PreferredLayoutId => _preferredLayoutId;
    internal int FocusedPaneIndex => _focusedPaneIndex;
    internal IReadOnlyList<TerminalPaneView> PaneViews => _paneViews;
    internal TerminalPaneView? FocusedPaneView =>
        _effectiveLayout.IsMulti && _focusedPaneIndex >= 0 && _focusedPaneIndex < _paneViews.Count ? _paneViews[_focusedPaneIndex] : null;

    internal TerminalCanvas TerminalCanvas => FocusedPaneView?.TerminalCanvas ?? Canvas;

    /// <summary>Available area (DIPs) inside this view (falls back to parent/window zoomed layout size when hidden or before first layout pass).</summary>
    internal Size AvailableSize()
    {
        if (IsVisible && Bounds.Size is { Width: > 0, Height: > 0 } own) return own;
        if (Parent is Visual { Bounds.Size: { Width: > 0, Height: > 0 } parent }) return parent;
        if (TopLevel.GetTopLevel(this) is ZoomableWindow { ZoomLayoutSize: { Width: > 0, Height: > 0 } layout })
            return new Size(Math.Max(0, layout.Width - TerminalLayout.WindowHorizontalPadding), Math.Max(0, layout.Height - TerminalLayout.WindowVerticalPadding));
        if (TopLevel.GetTopLevel(this) is { ClientSize: { Width: > 0, Height: > 0 } client })
            return new Size(Math.Max(0, client.Width - TerminalLayout.WindowHorizontalPadding), Math.Max(0, client.Height - TerminalLayout.WindowVerticalPadding));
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
            _shown = null;
            _focusedPaneIndex = 0;
            _timer.Interval = Normal;
            _timer.Stop();
            CloseShortcuts();
            QuestionButton.Flyout?.Hide();
            DataContext = null;
            Canvas.Model = null;
            ClearPaneViews();
            SetModeVisibility(multi: false);
            UpdateLayoutHeader();
            return;
        }

        _active = true;
        _timer.Interval = Normal;
        _focusedPaneIndex = Math.Clamp(focusedIndex, 0, models.Count - 1);

        if (!effective.IsMulti)
        {
            ClearPaneViews();
            SetModeVisibility(multi: false);
            var model = models[0];
            _shown = model;
            TrackInput(model);
            DataContext = model;
            Canvas.Model = model;
            _switching = true;
            TabSwitch.ItemsSource = tabs;
            TabSwitch.SelectedItem = model?.Tab;
            _switching = false;
            _sized = default;
            if (model is not null)
            {
                AutomationProperties.SetName(Canvas, Loc.Format("terminal.name", model.Title));
                Canvas.RefreshPalette();
            }
            UpdateLayoutHeader();
            if (IsShortcutsOpen) ShortcutsList.ItemsSource = BuildShortcutRows();
            _timer.Start();
            Tick();
            return;
        }

        // Multi-pane mode: tear down single-pane canvas binding and populate PaneGrid.
        _shown = null;
        Canvas.Model = null;
        _sized = default;
        SetModeVisibility(multi: true);
        EnsurePaneGrid(effective);
        for (var i = 0; i < _paneViews.Count; i++)
        {
            var m = i < models.Count ? models[i] : null;
            TrackInput(m);
            _paneViews[i].Show(m, tabs, inactiveTabs);
            _paneViews[i].IsPaneFocused = i == _focusedPaneIndex;
        }
        DataContext = _focusedPaneIndex < models.Count ? models[_focusedPaneIndex] : null;
        UpdateLayoutHeader();
        if (IsShortcutsOpen) ShortcutsList.ItemsSource = BuildShortcutRows();
        _timer.Start();
        Tick();
    }

    /// <summary>Updates the switcher lists across the view without disrupting active panes.</summary>
    internal void UpdateTabs(IReadOnlyList<TabViewModel> tabs, IReadOnlyList<TabViewModel>? inactiveTabs = null)
    {
        if (!_effectiveLayout.IsMulti)
        {
            _switching = true;
            try
            {
                TabSwitch.ItemsSource = tabs;
                TabSwitch.SelectedItem = _shown?.Tab;
            }
            finally { _switching = false; }
            return;
        }
        foreach (var pane in _paneViews) pane.UpdateTabs(tabs, inactiveTabs);
    }

    /// <summary>Updates one pane's model in place (e.g. after a tab switch or swap) and keeps the shared timer's input hooks in sync.</summary>
    internal void UpdatePane(int index, TerminalViewModel? model, IReadOnlyList<TabViewModel> tabs, IReadOnlyList<TabViewModel>? inactiveTabs = null)
    {
        if (!_effectiveLayout.IsMulti || index < 0 || index >= _paneViews.Count) return;
        var old = _paneViews[index].Model;
        _paneViews[index].Show(model, tabs, inactiveTabs);
        if (old is not null && !_paneViews.Any(p => ReferenceEquals(p.Model, old))) UntrackInput(old);
        TrackInput(model);
        if (index == _focusedPaneIndex) DataContext = model;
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
        DataContext = _paneViews[index].Model;
        if (changed) FocusedPaneChanged?.Invoke(index);
        if (focusKeyboard) _paneViews[index].FocusTerminal();
    }

    private void SetModeVisibility(bool multi)
    {
        TopRow.Margin = multi ? new Thickness(0, 0, 0, 10) : new Thickness(0, 0, 0, 14);
        TopRow.ColumnDefinitions[0].Width = multi ? GridLength.Star : GridLength.Auto;
        TopRow.ColumnDefinitions[1].Width = multi ? GridLength.Auto : GridLength.Star;
        TopRow.ColumnDefinitions[2].Width = multi ? GridLength.Star : GridLength.Auto;
        SingleHeader.IsVisible = !multi;
        MultiHeader.IsVisible = multi;
        TerminalZoomControl.IsVisible = multi && _zoomBound;
        SingleFrame.IsVisible = !multi;
        PaneGrid.IsVisible = multi;
        SingleFooter.IsVisible = !multi;
        if (multi) QuestionButton.Flyout?.Hide();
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
        MultiLayoutTitle.Text = _effectiveLayout.Label;
        MultiAdaptedNote.Text = adapted ? Loc.Format(grown ? "terminal.layout.grown" : "terminal.layout.adapted", _effectiveLayout.Label, preferred.Label) : "";
        MultiAdaptedNote.IsVisible = adapted;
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
            var slot = layout.Slots[i];
            var pane = new TerminalPaneView { PaneIndex = i };
            pane.FocusRequested += OnPaneFocusRequested;
            pane.SwitchRequested += (p, tab) => PaneSwitchRequested?.Invoke(p.PaneIndex, tab);
            pane.ClearRequested += p => PaneClearRequested?.Invoke(p.PaneIndex);
            pane.StartInactiveRequested += (p, tab) => PaneStartInactiveRequested?.Invoke(p.PaneIndex, tab);
            pane.TabsRefreshRequested += _ => PaneTabsRefreshRequested?.Invoke();
            pane.ChangeRequested += (_, tab) => ChangeRequested?.Invoke(tab);
            pane.RestartRequested += (_, tab) => RestartRequested?.Invoke(tab);
            pane.TurnOffRequested += (_, tab) => TurnOffRequested?.Invoke(tab);
            pane.OpenInTerminalRequested += (_, tab) => OpenInTerminalRequested?.Invoke(tab);
            pane.CloseRequested += () => BackRequested?.Invoke();
            pane.ShortcutsRequested += ToggleShortcuts;
            Grid.SetColumn(pane, slot.Column);
            Grid.SetRow(pane, slot.Row);
            Grid.SetColumnSpan(pane, slot.ColumnSpan);
            Grid.SetRowSpan(pane, slot.RowSpan);
            PaneGrid.Children.Add(pane);
            _paneViews.Add(pane);
        }
    }

    private void ClearPaneViews()
    {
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

    /// <summary>One step of the view's single shared timer: the size while the view owns it, then each mirror (tests call it directly).</summary>
    internal void Tick()
    {
        if (!_active) return;
        if (!_effectiveLayout.IsMulti)
        {
            if (_shown is not { } model) return;
            if (_timer.Interval == Fast && !model.Typing) _timer.Interval = Normal;
            if (model.OwnsSize && Canvas.Bounds.Size is { Width: > 0, Height: > 0 } size && size != _sized)
            {
                _sized = size;
                var (cols, rows) = Canvas.GridSize(size);
                model.ViewSize(cols, rows);
            }
            model.RefreshContext();
            Canvas.Tick();
            return;
        }
        var anyTyping = false;
        foreach (var pane in _paneViews)
        {
            pane.Tick();
            if (pane.Model?.Typing == true) anyTyping = true;
        }
        if (_timer.Interval == Fast && !anyTyping) _timer.Interval = Normal;
    }

    /// <summary>A key or paste went out in any pane: poll fast until its echo had time to come back (the interval restarts the timer).</summary>
    private void OnInput()
    {
        if (_timer.IsEnabled && _timer.Interval != Fast) _timer.Interval = Fast;
    }

    /// <summary>Whether the timer runs at the typing pace (tests).</summary>
    internal bool FastPace => _timer.Interval == Fast;

    /// <summary>The view owns the size again (or panes were swapped/resized): the next tick sends each pane's size.</summary>
    internal void ResendSize()
    {
        _sized = default;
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
        var (cellW, cellH) = TerminalCanvas.BaseCellMetrics();
        var firstPortrait = TerminalLayout.All.FirstOrDefault(l => l.Portrait);
        return TerminalLayout.All.Select(spec =>
        {
            var fits = TerminalLayout.Fits(spec, size, cellW, cellH);
            var minWin = TerminalLayout.MinWindowSize(spec, cellW, cellH);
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
        return
        [
            new(["Ctrl+Tab", "Ctrl+Shift+Tab"], Loc.Get(multi ? "terminal.shortcuts.switchPane" : "terminal.shortcuts.switchTab"), ["Ctrl+PgDn", "Ctrl+PgUp"]),
            new(["Ctrl+Shift+C"], Loc.Get("terminal.shortcuts.copy")),
            new(SplitKeys("terminal.shortcuts.paste.keys"), Loc.Get("terminal.shortcuts.paste")),
            new(SplitKeys("terminal.shortcuts.scroll.keys"), Loc.Get("terminal.shortcuts.scroll")),
            new(["Ctrl+Shift+A"], Loc.Get(multi ? "terminal.shortcuts.agent.multi" : "terminal.shortcuts.agent")),
            new(["Ctrl +", "−", "0"], Loc.Get("terminal.shortcuts.zoom")),
            new(["F11"], Loc.Get("terminal.shortcuts.fullscreen")),
            new(["Ctrl+Shift+W"], Loc.Get("terminal.shortcuts.close")),
            new(["F1"], Loc.Get("terminal.shortcuts.help")),
        ];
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

    /// <summary>The usage tooltip (#381) fits the window, as the row's popup does (MainWindow.OnStatusTipOpening).</summary>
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

    private void OnSwitch(object? sender, SelectionChangedEventArgs e)
    {
        if (_switching || TabSwitch.SelectedItem is not TabViewModel tab || tab == _shown?.Tab) return;
        SwitchRequested?.Invoke(tab);
    }

    /// <summary>Takes the view's shortcuts before the terminal (or any other control in the view) sees them.</summary>
    private void OnTabKey(object? sender, KeyEventArgs e)
    {
        if (!_active) return;
        var mods = e.KeyModifiers & ~KeyModifiers.Meta;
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

    /// <summary>Opens the focused pane's question flyout and puts keyboard focus in its first answer control (#386, #417).</summary>
    internal void FocusQuestion()
    {
        if (_effectiveLayout.IsMulti) { FocusedPaneView?.FocusQuestion(); return; }
        if (_shown?.Tab is not { HasTerminalQuestions: true }) return;
        QuestionButton.Flyout?.ShowAt(QuestionButton);
        Dispatcher.UIThread.Post(() => Questions.FocusContent(), DispatcherPriority.Loaded);
    }

    internal void OpenQuestion() => FocusQuestion();

    private void OnQuestionFlyoutOpened(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => Questions.FocusContent(), DispatcherPriority.Loaded);

    private void OnQuestionFlyoutClosed(object? sender, EventArgs e)
    {
        if (_active && !_effectiveLayout.IsMulti)
            Dispatcher.UIThread.Post(() =>
            {
                if (_active && !_effectiveLayout.IsMulti && QuestionButton.Flyout is not { IsOpen: true }) FocusTerminal();
            });
    }

    private void OnMessagesKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        QuestionButton.Flyout?.Hide();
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
        if (_shown?.Tab is { } tab) TurnOffRequested?.Invoke(tab);
    }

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
        if (_effectiveLayout.IsMulti) return FocusedPaneView?.ClickContext(kind) ?? TerminalViewModel.ContextClick.Blocked;
        if (_shown is not { } model) return TerminalViewModel.ContextClick.Blocked;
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
        // #433: the question opens below the ⋮ button once its menu has closed (a click on a menu item closes it).
        MoreButton.Flyout?.Hide();
        FlyoutBase.GetAttachedFlyout(MoreButton)?.ShowAt(MoreButton);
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
        if (_effectiveLayout.IsMulti) return FocusedPaneView?.AnswerContext(choice) ?? false;
        FlyoutBase.GetAttachedFlyout(MoreButton)?.Hide();
        var kind = _asking;
        _asking = null;
        var done = kind is not null && _shown is { } model && model.Answer(kind, choice);
        Dispatcher.UIThread.Post(FocusTerminal);
        return done;
    }

    /// <summary>Shows the header's menu (#394) as a click on the button does; <see cref="OnAgentMenuOpening"/> fills it.</summary>
    internal void OpenAgentMenu()
    {
        if (_effectiveLayout.IsMulti) { FocusedPaneView?.OpenAgentMenu(); return; }
        if (_shown?.Tab is null) return;
        AgentButton.Flyout?.ShowAt(AgentButton);
    }

    /// <summary>
    /// Fills the menu whichever way it opens (click, Ctrl+Shift+A, Enter on the button): the tab's agent choices (the Agent box's) and models
    /// (the Modell box's), the current ones chosen. Filling is no pick, and the keyboard goes into the current agent's entry.
    /// </summary>
    private void OnAgentMenuOpening(object? sender, EventArgs e)
    {
        if (_shown?.Tab is not { } tab) return;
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

    private void OnAgentMenuOpened(object? sender, EventArgs e) => AgentButton.Classes.Set("open", true);
    private void OnAgentMenuClosed(object? sender, EventArgs e) => AgentButton.Classes.Set("open", false);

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
        if (_effectiveLayout.IsMulti) return FocusedPaneView?.Pick(agent, model) ?? false;
        AgentButton.Flyout?.Hide();
        if (_shown?.Tab is not { } tab) return false;
        if (agent is not null) tab.SelectedAgentChoice = agent;
        else if (model is not null) tab.Model = model;
        var changed = tab.IsChanged;
        if (changed) ChangeRequested?.Invoke(tab);
        Dispatcher.UIThread.Post(FocusTerminal);
        return changed;
    }

    internal void BindZoom(MainViewModel vm)
    {
        _zoomBound = true;
        TerminalZoomControl.DataContext = vm;
        TerminalZoomControl.IsVisible = _effectiveLayout.IsMulti;
    }

    private void OnZoomOut(object? sender, RoutedEventArgs e)
    {
        (TerminalZoomControl.DataContext as MainViewModel)?.ZoomOut();
        Dispatcher.UIThread.Post(FocusTerminal);
    }

    private void OnZoomReset(object? sender, RoutedEventArgs e)
    {
        (TerminalZoomControl.DataContext as MainViewModel)?.ResetZoom();
        Dispatcher.UIThread.Post(FocusTerminal);
    }

    private void OnZoomIn(object? sender, RoutedEventArgs e)
    {
        (TerminalZoomControl.DataContext as MainViewModel)?.ZoomIn();
        Dispatcher.UIThread.Post(FocusTerminal);
    }

    private void OnRestart(object? sender, RoutedEventArgs e)
    {
        if (_shown?.Tab is { } tab) RestartRequested?.Invoke(tab);
    }

    private void OnOpenInTerminal(object? sender, RoutedEventArgs e)
    {
        if (_shown?.Tab is { } tab) OpenInTerminalRequested?.Invoke(tab);
    }

    /// <summary>
    /// The keyboard goes to the active terminal when the view opens, switches tab or moves focus between panes.
    /// A tab that shows no terminal gives it to the pane or view itself.
    /// </summary>
    internal void FocusTerminal()
    {
        if (_effectiveLayout.IsMulti)
        {
            if (FocusedPaneView is { } pane) pane.FocusTerminal();
            else Focus(NavigationMethod.Pointer);
            return;
        }
        if (!(Canvas.IsEffectivelyVisible && Canvas.Focus(NavigationMethod.Pointer))) Focus(NavigationMethod.Pointer);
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
