using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace BoosterAI;

/// <summary>
/// Panes in windows of their own (#761): the main window keeps the list of <see cref="DetachedTerminalWindow"/>s and hands pane models
/// over between them and its own terminal view, so a tab is shown in at most one pane over all windows and no session restarts.
/// </summary>
public partial class MainWindow
{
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

    /// <summary>Moves pane <paramref name="index"/> to a new window, at <paramref name="at"/> when it was dropped there (#771). The 1-pane view closes with it; a pane of a layout becomes empty.</summary>
    internal DetachedTerminalWindow? DetachPane(int index, PixelPoint? at = null)
    {
        if (!_terminalOpen || _panes.ElementAtOrDefault(index) is not { IsUtility: false }) return null;
        return OpenDetached(TakePane(index), this, at);
    }

    internal DetachedTerminalWindow OpenDetached(TerminalViewModel model, Window from, PixelPoint? at = null)
    {
        var window = new DetachedTerminalWindow(this, _vm, model);
        _detached.Add(window);
        window.PlaceNear(from, at);
        window.Show();
        RefreshTerminalTabPickers();
        return window;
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
            var free = _terminalOpen && !model.IsUtility ? _panes.IndexOf(null) : -1;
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
