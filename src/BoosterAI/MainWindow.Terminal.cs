using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// The embedded terminal view (#367, #399): a click on a running tab's Project cell, and every show-terminal path while WSL is hidden
/// (#368, <see cref="MainViewModel.EmbeddedTerminalRequested"/>), replaces the main page's content with <see cref="TerminalView"/>.
/// Supports both the classic 1-pane view and multi-pane layouts (persisted in <see cref="AppConfig.TerminalLayout"/>, automatically
/// adapted to smaller windows without overwriting the saved preference and restored when the window grows back). Each pane owns its
/// own CLI's size while WSL is hidden and releases it on close, switch or shrink; no tab is ever shown in two panes at once (picking an
/// already-shown tab swaps the two panes). When the window changes size and the chosen layout cannot hold all running tabs, the view
/// grows to the layout that shows the most of them (#436, <see cref="TerminalLayout.AutoLayoutForResize"/>) without saving it.
/// </summary>
public partial class MainWindow
{
    private readonly List<TerminalViewModel?> _panes = [];
    private readonly List<TabViewModel> _hiddenPaneTabs = [];
    private TerminalLayoutSpec _effectiveLayout = TerminalLayout.Single;
    private int _focusedPane;
    private bool _terminalOpen;
    private Func<TabViewModel, TerminalViewModel>? _modelFactory;
    private (IInputElement? Focus, Vector Offset)? _terminalReturn;

    /// <summary>
    /// The layout picked automatically after a window resize (#436), shown instead of the chosen <see cref="MainViewModel.TerminalLayout"/>;
    /// null shows the chosen one. Kept in memory only (never saved), across closing and reopening the view, until the user picks a
    /// layout, or a resize or reopen finds the chosen layout holds all running tabs again.
    /// </summary>
    private string? _autoLayoutId;

    /// <summary>The window's layout size (zoom included) the automatic layout last looked at: only a change from it counts as a resize.</summary>
    private Size _autoLayoutWindowSize;
    private DispatcherTimer? _autoLayoutTimer;

    /// <summary>How long the window size must stay still before the automatic layout looks at it (#436), so a drag does not flap.</summary>
    internal static TimeSpan AutoLayoutDelay { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>The layout the view resolves against: the automatic one (#436) if any, else the chosen one.</summary>
    private string BaseTerminalLayoutId => _autoLayoutId ?? _vm.TerminalLayout;

    /// <summary>The automatic layout's id while one is shown instead of the chosen layout (tests).</summary>
    internal string? AutoTerminalLayoutId => _autoLayoutId;

    /// <summary>The tab the focused pane shows; null while the terminal view is closed or the focused pane is empty.</summary>
    internal TabViewModel? TerminalViewTab => TerminalModel?.Tab;

    /// <summary>The focused pane's model; null while the terminal view is closed or the focused pane is empty.</summary>
    internal TerminalViewModel? TerminalModel =>
        _terminalOpen && _focusedPane >= 0 && _focusedPane < _panes.Count ? _panes[_focusedPane] : null;

    /// <summary>All currently displayed pane models in slot order (tests).</summary>
    internal IReadOnlyList<TerminalViewModel?> TerminalPaneModels => _panes;

    internal TerminalLayoutSpec EffectiveTerminalLayout => _effectiveLayout;

    internal TerminalView TerminalViewControl => TerminalPage;

    /// <summary>Raised when the terminal view opens for a tab (tests).</summary>
    internal event Action<TabViewModel>? TerminalViewOpened;

    internal Func<PaneShell, string, TerminalViewModel> MaintenanceReopenShell { get; set; } = (shell, distro) => TerminalViewModel.ForShell(shell, distro);

    private void SetUpTerminalView()
    {
        var maintenanceShells = new List<(int Index, TerminalViewModel Model)>();
        var detachedShells = new List<(DetachedTerminalWindow Window, TerminalViewModel Model)>();
        var maintenanceDistro = "";
        _vm.MaintenanceRestart.ExternalIdle = () => !OpenShells().Any(m => m.Shell == PaneShell.WSL);
        _vm.MaintenanceRestart.ShellNames = () => OpenShells().Any(m => m.Shell == PaneShell.WSL) ? Loc.Get("maintenanceRestart.shells") : "";
        _vm.MaintenanceRestart.Persist = () =>
        {
            _vm.Save();
            maintenanceDistro = _vm.MaintenanceRestart.Distro;
            maintenanceShells = _panes.Select((m, i) => (Index: i, Model: m)).Where(p => p.Model?.Shell == PaneShell.WSL)
                .Select(p => (p.Index, p.Model!)).ToList();
            detachedShells = _detached.SelectMany(w => w.Panes.OfType<TerminalViewModel>().Where(m => m.Shell == PaneShell.WSL).Select(m => (w, m))).ToList();
        };
        _vm.MaintenanceRestart.RestoreShells = () =>
        {
            // WSL's restart ended the shells that were kept out of sight too.
            foreach (var (index, model) in _keptShells.Where(p => p.Value.Shell == PaneShell.WSL).ToList())
            {
                model.Dispose();
                _keptShells.Remove(index);
            }
            foreach (var shell in _backgroundShells.Where(m => m.Shell == PaneShell.WSL).ToList())
            {
                shell.Dispose();
                _backgroundShells.Remove(shell);
            }
            var focused = _focusedPane;
            var failed = new List<(int Index, TerminalViewModel Model)>();
            foreach (var (index, model) in maintenanceShells)
                if (index < _panes.Count && ReferenceEquals(_panes[index], model))
                {
                    model.Dispose();
                    _panes[index] = MaintenanceReopenShell(PaneShell.WSL, maintenanceDistro);
                    TerminalPage.UpdatePane(index, _panes[index], TerminalTabs(), InactiveTerminalTabs(TerminalTabs()));
                    if (!_panes[index]!.ShellStarted) failed.Add((index, _panes[index]!));
                }
            _focusedPane = focused;
            TerminalPage.SetFocusedPane(focused, focusKeyboard: false);
            maintenanceShells = failed;
            var failedDetached = new List<(DetachedTerminalWindow, TerminalViewModel)>();
            foreach (var (window, model) in detachedShells.Where(s => s.Window.Panes.Contains(s.Model)))
            {
                var reopened = MaintenanceReopenShell(PaneShell.WSL, maintenanceDistro);
                window.ReplaceShell(model, reopened);
                if (!reopened.ShellStarted) failedDetached.Add((window, reopened));
            }
            detachedShells = failedDetached;
            return failed.Count + failedDetached.Count > 0 ? Loc.Get("maintenanceRestart.shells") + ": " + Loc.Get("maintenanceRestart.noAnswer") : "";
        };
        _vm.EmbeddedTerminalRequested += OnEmbeddedTerminalRequested;
        _vm.PropertyChanged += OnTerminalVmPropertyChanged;
        _vm.Tabs.CollectionChanged += OnTerminalTabsChanged;
        TerminalPage.SummaryButton.DataContext = _vm;
        TerminalPage.BackRequested += CloseTerminalView;
        TerminalPage.SwitchRequested += tab => SwitchPaneTab(0, tab);
        TerminalPage.PaneSwitchRequested += (index, tab) => SwitchPaneTab(index, tab);
        TerminalPage.StatisticsRequested += index => ShowPaneStatistics(index);
        _vm.PaneStatisticsShown = statistics => TerminalPage.ShowsStatistics(statistics) || _detached.Any(w => w.View.ShowsStatistics(statistics));
        TerminalPage.WebpageRequested += ShowPaneWebpage;
        TerminalPage.IssueflowRequested += index => ShowPaneIssueflow(index);
        TerminalPage.ShellRequested += (index, shell, restart) => ShowPaneShell(index, shell, restart);
        TerminalPage.PaneClearRequested += index => ClearPaneTab(index);
        TerminalPage.PaneMoveRequested += (from, to) => SwapPanes(from, to);
        TerminalPage.PaneStepRequested += StepPane;
        TerminalPage.PaneStartInactiveRequested += StartInactiveTabInPane;
        TerminalPage.PaneTabsRefreshRequested += RefreshTerminalTabPickers;
        TerminalPage.StepRequested += StepTerminalView;
        TerminalPage.PickerRequested += tab => _ = OpenAgentModelPickerAsync(tab, TerminalPage.FocusedPaneView?.FindControl<Button>("AgentButton"));
        TerminalPage.RestartRequested += OnTerminalRestartRequested;
        TerminalPage.TurnOffRequested += TurnOffFromPane;
        TerminalPage.IssuesRequested += tab => IssueListWindow.Show(this, _vm, tab);
        TerminalPage.OpenInTerminalRequested += OpenInWindowsTerminal;
        TerminalPage.LayoutChosen += SetTerminalLayout;
        TerminalPage.SavedPaneSizes = () => _vm.PaneSizes;
        TerminalPage.PanesResized += _vm.SavePaneSizes;
        TerminalPage.FocusedPaneChanged += idx => _focusedPane = Math.Clamp(idx, 0, Math.Max(0, _panes.Count - 1));
        TerminalPage.ViewSizeChanged += OnTerminalViewSizeChanged;
        TerminalPage.PaneRestored += () => OnTerminalViewSizeChanged(TerminalPage.AvailableSize());
        TerminalPage.UsageRequested += (tab, from, method, resources) => OpenUsageDetail(tab, from, method, showResourceHistory: resources);
        AddHandler(KeyDownEvent, OnMainPageTabKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Closed += (_, _) =>
        {
            _vm.EmbeddedTerminalRequested -= OnEmbeddedTerminalRequested;
            _vm.PropertyChanged -= OnTerminalVmPropertyChanged;
            _vm.Tabs.CollectionChanged -= OnTerminalTabsChanged;
            CloseTerminalView();
        };
        SetUpDetachedPanes();
    }

    /// <summary>
    /// #433: the ⋮ menu's Stäng av unticks the tab exactly as its checkbox on the main page does. #466/#476: once the turn-off is
    /// confirmed, the panes that showed the tab go back to their empty state at once. Closing an agent's tab first runs its save turn
    /// (save, commit, push), which can take minutes or stop for the user's attention, so waiting for the session to end left the pane
    /// on the old session as though nothing had happened. The close goes on in the background: its progress shows on the tab's row
    /// and in its progress dialog, and the tab stays in the pane pickers until it has closed. A cancelled question keeps the pane.
    /// </summary>
    internal async void TurnOffFromPane(TabViewModel tab)
    {
        await UntickAsync(tab);
        if (!tab.Enabled) EmptyPanesOf(tab);
    }

    /// <summary>
    /// Screenshots (--fake-turned-off, #466, #476): the tab of pane <paramref name="paneIndex"/> (the focused pane when null) was just
    /// turned off with ⋮ Stäng av: unticked, its save turn under way (the row's close progress) and its panes already empty.
    /// </summary>
    internal void ShowSampleTurnedOff(int? paneIndex)
    {
        var index = paneIndex ?? _focusedPane;
        if (!_terminalOpen || index < 0 || index >= _panes.Count || _panes[index]?.Tab is not { } tab) return;
        tab.Enabled = false;
        tab.SetCloseProgress(Loc.Get("close.phase.Saving"));
        EmptyPanesOf(tab);
    }

    /// <summary>#466: every pane that shows <paramref name="tab"/> becomes an empty pane; the other panes and their sessions stay.</summary>
    private void EmptyPanesOf(TabViewModel tab)
    {
        EmptyDetachedOf(tab);
        if (!_terminalOpen) return;
        var emptied = new List<int>();
        for (var i = 0; i < _panes.Count; i++)
        {
            if (_panes[i]?.Tab != tab) continue;
            _panes[i]!.Dispose();
            _panes[i] = null;
            emptied.Add(i);
        }
        if (emptied.Count == 0) return;
        var active = TerminalTabs();
        if (!_effectiveLayout.IsMulti)
        {
            TerminalPage.ShowLayout(TerminalLayout.Single, _vm.TerminalLayout, _panes, 0, active);
            Dispatcher.UIThread.Post(TerminalPage.FocusTerminal, DispatcherPriority.Loaded);
            return;
        }
        var inactive = InactiveTerminalTabs(active);
        foreach (var i in emptied)
        {
            TerminalPage.UpdatePane(i, null, active, inactive);
            PersistTerminalPaneTabs(clearedSlot: i);
        }
        TerminalPage.UpdateTabs(active, inactive);
    }

    /// <summary>The terminal view's ↻ restart button (#411): runs the same restart/cancel/reload path as the main row's ↻ button.</summary>
    private async void OnTerminalRestartRequested(TabViewModel tab)
    {
        await RestartTabAsync(tab);
        if (_terminalOpen && TerminalViewTab == tab) Dispatcher.UIThread.Post(TerminalPage.FocusTerminal);
    }

    private void OnEmbeddedTerminalRequested(TabViewModel tab) =>
        Dispatcher.UIThread.Post(() => OpenTerminalView(tab, (TerminalViewModel?)null));

    /// <summary>
    /// Whether the embedded terminal view sets <paramref name="tab"/>'s CLI size (#368, #566, #582): on Windows for windowless tabs or while WSL is hidden
    /// (where <see cref="TerminalHider"/> hides and shows existing Windows Terminal windows), on Linux when the tab was started
    /// headless (<see cref="TabTrack.Headless"/>; legacy sessions without that flag fall back to <paramref name="terminalsHidden"/>).
    /// </summary>
    internal static bool OwnsTerminalSizeFor(TabViewModel? tab, bool terminalsHidden, bool hiderSupported, bool isWindows) =>
        hiderSupported && (isWindows ? terminalsHidden || tab?.Track?.Headless == true : tab?.Track?.Headless ?? terminalsHidden);

    /// <summary>Platform check for <see cref="OwnsTerminalSize(TabViewModel?)"/>; tests override it to exercise Windows behavior on Linux.</summary>
    internal Func<bool> IsWindowsTerminalPlatform { get; set; } = OperatingSystem.IsWindows;

    private bool OwnsTerminalSize(TabViewModel? tab) =>
        OwnsTerminalSizeFor(tab, _vm.TerminalsHidden, TerminalHider.Supported, IsWindowsTerminalPlatform());

    private void OnTerminalVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.TerminalsHidden)) SyncDetachedOwnsSize();
        if (!_terminalOpen) return;
        if (e.PropertyName == nameof(MainViewModel.TerminalsHidden))
        {
            var changed = false;
            foreach (var m in _panes)
                if (m is { Tab: not null })
                {
                    var owns = OwnsTerminalSize(m.Tab);
                    if (m.OwnsSize == owns) continue;
                    m.OwnsSize = owns;
                    changed = true;
                }
            if (changed) TerminalPage.ResendSize();
        }
        else if (e.PropertyName == nameof(MainViewModel.TerminalLayout))
        {
            _autoLayoutId = null;
            ReconcileTerminalLayout(TerminalPage.AvailableSize());
        }
    }

    /// <summary>Running tabs the switcher offers (those with a terminal, plus any currently shown tabs), in the main list's order.</summary>
    private IReadOnlyList<TabViewModel> TerminalTabs(TabViewModel? extra = null) => TerminalTabsFor(_panes, extra);

    /// <summary>The switcher's running tabs in the window that shows <paramref name="panes"/> (#761).</summary>
    internal IReadOnlyList<TabViewModel> TerminalTabsFor(IReadOnlyList<TerminalViewModel?> panes, TabViewModel? extra = null)
    {
        var shown = new HashSet<TabViewModel>(panes.Where(m => m?.Tab is not null).Select(m => m!.Tab!));
        if (extra is not null) shown.Add(extra);
        return _vm.Tabs.Where(t => t.HasOpenTerminal || shown.Contains(t)).ToList();
    }

    /// <summary>Inactive tabs (not currently open or shown in a pane), listed below the divider in multi-pane pickers (#416).</summary>
    internal IReadOnlyList<TabViewModel> InactiveTerminalTabs(IReadOnlyList<TabViewModel> active)
    {
        var set = new HashSet<TabViewModel>(active);
        return _vm.Tabs.Where(t => !set.Contains(t)).ToList();
    }

    /// <summary>Withdraw all live Issueflow views, including hidden ones, as soon as access is removed.</summary>
    internal void SetIssueflowEnabled(bool enabled)
    {
        if (TerminalPage.IssueflowEnabled == enabled) return;
        TerminalPage.IssueflowEnabled = enabled;
        // #773: also in windows of their own, which can show Issueflow too.
        foreach (var window in _detached.ToList()) window.SetIssueflowEnabled(enabled);
        if (!_terminalOpen) return;

        if (!enabled && _panes.Any(m => m?.IsIssueflow == true))
        {
            for (var i = 0; i < _panes.Count; i++)
            {
                if (_panes[i] is not { IsIssueflow: true } issueflow) continue;
                issueflow.Dispose();
                _panes[i] = null;
            }
            // Keep the focus and maximized slot, even in a layout that shrank to one pane.
            var active = TerminalTabs();
            TerminalPage.ShowLayout(_effectiveLayout, _vm.TerminalLayout, _panes, _focusedPane, active, InactiveTerminalTabs(active));
        }
        else if (enabled && _effectiveLayout.IsMulti && _modelFactory is null && RefillIssueflowSlots() is { Count: > 0 } refilled)
        {
            // #746: empty panes whose saved slot is Issueflow show it again, e.g. once the account is validated after the view opened.
            var active = TerminalTabs();
            var inactive = InactiveTerminalTabs(active);
            foreach (var i in refilled) TerminalPage.UpdatePane(i, _panes[i], active, inactive);
            TerminalPage.UpdateTabs(active, inactive);
        }
        else RefreshTerminalTabPickers();
    }

    private List<int> RefillIssueflowSlots()
    {
        var refilled = new List<int>();
        var saved = _vm.TerminalPaneTabs;
        for (var i = 0; i < _panes.Count && i < saved.Count; i++)
        {
            if (_panes[i] is not null || saved[i].Trim() != TerminalLayout.IssueflowSlotId || IssueflowDetached) continue;
            _panes[i] = TerminalViewModel.ForIssueflow();
            refilled.Add(i);
        }
        return refilled;
    }

    private void RefreshTerminalTabPickers()
    {
        if (!_terminalOpen) return;
        var active = TerminalTabs();
        TerminalPage.UpdateTabs(active, InactiveTerminalTabs(active));
    }

    private TerminalViewModel CreateTerminalModel(TabViewModel tab)
    {
        var model = _modelFactory?.Invoke(tab) ?? TerminalViewModel.For(tab);
        model.Paths ??= _vm.TerminalPathsFor(tab);
        model.OwnsSize = OwnsTerminalSize(tab);
        model.TrackChanged += () => SyncPaneOwnsSize(model);
        return model;
    }

    private void SyncPaneOwnsSize(TerminalViewModel model)
    {
        if (model.IsShell || model.IsUtility) return;
        var detached = _detached.FirstOrDefault(w => w.Panes.Contains(model));
        if (!_terminalOpen && detached is null) return;
        var owns = OwnsTerminalSize(model.Tab);
        if (model.OwnsSize == owns) return;
        model.OwnsSize = owns;
        if (detached is not null) { detached.View.ResendSize(); return; }
        var index = _panes.IndexOf(model);
        if (index >= 0) TerminalPage.ResendPaneSize(index);
    }

    /// <summary>
    /// The tab shortcut (#380, #387) walks <see cref="TerminalInput.StepTab{T}"/>'s cycle in 1-pane mode and on the main page:
    /// the main page, then each tab with a terminal in the main list's order, and round.
    /// </summary>
    internal void StepTerminalView(int step)
    {
        if (step == 0) return;
        if (_terminalOpen && _effectiveLayout.IsMulti)
        {
            if (_panes.Count == 0) return;
            var nextPane = ((_focusedPane + step) % _panes.Count + _panes.Count) % _panes.Count;
            _focusedPane = nextPane;
            TerminalPage.SetFocusedPane(nextPane, focusKeyboard: true);
            return;
        }
        var current = TerminalViewTab;
        // An empty 1-pane view (#466) steps from the main page's place in the cycle, as a shell pane does.
        if (current is null && !MainPage.IsVisible && !_terminalOpen) return;
        if (TerminalInput.StepTab(_vm.Tabs, current, step, RunsHere) is { } next) OpenTerminalView(next, (TerminalViewModel?)null);
        else if (_terminalOpen) CloseTerminalView();
    }

    /// <summary>
    /// The tab shortcut on the main page (#387), taken before the focused control and Avalonia's focus traversal (which would move
    /// the keyboard on Ctrl+Tab) see it. #440: while the terminal view shows, its own shortcuts are taken here too, at the window, so
    /// they work wherever the keyboard is: on the terminal, on a header control, or on nothing (after the control that had it went
    /// away), where the view's own handler never saw them and Avalonia moved the focus on Ctrl+Tab instead.
    /// </summary>
    private void OnMainPageTabKey(object? sender, KeyEventArgs e)
    {
        if (_vm.SystemUpdate.IsWindowOpen) return; // #468: the locked pages take no shortcut
        if (_terminalOpen)
        {
            if (TerminalPage.IsVisible) TerminalPage.HandleViewKey(e);
            return;
        }
        if (!MainPage.IsVisible || TerminalInput.TabStep(e.Key, e.KeyModifiers) is not (not 0 and var step)) return;
        e.Handled = true;
        StepTerminalView(step);
    }

    /// <summary>Opens (or switches) the terminal view to <paramref name="tab"/>.</summary>
    internal void OpenTerminalView(TabViewModel tab) => OpenTerminalView(tab, (TerminalViewModel?)null);

    /// <summary>The view with <paramref name="model"/> (a screenshot's sample) instead of the tab's mirror.</summary>
    internal void OpenTerminalView(TabViewModel tab, TerminalViewModel? model) =>
        OpenTerminalView(tab, model is null ? null : (Func<TabViewModel, TerminalViewModel>)(t => t == tab ? model : TerminalViewModel.For(t)));

    /// <summary>Opens the terminal view using <paramref name="modelFactory"/> for each pane's model (screenshots & tests).</summary>
    internal void OpenTerminalView(TabViewModel tab, Func<TabViewModel, TerminalViewModel>? modelFactory)
    {
        if (!_vm.Tabs.Contains(tab)) return;
        // #761: the user moved it to a window of its own: that one comes forward. Picking the tab in a pane moves it back.
        if (modelFactory is null && ActivateDetached(tab)) return;
        CloseUsageDetail();
        CloseAccountStatistics();
        CloseStatusPeek(restoreFocus: false);
        _modelFactory = modelFactory;

        if (_terminalOpen)
        {
            // Already open: in multi-pane mode focus the pane already showing this tab (if any), else switch the focused pane to it.
            var existing = _panes.FindIndex(m => m?.Tab == tab);
            if (existing >= 0 && modelFactory is null)
            {
                _focusedPane = existing;
                TerminalPage.SetFocusedPane(existing, focusKeyboard: true);
                return;
            }
            if (_effectiveLayout.IsMulti)
            {
                SwitchPaneTab(_focusedPane, tab);
                return;
            }
            // 1-pane switch.
            if (_panes.Count > 0) _panes[0]?.Dispose();
            _panes.Clear();
            _panes.Add(CreateTerminalModel(tab));
            _focusedPane = 0;
            TerminalPage.ShowLayout(TerminalLayout.Single, _vm.TerminalLayout, _panes, 0, TerminalTabs(tab));
            TerminalViewOpened?.Invoke(tab);
            Dispatcher.UIThread.Post(TerminalPage.FocusTerminal, DispatcherPriority.Loaded);
            return;
        }

        _terminalReturn = (FocusManager?.GetFocusedElement(), ListScroll.Offset);
        _hiddenPaneTabs.Clear();
        var (cellW, cellH) = TerminalCanvas.BaseCellMetrics();
        // An automatic layout from an earlier resize (#436) stays only while the chosen layout still cannot hold all running tabs.
        if (_autoLayoutId is not null && _vm.Tabs.Count(RunsHere) <= TerminalLayout.Get(_vm.TerminalLayout).PaneCount)
            _autoLayoutId = null;
        _autoLayoutWindowSize = ZoomLayoutSize;
        _effectiveLayout = TerminalLayout.Resolve(BaseTerminalLayoutId, TerminalPage.AvailableSize(), cellW, cellH);

        DisposePanes();
        if (_effectiveLayout.IsMulti)
        {
            var running = _vm.Tabs.Where(RunsHere).ToList();
            // #746: panes that showed Issueflow or Statistik keep their place and show it again.
            var utility = _modelFactory is null ? TerminalLayout.UtilitySlots(_vm.TerminalPaneTabs, _effectiveLayout.PaneCount) : [];
            var plan = TerminalLayout.PlanPanes(_effectiveLayout.PaneCount, tab, _vm.TerminalPaneTabs, running, t => t.Id, utility);
            for (var i = 0; i < plan.Tabs.Count; i++)
                _panes.Add(plan.Tabs[i] is { } slotTab ? CreateTerminalModel(slotTab)
                    : utility.Contains(i) ? CreateUtilityModel(_vm.TerminalPaneTabs[i].Trim()) : null);
            _focusedPane = plan.FocusedPane;
        }
        else
        {
            _panes.Add(CreateTerminalModel(tab));
            _focusedPane = 0;
        }
        _terminalOpen = true;
        if (_effectiveLayout.IsMulti && _effectiveLayout.Id == _vm.TerminalLayout && _modelFactory is null)
            PersistTerminalPaneTabs();
        var initialActive = TerminalTabs(tab);
        TerminalPage.ShowLayout(_effectiveLayout, _vm.TerminalLayout, _panes, _focusedPane, initialActive, InactiveTerminalTabs(initialActive));
        // #746: an Issueflow pane that was maximized when the view closed is maximized again.
        if (_effectiveLayout.IsMulti && _modelFactory is null && _vm.IssueflowView.Maximized
            && _panes.FindIndex(m => m?.IsIssueflow == true) is >= 0 and var issueflowPane)
        {
            _focusedPane = issueflowPane;
            TerminalPage.ToggleMaximizedPane(issueflowPane);
        }
        MainPage.IsVisible = false;
        TerminalPage.IsVisible = true;
        // Enter goes to the agent, never to the main page's default button.
        LaunchButton.IsDefault = false;
        TerminalViewOpened?.Invoke(tab);
        Dispatcher.UIThread.Post(TerminalPage.FocusTerminal, DispatcherPriority.Loaded);
    }

    /// <summary>Sets the user's preferred layout (saved to config) and applies it immediately if it fits.</summary>
    internal void SetTerminalLayout(string layoutId)
    {
        var normalized = TerminalLayout.Normalize(layoutId);
        // The user's pick replaces any automatic layout (#436).
        _autoLayoutId = null;
        TerminalPage.RestoreMaximizedPane();
        _vm.TerminalLayout = normalized;
        if (_terminalOpen)
        {
            ReconcileTerminalLayout(TerminalPage.AvailableSize());
            if (_effectiveLayout.IsMulti && _effectiveLayout.Id == _vm.TerminalLayout)
                PersistTerminalPaneTabs();
        }
    }

    private void PersistTerminalPaneTabs(int? clearedSlot = null, (int, int)? swappedSlots = null)
    {
        if (!_effectiveLayout.IsMulti) return;
        var current = _panes.Select(SlotId).ToList();
        // #746: a saved utility slot is kept like a stopped tab's, e.g. while Issueflow is off or the layout has shrunk.
        var known = new HashSet<string>(_vm.Tabs.Select(t => t.Id), StringComparer.Ordinal)
            { TerminalLayout.IssueflowSlotId, TerminalLayout.StatisticsSlotId, TerminalLayout.WebpageSlotId };
        var preferredCount = TerminalLayout.Get(_vm.TerminalLayout).PaneCount;
        var previous = _vm.TerminalPaneTabs.ToList();
        if (clearedSlot is { } idx && idx >= 0 && idx < previous.Count) previous[idx] = "";
        // #616: a swap carries a remembered (stopped) tab's slot along with the pane, so it is not left behind.
        if (swappedSlots is var (a, b) && a >= 0 && b >= 0 && a < previous.Count && b < previous.Count) (previous[a], previous[b]) = (previous[b], previous[a]);
        var merged = TerminalLayout.MergeSavedPaneTabs(current, previous, known, preferredCount);
        _vm.SetTerminalPaneTabs(merged);
    }

    /// <summary>#746: the saved slot entry of a pane: its tab's ID, or the utility pane it shows; null for an empty pane or a shell.</summary>
    private static string? SlotId(TerminalViewModel? model) => model switch
    {
        { Tab: { } tab } => tab.Id,
        { IsWebpage: true } => TerminalLayout.WebpageSlotId,
        { IsIssueflow: true } => TerminalLayout.IssueflowSlotId,
        { IsStatistics: true } => TerminalLayout.StatisticsSlotId,
        _ => null,
    };

    /// <summary>#746: the utility pane a saved slot keeps; null (an empty pane) for Issueflow while it is off.</summary>
    private TerminalViewModel? CreateUtilityModel(string slotId) => slotId switch
    {
        // #773: not while a window of its own shows Issueflow, which is in one pane at a time.
        TerminalLayout.IssueflowSlotId when TerminalPage.IssueflowEnabled && !IssueflowDetached => TerminalViewModel.ForIssueflow(),
        TerminalLayout.WebpageSlotId when !WebpageDetached => TerminalViewModel.ForWebpage(_vm),
        TerminalLayout.StatisticsSlotId => TerminalViewModel.ForStatistics(_vm, sample: false),
        _ => null,
    };

    private void OnTerminalViewSizeChanged(Size size)
    {
        // #532: a maximized pane keeps its hidden layout through a resize; the layout adapts once the pane is restored.
        if (!_terminalOpen || TerminalPage.IsPaneMaximized) return;
        ReconcileTerminalLayout(size);
        // Only a change of the window's own size or zoom counts as a resize for the automatic layout (#436), not the view's first
        // layout pass; it looks once the size has been still for AutoLayoutDelay.
        var window = ZoomLayoutSize;
        if (Math.Abs(window.Width - _autoLayoutWindowSize.Width) < 0.5 && Math.Abs(window.Height - _autoLayoutWindowSize.Height) < 0.5) return;
        _autoLayoutTimer ??= CreateAutoLayoutTimer();
        _autoLayoutTimer.Stop();
        _autoLayoutTimer.Interval = AutoLayoutDelay;
        _autoLayoutTimer.Start();
    }

    private DispatcherTimer CreateAutoLayoutTimer()
    {
        var timer = new DispatcherTimer();
        timer.Tick += (_, _) => FlushTerminalAutoLayout();
        return timer;
    }

    /// <summary>The view grown to <paramref name="layoutId"/> as after a resize (#436, screenshots).</summary>
    internal void ShowSampleAutoLayout(string layoutId)
    {
        _autoLayoutId = TerminalLayout.Normalize(layoutId);
        ReconcileTerminalLayout(TerminalPage.AvailableSize());
    }

    /// <summary>
    /// Runs a pending automatic layout check now (the debounce timer's tick; tests). After a window resize, if the chosen layout
    /// cannot hold all running tabs, shows the layout that fits and shows the most of them (#436); otherwise the chosen layout.
    /// </summary>
    internal void FlushTerminalAutoLayout()
    {
        if (_autoLayoutTimer is not { IsEnabled: true }) return;
        _autoLayoutTimer.Stop();
        if (!_terminalOpen || TerminalPage.IsPaneMaximized) return;
        _autoLayoutWindowSize = ZoomLayoutSize;
        var size = TerminalPage.AvailableSize();
        if (size is not { Width: > 0, Height: > 0 }) return;
        var (cellW, cellH) = TerminalCanvas.BaseCellMetrics();
        var running = _vm.Tabs.Count(RunsHere);
        _autoLayoutId = TerminalLayout.AutoLayoutForResize(_vm.TerminalLayout, running, size, cellW, cellH, _effectiveLayout.Id)?.Id;
        ReconcileTerminalLayout(size);
    }

    /// <summary>
    /// Resolves the effective layout for <paramref name="viewSize"/> against the saved <see cref="MainViewModel.TerminalLayout"/>.
    /// Plans the panes with <see cref="TerminalLayout.PlanLayoutChange{T}"/> (#709): the focused pane stays visible, running tabs keep
    /// their places, hidden running tabs (the most recently hidden first) fill empty panes and panes of stopped tabs. Panes that lose
    /// their tab are disposed (releasing their CLI sizes) and their tabs remembered as hidden. The chosen layout saves the new
    /// placement; never overwrites <see cref="MainViewModel.TerminalLayout"/>.
    /// </summary>
    internal void ReconcileTerminalLayout(Size viewSize)
    {
        if (!_terminalOpen) return;
        var (cellW, cellH) = TerminalCanvas.BaseCellMetrics();
        var target = TerminalLayout.Resolve(BaseTerminalLayoutId, viewSize, cellW, cellH);
        if (target.Id == _effectiveLayout.Id) return;

        // #709: every layout change plans all panes: the focused pane, running tabs in their places, then hidden running tabs
        // (the most recently hidden first) in empty panes and panes of stopped tabs, then stopped tabs, then empty panes.
        var pinned = new HashSet<int>(Enumerable.Range(0, _panes.Count).Where(i => _panes[i] is { IsShell: true } or { IsUtility: true }));
        var current = _panes.Select(m => m is { IsShell: false } ? m.Tab : null).ToList();
        // #761: a tab in a window of its own stays there: its saved slot is free for another.
        var here = _vm.Tabs.Where(t => !IsDetached(t)).ToList();
        var hiddenOrder = _hiddenPaneTabs.Where(here.Contains).Concat(here).ToList();
        var plan = TerminalLayout.PlanLayoutChange(target.PaneCount, current, pinned, _focusedPane, _vm.TerminalPaneTabs, here,
            hiddenOrder, t => t.Id, t => t.HasOpenTerminal);
        var existingByTab = new Dictionary<TabViewModel, TerminalViewModel>();
        foreach (var m in _panes)
            if (m is { IsShell: false, Tab: { } t }) existingByTab.TryAdd(t, m);
        var newPanes = new List<TerminalViewModel?>(target.PaneCount);
        for (var i = 0; i < target.PaneCount; i++)
        {
            if (plan.KeptPanes[i] >= 0) newPanes.Add(_panes[plan.KeptPanes[i]]);
            else if (plan.Tabs[i] is not { } t) newPanes.Add(null);
            else if (existingByTab.TryGetValue(t, out var existing)) newPanes.Add(existing);
            // A remembered stopped tab without a pane keeps its slot as an empty pane, as when the view opens.
            else newPanes.Add(t.HasOpenTerminal ? CreateTerminalModel(t) : null);
        }
        var reused = new HashSet<TerminalViewModel>(newPanes.OfType<TerminalViewModel>());
        var shownSet = new HashSet<TabViewModel>(newPanes.Where(m => m is { IsShell: false }).Select(m => m!.Tab).OfType<TabViewModel>());
        // Displaced tabs go to the front of _hiddenPaneTabs in pane order, so growing back restores them first.
        var newlyHidden = current.OfType<TabViewModel>().Where(t => !shownSet.Contains(t)).Distinct().ToList();
        foreach (var m in _panes)
            if (m is not null && !reused.Contains(m)) m.Dispose();
        _hiddenPaneTabs.RemoveAll(t => newlyHidden.Contains(t) || shownSet.Contains(t));
        _hiddenPaneTabs.InsertRange(0, newlyHidden);
        _panes.Clear();
        _panes.AddRange(newPanes);
        _focusedPane = plan.FocusedPane;

        _effectiveLayout = target;
        var activeAfter = TerminalTabs();
        TerminalPage.ShowLayout(_effectiveLayout, _vm.TerminalLayout, _panes, _focusedPane, activeAfter, InactiveTerminalTabs(activeAfter));
        TerminalPage.ResendSize();
        // #709: the chosen layout saves its new placement; an automatic or shrunk layout leaves the saved one as it is (#409, #436).
        if (_effectiveLayout.IsMulti && _effectiveLayout.Id == _vm.TerminalLayout && _modelFactory is null) PersistTerminalPaneTabs();
        Dispatcher.UIThread.Post(TerminalPage.FocusTerminal, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Switches pane <paramref name="paneIndex"/> to <paramref name="tab"/>. If <paramref name="tab"/> is already shown in another pane,
    /// swaps the two panes directly (preserving emulator state and resending sizes); otherwise replaces pane <paramref name="paneIndex"/>'s
    /// model (releasing the old tab's CLI size).
    /// </summary>
    internal void SwitchPaneTab(int paneIndex, TabViewModel tab, bool keepShell = false)
    {
        if (!_terminalOpen || !_vm.Tabs.Contains(tab) || paneIndex < 0 || paneIndex >= _panes.Count) return;
        if (_panes[paneIndex]?.Tab == tab) return;

        var other = _panes.FindIndex(m => m?.Tab == tab);
        if (other >= 0 && other != paneIndex)
        {
            (_panes[paneIndex], _panes[other]) = (_panes[other], _panes[paneIndex]);
            var tabs = TerminalTabs();
            var inactive = InactiveTerminalTabs(tabs);
            TerminalPage.UpdatePane(paneIndex, _panes[paneIndex], tabs, inactive);
            TerminalPage.UpdatePane(other, _panes[other], tabs, inactive);
            TerminalPage.ResendPaneSize(paneIndex);
            TerminalPage.ResendPaneSize(other);
            _focusedPane = paneIndex;
            TerminalPage.SetFocusedPane(paneIndex, focusKeyboard: true);
            PersistTerminalPaneTabs();
            return;
        }

        _hiddenPaneTabs.Remove(tab);
        LeavePane(paneIndex, keepShell);
        // #761: from the window of its own that shows it, as it is; that window closes with its last pane.
        _panes[paneIndex] = TakeDetached(tab) ?? CreateTerminalModel(tab);
        _focusedPane = paneIndex;
        var allTabs = TerminalTabs(tab);
        var inactiveTabs = InactiveTerminalTabs(allTabs);
        if (!_effectiveLayout.IsMulti)
        {
            TerminalPage.ShowLayout(TerminalLayout.Single, _vm.TerminalLayout, _panes, 0, allTabs, inactiveTabs);
            TerminalViewOpened?.Invoke(tab);
            Dispatcher.UIThread.Post(TerminalPage.FocusTerminal, DispatcherPriority.Loaded);
            return;
        }
        TerminalPage.UpdatePane(paneIndex, _panes[paneIndex], allTabs, inactiveTabs);
        TerminalPage.UpdateTabs(allTabs, inactiveTabs);
        TerminalPage.ResendPaneSize(paneIndex);
        TerminalPage.SetFocusedPane(paneIndex, focusKeyboard: true);
        PersistTerminalPaneTabs();
    }

    /// <summary>
    /// #616: pane <paramref name="from"/> and pane <paramref name="to"/> swap places (the drag handle's drop, Flytta till, Alt+Left/Right on
    /// the handle). Only the pane list changes: both models move as they are, so their sessions, emulator state and tab processes keep running,
    /// and each pane view just shows the other model (no model is created, disposed or restarted, no native window is touched). Either pane
    /// may be empty or a terminal. The new order is saved in <see cref="AppConfig.TerminalPaneTabs"/>; the focus follows the moved pane.
    /// </summary>
    internal bool SwapPanes(int from, int to)
    {
        if (!_terminalOpen || !_effectiveLayout.IsMulti || from == to || from < 0 || to < 0 || from >= _panes.Count || to >= _panes.Count) return false;
        (_panes[from], _panes[to]) = (_panes[to], _panes[from]);
        // A shell the user stepped past stays with its pane too.
        var hadFrom = _keptShells.Remove(from, out var keptFrom);
        var hadTo = _keptShells.Remove(to, out var keptTo);
        if (hadFrom) _keptShells[to] = keptFrom!;
        if (hadTo) _keptShells[from] = keptTo!;
        var tabs = TerminalTabs();
        var inactive = InactiveTerminalTabs(tabs);
        TerminalPage.UpdatePane(from, _panes[from], tabs, inactive);
        TerminalPage.UpdatePane(to, _panes[to], tabs, inactive);
        TerminalPage.ResendPaneSize(from);
        TerminalPage.ResendPaneSize(to);
        _focusedPane = to;
        TerminalPage.SetFocusedPane(to, focusKeyboard: true);
        PersistTerminalPaneTabs(swappedSlots: (from, to));
        return true;
    }

    /// <summary>Opens a pane's shell; tests replace it so none starts.</summary>
    internal Func<PaneShell, string, TerminalViewModel> OpenPaneShell { get; set; } = (shell, distro) => TerminalViewModel.ForShell(shell, distro);

    /// <summary>The shells the user stepped past (#543), by pane: alive until the pane shows them again or the view closes.</summary>
    private readonly Dictionary<int, TerminalViewModel> _keptShells = [];

    private IEnumerable<TerminalViewModel> OpenShells() => _panes.OfType<TerminalViewModel>().Where(m => m.IsShell).Concat(_keptShells.Values)
        .Concat(_backgroundShells).Concat(_detached.SelectMany(w => w.Panes).OfType<TerminalViewModel>().Where(m => m.IsShell));

    /// <summary>The pane's session ends, except a shell the user has typed in when <paramref name="keepShell"/>: what runs in it goes on.</summary>
    private void LeavePane(int index, bool keepShell)
    {
        if (_panes[index] is not { } model) return;
        if (!keepShell || model is not { IsShell: true, ShellUsed: true }) { model.Dispose(); return; }
        if (_keptShells.Remove(index, out var older)) older.Dispose();
        _keptShells[index] = model;
    }

    private TerminalViewModel? TakeKeptShell(int index)
    {
        // A layout with fewer panes can leave one without its pane: any pane takes it.
        var from = _keptShells.ContainsKey(index) ? index : _keptShells.Keys.Where(i => i >= _panes.Count).DefaultIfEmpty(-1).First();
        return _keptShells.Remove(from, out var kept) ? kept : TakeBackgroundShell();
    }

    /// <summary>
    /// #543, #547: the focused pane shows the next or previous running tab not shown in another pane, the terminal or a special pane
    /// (with several panes), in the picker's order. Other panes stay untouched; inactive tabs are passed over and never started.
    /// </summary>
    internal void StepPane(int step)
    {
        if (!_terminalOpen || step == 0 || _panes.Count == 0) return;
        var index = _effectiveLayout.IsMulti ? Math.Clamp(_focusedPane, 0, _panes.Count - 1) : 0;
        var shownElsewhere = _panes.Where((_, i) => i != index).Select(m => m?.Tab).OfType<TabViewModel>().ToHashSet();
        var choices = PaneTabChoice.BuildChoices(TerminalTabs().Where(tab => !shownElsewhere.Contains(tab) && !IsDetached(tab)).ToList(), [],
            includeEmpty: _effectiveLayout.IsMulti, issueflowEnabled: TerminalPage.IssueflowEnabled && !IssueflowDetached
                && !_panes.Where((_, i) => i != index).Any(m => m?.IsIssueflow == true)); // #773: as a tab shown elsewhere, it is passed over
        if (WebpageShown && _panes[index]?.IsWebpage != true)
            choices = choices.Where(c => !c.IsWebpage).ToList();
        if (PaneTabChoice.Step(choices, _panes[index], step) is not { } choice) return;
        if (choice.Tab is { } tab) SwitchPaneTab(index, tab, keepShell: true);
        else if (choice.IsStatistics) ShowPaneStatistics(index, keepShell: true);
        else if (choice.IsWebpage) SetUtilityPane(index, PaneTabChoice.Kind.Webpage, true);
        else if (choice.IsIssueflow) ShowPaneIssueflow(index, keepShell: true);
        else if (choice.IsEmpty) ClearPaneTab(index, keepShell: true);
        else ShowPaneShell(index, PaneShellSession.Choices[0]);
    }

    internal void ShowPaneShell(int index, PaneShell shell, bool restart = false, bool sample = false)
    {
        if (!_terminalOpen || index < 0 || index >= _panes.Count || (!restart && _panes[index]?.Shell == shell)) return;
        // The terminal again, by the keys or the picker: the shell that was stepped past, with what runs in it.
        var kept = restart || sample || _panes[index]?.IsShell == true ? null : TakeKeptShell(index);
        _panes[index]?.Dispose();
        _panes[index] = kept ?? (sample ? TerminalViewModel.ForShell(shell, _vm.WslDistro, sample) : OpenPaneShell(shell, _vm.WslDistro));
        _focusedPane = index;
        var active = TerminalTabs();
        if (_effectiveLayout.IsMulti)
        {
            var inactive = InactiveTerminalTabs(active);
            TerminalPage.UpdatePane(index, _panes[index], active, inactive);
            TerminalPage.UpdateTabs(active, inactive);
            TerminalPage.SetFocusedPane(index, focusKeyboard: true);
            if (!sample) PersistTerminalPaneTabs(clearedSlot: index);
        }
        else TerminalPage.ShowLayout(_effectiveLayout, _vm.TerminalLayout, _panes, index, active);
        Dispatcher.UIThread.Post(TerminalPage.FocusTerminal, DispatcherPriority.Loaded);
    }

    /// <summary>Replaces the pane with statistics without closing its tab.</summary>
    internal void ShowPaneStatistics(int index, bool keepShell = false, bool sample = false) =>
        SetUtilityPane(index, PaneTabChoice.Kind.Statistics, keepShell, sample);

    internal void ShowPaneWebpage(int index) => SetUtilityPane(index, PaneTabChoice.Kind.Webpage, false);

    internal void ShowPaneIssueflow(int index, bool keepShell = false, bool sample = false) =>
        SetUtilityPane(index, PaneTabChoice.Kind.Issueflow, keepShell, sample);

    internal void ClearPaneTab(int paneIndex, bool keepShell = false) =>
        SetUtilityPane(paneIndex, PaneTabChoice.Kind.Empty, keepShell);

    private void SetUtilityPane(int paneIndex, PaneTabChoice.Kind kind, bool keepShell, bool sample = false)
    {
        if (!_terminalOpen || !_effectiveLayout.IsMulti || paneIndex < 0 || paneIndex >= _panes.Count) return;
        if (kind == PaneTabChoice.KindOf(_panes[paneIndex])) return;
        if (kind == PaneTabChoice.Kind.Issueflow && !TerminalPage.IssueflowEnabled) return;
        // #773: Issueflow is in one pane at a time: shown in another pane here, the two swap, as a tab's panes do; shown in a window of
        // its own, it moves here from there.
        if (kind == PaneTabChoice.Kind.Issueflow && _panes.FindIndex(m => m?.IsIssueflow == true) is >= 0 and var shown)
        {
            SwapPanes(shown, paneIndex);
            return;
        }
        if (kind == PaneTabChoice.Kind.Webpage && _panes.FindIndex(m => m?.IsWebpage == true) is >= 0 and var web)
        {
            SwapPanes(web, paneIndex);
            return;
        }
        LeavePane(paneIndex, keepShell);
        _panes[paneIndex] = kind switch
        {
            PaneTabChoice.Kind.Webpage => TakeDetachedWebpage() ?? TerminalViewModel.ForWebpage(_vm),
            PaneTabChoice.Kind.Statistics => TerminalViewModel.ForStatistics(_vm, sample),
            PaneTabChoice.Kind.Issueflow => TakeDetachedIssueflow() ?? TerminalViewModel.ForIssueflow(),
            _ => null,
        };
        _focusedPane = paneIndex;
        var active = TerminalTabs();
        var inactive = InactiveTerminalTabs(active);
        TerminalPage.UpdatePane(paneIndex, _panes[paneIndex], active, inactive);
        TerminalPage.UpdateTabs(active, inactive);
        TerminalPage.SetFocusedPane(paneIndex, focusKeyboard: true);
        if (!sample) PersistTerminalPaneTabs(clearedSlot: paneIndex);
    }

    /// <summary>Ticks an inactive tab, starts it up and shows it directly in pane <paramref name="paneIndex"/> (#416).</summary>
    internal void StartInactiveTabInPane(int paneIndex, TabViewModel tab)
    {
        if (!_terminalOpen || !_effectiveLayout.IsMulti || !_vm.Tabs.Contains(tab) || paneIndex < 0 || paneIndex >= _panes.Count) return;
        if (!tab.Enabled) tab.Enabled = true;
        if (!tab.HasOpenTerminal) _vm.StartOrReopenTab(tab);
        SwitchPaneTab(paneIndex, tab);
    }

    /// <summary>Back to the main page; every pane's CLI gets its terminal's own size back.</summary>
    internal void CloseTerminalView()
    {
        if (!_terminalOpen) return;
        // #746: remembered before the panes go; a sample view (screenshots, tests) leaves it as it was.
        if (_modelFactory is null && _effectiveLayout.IsMulti)
            _vm.IssueflowView.Maximized = TerminalPage.IsPaneMaximized && _panes.ElementAtOrDefault(TerminalPage.FocusedPaneIndex)?.IsIssueflow == true;
        _terminalOpen = false;
        _autoLayoutTimer?.Stop();
        _modelFactory = null;
        DisposePanes();
        _hiddenPaneTabs.Clear();
        _focusedPane = 0;
        _effectiveLayout = TerminalLayout.Single;
        TerminalPage.Show(null, []);
        TerminalPage.IsVisible = false;
        var back = _terminalReturn;
        _terminalReturn = null;
        if (_terminalBehindUsage)
        {
            // #482: a usage page is shown over it; that page stays and its Tillbaka goes to the main page.
            DetachTerminalFromUsagePage(back);
            return;
        }
        MainPage.IsVisible = true;
        LaunchButton.IsDefault = true;
        if (back is not { } r) return;
        ListScroll.Offset = r.Offset;
        Dispatcher.UIThread.Post(() =>
        {
            ListScroll.Offset = r.Offset;
            if (r.Focus is InputElement { IsEffectivelyVisible: true } element) element.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void DropKeptShells()
    {
        foreach (var m in _keptShells.Values) m.Dispose();
        _keptShells.Clear();
    }

    private void DisposePanes()
    {
        foreach (var m in _panes) m?.Dispose();
        _panes.Clear();
        DropKeptShells();
    }

    private void OnTerminalTabsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnDetachedTabsChanged();
        if (!_terminalOpen) return;
        _hiddenPaneTabs.RemoveAll(t => !_vm.Tabs.Contains(t));
        var changed = false;
        for (var i = 0; i < _panes.Count; i++)
        {
            if (_panes[i]?.Tab is { } tab && !_vm.Tabs.Contains(tab))
            {
                _panes[i]!.Dispose();
                _panes[i] = null;
                changed = true;
            }
        }
        if (!_effectiveLayout.IsMulti)
        {
            if (_panes.Count == 0 || _panes[0] is null) CloseTerminalView();
            else TerminalPage.UpdateTabs(TerminalTabs());
            return;
        }
        if (_panes.All(m => m is null) && !_vm.Tabs.Any(t => t.HasOpenTerminal))
        {
            CloseTerminalView();
            return;
        }
        if (changed)
        {
            var tabs = TerminalTabs();
            var inactive = InactiveTerminalTabs(tabs);
            for (var i = 0; i < _panes.Count; i++) TerminalPage.UpdatePane(i, _panes[i], tabs, inactive);
        }
        else
        {
            RefreshTerminalTabPickers();
        }
    }

    /// <summary>
    /// A tab without a mirror: show it in Windows Terminal. With WSL hidden that means showing the windows again (#368), which is what
    /// the button says it does.
    /// </summary>
    private void OpenInWindowsTerminal(TabViewModel tab)
    {
        CloseTerminalView();
        if (_vm.TerminalsHidden) _vm.TerminalsHidden = false;
        if (tab.CanShowTerminal) ShowTerminal(tab);
    }

    /// <summary>Whether <paramref name="source"/> is in the row's Project cell (the name and the space beside it, #367).</summary>
    internal static bool IsProjectCell(Border row, Visual? source)
    {
        for (var v = source; v is not null && !ReferenceEquals(v, row); v = v.GetVisualParent())
            if (v is StyledElement el && el.Classes.Contains("project-cell")) return true;
        return false;
    }
}
