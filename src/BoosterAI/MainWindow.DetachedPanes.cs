using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// Panes in windows of their own (#761): the main window keeps the list of <see cref="DetachedTerminalWindow"/>s and hands pane models
/// over between them and its own terminal view, so a tab is shown in at most one pane over all windows and no session restarts.
/// </summary>
public partial class MainWindow : IPaneWindow, IOverNativePages
{
    IEnumerable<Visual> IOverNativePages.OverNativePages => [MonitorToast.Card, BoostCard.Card];

    private readonly List<DetachedTerminalWindow> _detached = [];
    /// <summary>Shells whose window closed (or that were stepped past there) without a free pane: they run until <b>Terminal</b> is picked.</summary>
    private readonly List<TerminalViewModel> _backgroundShells = [];
    private bool _discardDetached;

    internal IReadOnlyList<DetachedTerminalWindow> DetachedWindows => _detached;
    internal IReadOnlyList<TerminalViewModel> BackgroundShells => _backgroundShells;

    private void SetUpDetachedPanes()
    {
        TerminalPage.PaneDetachRequested += index => DetachPane(index);
        TerminalPage.PaneDroppedOutside += (index, at) => DetachPane(index, at);
        TerminalPage.OtherWindowAt = at => PaneDropSpotAt(at, this, TerminalPage.DraggedPaneIndex is { } dragged ? _panes.ElementAtOrDefault(dragged) : null);
        TerminalPage.PaneDroppedInOtherWindow += (index, spot) => MovePaneAcross(TerminalPage, index, spot);
        Activated += (_, _) => BringToFront(this);
        Closed += (_, _) =>
        {
            // BoosterAI exits: nothing goes back to a pane.
            _discardDetached = true;
            foreach (var window in _detached.ToList()) window.Close();
            foreach (var shell in _backgroundShells) shell.Dispose();
            _backgroundShells.Clear();
        };
    }

    /// <summary>The window a question belongs to: the detached window in use, else this one.</summary>
    private Window DialogOwner => _detached.FirstOrDefault(w => w.IsActive) ?? (Window)this;

    private bool IsDetached(TabViewModel tab) => _detached.Any(w => w.Shows(tab));

    /// <summary>Running tabs this window's terminal view may show by itself: not those the user moved to a window of their own.</summary>
    private bool RunsHere(TabViewModel tab) => tab.HasOpenTerminal && !IsDetached(tab);

    internal bool IsShownInAnyWindow(TabViewModel tab) => _panes.Any(m => m?.Tab == tab) || IsDetached(tab);

    /// <summary>
    /// Moves pane <paramref name="index"/> to a new window, at <paramref name="at"/> when it was dropped there (#771); Issueflow and Statistics
    /// too (#773). The 1-pane view closes with it; a pane of a layout becomes empty.
    /// </summary>
    internal DetachedTerminalWindow? DetachPane(int index, PixelPoint? at = null)
    {
        if (!_terminalOpen || _panes.ElementAtOrDefault(index) is null) return null;
        return OpenDetached(TakePane(index), this, at);
    }

    internal DetachedTerminalWindow OpenDetached(TerminalViewModel model, Window from, PixelPoint? at = null)
    {
        var window = new DetachedTerminalWindow(this, _vm, model);
        _detached.Add(window);
        window.PlaceNear(from, at);
        window.Show();
        BringToFront(window);
        RefreshTerminalTabPickers();
        UpdateCrossWindowDrag();
        return window;
    }

    /// <summary>#772: BoosterAI's windows, the one last brought forward first, so a point where windows overlap finds the one on top.</summary>
    private readonly List<Window> _windowOrder = [];

    internal void BringToFront(Window window)
    {
        _windowOrder.Remove(window);
        _windowOrder.Insert(0, window);
    }

    /// <summary>#772: a 1-pane view shows the drag handle while another window is open to drop its pane on.</summary>
    private void UpdateCrossWindowDrag() => TerminalPage.CrossWindowDrag = _detached.Count > 0;

    /// <summary>
    /// #772: what lies under the screen point <paramref name="at"/> in a BoosterAI window other than <paramref name="except"/>; null on none.
    /// The pane counts only if <paramref name="moving"/>, the dragged pane's model, can swap with what it shows (#773).
    /// </summary>
    internal PaneDropSpot? PaneDropSpotAt(PixelPoint at, Window except, TerminalViewModel? moving = null)
    {
        var windows = _windowOrder.Concat(_detached).Append(this).Distinct()
            .Where(w => w != except && w.IsVisible && w.WindowState != WindowState.Minimized && (w == this || _detached.Contains(w)));
        if (windows.FirstOrDefault(w => TerminalView.WindowContains(w, at)) is not { } window) return null;
        var view = window == this ? _terminalOpen ? TerminalPage : null : ((DetachedTerminalWindow)window).View;
        if (view is null || PaneWindowOf(view) is not { } host) return new PaneDropSpot(null, -1);
        var pane = view.PaneAt(window.PointToClient(at));
        var source = except as IPaneWindow;
        return new PaneDropSpot(view, pane >= 0 && pane < host.PaneCount
            && (source is null || CanExchange(source, moving, host, host.PaneModel(pane))) ? pane : -1);
    }

    /// <summary>#772: what a pane shows moves between windows; #773: Issueflow and Statistics too.</summary>
    internal static bool CanChangeWindow(TerminalViewModel? model) => model is not null;

    /// <summary>
    /// #773: <paramref name="moving"/> from <paramref name="source"/> can go to a pane of <paramref name="target"/> that shows
    /// <paramref name="other"/>, which goes back the other way (null: an empty pane takes it). Issueflow and Statistics go only where a window
    /// can show them: any pane of a window of its own, a pane of the main window's multi-pane layout, never its 1-pane view.
    /// </summary>
    private static bool CanExchange(IPaneWindow source, TerminalViewModel? moving, IPaneWindow target, TerminalViewModel? other) =>
        (moving is not { IsUtility: true } || target.HoldsUtility) && (other is not { IsUtility: true } || source.HoldsUtility);

    private IPaneWindow? PaneWindowOf(TerminalView view) =>
        view == TerminalPage ? _terminalOpen ? this : null : _detached.FirstOrDefault(w => w.View == view);

    /// <summary>
    /// #772: pane <paramref name="from"/> of <paramref name="fromView"/> was dropped on <paramref name="spot"/>, a pane of another window: an
    /// empty pane takes it, and one that shows something swaps with it, as two panes of one window do (#616). The models move as they
    /// are, so no session restarts; a detached window left without panes closes, and so does the main window's 1-pane view.
    /// </summary>
    internal bool MovePaneAcross(TerminalView fromView, int from, PaneDropSpot spot)
    {
        if (spot is not { View: { } toView, Pane: var to } || PaneWindowOf(fromView) is not { } source || PaneWindowOf(toView) is not { } target
            || source == target || from < 0 || from >= source.PaneCount || to < 0 || to >= target.PaneCount) return false;
        if (source.PaneModel(from) is not { } moving || !CanExchange(source, moving, target, target.PaneModel(to))) return false;
        var other = target.ExchangePane(to, moving);
        source.ExchangePane(from, other);
        RefreshTerminalTabPickers();
        foreach (var window in _detached) window.RefreshPickers();
        target.FocusPane(to);
        return true;
    }

    TerminalView? IPaneWindow.PaneView => _terminalOpen ? TerminalPage : null;
    bool IPaneWindow.HoldsUtility => _terminalOpen && _effectiveLayout.IsMulti;
    int IPaneWindow.PaneCount => _terminalOpen ? _panes.Count : 0;
    TerminalViewModel? IPaneWindow.PaneModel(int index) => _terminalOpen ? _panes.ElementAtOrDefault(index) : null;

    TerminalViewModel? IPaneWindow.ExchangePane(int index, TerminalViewModel? model)
    {
        var old = _panes[index];
        _panes[index] = model;
        if (model?.Tab is { } tab) _hiddenPaneTabs.Remove(tab);
        var active = TerminalTabs();
        var inactive = InactiveTerminalTabs(active);
        if (!_effectiveLayout.IsMulti)
        {
            // The 1-pane view closes when its pane leaves, as when it is detached.
            if (model is null) CloseTerminalView();
            else
            {
                TerminalPage.ShowLayout(TerminalLayout.Single, _vm.TerminalLayout, _panes, 0, active);
                TerminalPage.ResendSize();
            }
            return old;
        }
        TerminalPage.UpdatePane(index, model, active, inactive);
        TerminalPage.UpdateTabs(active, inactive);
        TerminalPage.ResendPaneSize(index);
        if (_modelFactory is null) PersistTerminalPaneTabs(clearedSlot: model is null ? index : null);
        return old;
    }

    void IPaneWindow.FocusPane(int index)
    {
        if (!_terminalOpen) return;
        Activate();
        if (!_effectiveLayout.IsMulti) { Dispatcher.UIThread.Post(TerminalPage.FocusTerminal, DispatcherPriority.Loaded); return; }
        _focusedPane = index;
        TerminalPage.SetFocusedPane(index, focusKeyboard: true);
    }

    private TerminalViewModel TakePane(int index)
    {
        var model = _panes[index]!;
        _panes[index] = null;
        if (!_effectiveLayout.IsMulti)
        {
            CloseTerminalView();
            return model;
        }
        var active = TerminalTabs();
        var inactive = InactiveTerminalTabs(active);
        TerminalPage.UpdatePane(index, null, active, inactive);
        TerminalPage.UpdateTabs(active, inactive);
        if (_modelFactory is null) PersistTerminalPaneTabs(clearedSlot: index);
        return model;
    }

    private TerminalViewModel? TakeDetached(TabViewModel tab) =>
        _detached.FirstOrDefault(w => w.Shows(tab))?.Take(tab);

    /// <summary>
    /// #773: the Issueflow pane's model for a pane that is to show it: the one another pane shows (in this window or one of its own), which
    /// becomes empty, or a new one. So Issueflow is in at most one pane over all windows, and its page moves along without reloading (#759).
    /// </summary>
    internal TerminalViewModel TakeIssueflow() =>
        _terminalOpen && _panes.FindIndex(m => m?.IsIssueflow == true) is >= 0 and var index ? TakePane(index)
            : TakeDetachedIssueflow() ?? TerminalViewModel.ForIssueflow();

    private TerminalViewModel? TakeDetachedIssueflow() => _detached.FirstOrDefault(w => w.ShowsIssueflow)?.TakeIssueflow();

    internal TerminalViewModel TakeWebpage() =>
        _terminalOpen && _panes.FindIndex(m => m?.IsWebpage == true) is >= 0 and var index ? TakePane(index)
            : TakeDetachedWebpage() ?? TerminalViewModel.ForWebpage(_vm);

    private TerminalViewModel? TakeDetachedWebpage() => _detached.FirstOrDefault(w => w.ShowsWebpage)?.TakeWebpage();
    internal bool WebpageShown => WebpageDetached || (_terminalOpen && _panes.Any(m => m?.IsWebpage == true));
    private bool WebpageDetached => _detached.Any(w => w.ShowsWebpage);

    private bool IssueflowDetached => _detached.Any(w => w.ShowsIssueflow);

    /// <summary>The model for <paramref name="tab"/> in a detached window: the one another pane shows, which becomes empty, or a new one.</summary>
    internal TerminalViewModel TakeForDetached(TabViewModel tab) =>
        _panes.FindIndex(m => m?.Tab == tab) is >= 0 and var index ? TakePane(index) : TakeDetached(tab) ?? CreateTerminalModel(tab);

    /// <summary>Brings the detached window that shows <paramref name="tab"/> forward; false when none does.</summary>
    private bool ActivateDetached(TabViewModel tab)
    {
        if (_detached.FirstOrDefault(w => w.Shows(tab)) is not { } window) return false;
        window.ShowTab(tab);
        return true;
    }

    internal void OnDetachedClosed(DetachedTerminalWindow window, IReadOnlyList<TerminalViewModel> left)
    {
        _detached.Remove(window);
        _windowOrder.Remove(window);
        UpdateCrossWindowDrag();
        if (_discardDetached) foreach (var model in left) model.Dispose();
        else ReturnPanes(left);
    }

    /// <summary>
    /// Panes that lost their detached window: each goes to an empty pane of the open terminal view and never replaces what a pane shows.
    /// Without one the tab goes on in the background, to be picked as any running tab, and a used shell waits in <see cref="_backgroundShells"/>.
    /// </summary>
    internal void ReturnPanes(IReadOnlyList<TerminalViewModel> models)
    {
        foreach (var model in models)
        {
            // #773: Issueflow and Statistics go back only to a pane of a multi-pane layout; else Issueflow's page waits parked.
            var free = _terminalOpen && (!model.IsUtility || _effectiveLayout.IsMulti) ? _panes.IndexOf(null) : -1;
            if (free < 0)
            {
                if (model is { IsShell: true, ShellUsed: true }) KeepShell(model);
                else model.Dispose();
                continue;
            }
            _panes[free] = model;
            if (model.Tab is { } tab) _hiddenPaneTabs.Remove(tab);
            var active = TerminalTabs();
            if (_effectiveLayout.IsMulti)
            {
                TerminalPage.UpdatePane(free, model, active, InactiveTerminalTabs(active));
                TerminalPage.ResendPaneSize(free);
                if (_modelFactory is null) PersistTerminalPaneTabs();
            }
            else
            {
                TerminalPage.ShowLayout(TerminalLayout.Single, _vm.TerminalLayout, _panes, 0, active);
                TerminalPage.ResendSize();
            }
        }
        RefreshTerminalTabPickers();
    }

    internal void KeepShell(TerminalViewModel shell) => _backgroundShells.Add(shell);

    internal TerminalViewModel? TakeBackgroundShell()
    {
        if (_backgroundShells.Count == 0) return null;
        var shell = _backgroundShells[0];
        _backgroundShells.RemoveAt(0);
        return shell;
    }

    /// <summary>The tab was turned off, or shows elsewhere: its detached pane becomes empty, and the window closes with its last pane.</summary>
    private void EmptyDetachedOf(TabViewModel tab) => TakeDetached(tab)?.Dispose();

    private void OnDetachedTabsChanged()
    {
        foreach (var tab in _detached.SelectMany(w => w.Panes).Select(m => m?.Tab).OfType<TabViewModel>().Where(t => !_vm.Tabs.Contains(t)).ToList())
            EmptyDetachedOf(tab);
        foreach (var window in _detached) window.RefreshPickers();
    }

    private void SyncDetachedOwnsSize()
    {
        foreach (var model in _detached.SelectMany(w => w.Panes).OfType<TerminalViewModel>().ToList()) SyncPaneOwnsSize(model);
    }

    internal void OpenDetachedInWindowsTerminal(TabViewModel tab)
    {
        EmptyDetachedOf(tab);
        if (_vm.TerminalsHidden) _vm.TerminalsHidden = false;
        if (tab.CanShowTerminal) ShowTerminal(tab);
    }

    /// <summary>The usage detail page is a page of the main window: it comes forward with it.</summary>
    internal void OpenUsageFromDetached(TabViewModel tab, bool resources)
    {
        App.Restore(this);
        OpenUsageDetail(tab, method: NavigationMethod.Pointer, showResourceHistory: resources);
    }
}

/// <summary>
/// #772: a BoosterAI window whose panes a drag from another window can drop on: the main window or a <see cref="DetachedTerminalWindow"/>.
/// A model of any kind passes through it as it is, so the pane's session goes on.
/// </summary>
internal interface IPaneWindow
{
    /// <summary>The window's terminal view; null while it shows none.</summary>
    TerminalView? PaneView { get; }
    /// <summary>#773: whether its panes can show Issueflow and Statistics: not the main window's 1-pane view.</summary>
    bool HoldsUtility { get; }
    int PaneCount { get; }
    TerminalViewModel? PaneModel(int index);

    /// <summary>
    /// Shows <paramref name="model"/> (null: nothing) in pane <paramref name="index"/> without starting or ending a session and returns what
    /// the pane showed, for the caller to place. A window left without panes closes; the main window's 1-pane view closes.
    /// </summary>
    TerminalViewModel? ExchangePane(int index, TerminalViewModel? model);

    /// <summary>Brings the window forward with the keyboard in pane <paramref name="index"/>.</summary>
    void FocusPane(int index);
}
