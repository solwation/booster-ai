using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// The embedded terminal view (#367): a click on a running tab's Project cell, and every show-terminal path while WSL is hidden
/// (#368, <see cref="MainViewModel.EmbeddedTerminalRequested"/>), replaces the main page's content with <see cref="TerminalView"/>
/// for that tab, as the usage detail view does (#350). Tillbaka and Ctrl+Shift+W return to the main page with its scroll position and
/// focus. While WSL is hidden the view sets the CLI's size; it gives it back when it closes or WSL is shown again.
/// </summary>
public partial class MainWindow
{
    private TerminalViewModel? _terminal;
    private (IInputElement? Focus, Vector Offset)? _terminalReturn;

    /// <summary>The tab the terminal view shows; null while it is closed.</summary>
    internal TabViewModel? TerminalViewTab => _terminal?.Tab;

    /// <summary>The terminal view's model; tests and screenshots drive it.</summary>
    internal TerminalViewModel? TerminalModel => _terminal;

    internal TerminalView TerminalViewControl => TerminalPage;

    /// <summary>Raised when the terminal view opens for a tab (tests).</summary>
    internal event Action<TabViewModel>? TerminalViewOpened;

    private void SetUpTerminalView()
    {
        _vm.EmbeddedTerminalRequested += OnEmbeddedTerminalRequested;
        _vm.PropertyChanged += OnTerminalsHiddenChanged;
        _vm.Tabs.CollectionChanged += OnTerminalTabsChanged;
        TerminalPage.BackRequested += CloseTerminalView;
        TerminalPage.SwitchRequested += tab => OpenTerminalView(tab, null);
        TerminalPage.StepRequested += StepTerminalView;
        TerminalPage.OpenInTerminalRequested += OpenInWindowsTerminal;
        Closed += (_, _) =>
        {
            _vm.EmbeddedTerminalRequested -= OnEmbeddedTerminalRequested;
            _vm.PropertyChanged -= OnTerminalsHiddenChanged;
            _vm.Tabs.CollectionChanged -= OnTerminalTabsChanged;
            CloseTerminalView();
        };
    }

    private void OnEmbeddedTerminalRequested(TabViewModel tab) =>
        Dispatcher.UIThread.Post(() => OpenTerminalView(tab, null));

    /// <summary>The view sets the CLI's size while WSL is hidden, where it is the only surface the user sees.</summary>
    private bool OwnsTerminalSize => _vm.TerminalsHidden && TerminalHider.Supported;

    private void OnTerminalsHiddenChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.TerminalsHidden) || _terminal is null) return;
        _terminal.OwnsSize = OwnsTerminalSize;
        TerminalPage.ResendSize();
    }

    /// <summary>Running tabs the switcher offers (those with a terminal), in the main list's order.</summary>
    private IReadOnlyList<TabViewModel> TerminalTabs(TabViewModel current) =>
        _vm.Tabs.Where(t => t.HasOpenTerminal || t == current).ToList();

    /// <summary>
    /// The tab shortcut (#380): the previous or next tab with a terminal in the main list's order, round from the last to the first;
    /// tabs without one are skipped. The new tab's terminal gets the keyboard (<see cref="OpenTerminalView(TabViewModel, TerminalViewModel?)"/>).
    /// </summary>
    internal void StepTerminalView(int step)
    {
        if (_terminal?.Tab is { } current && TerminalInput.StepTab(_vm.Tabs, current, step, t => t.HasOpenTerminal) is { } next)
            OpenTerminalView(next, null);
    }

    /// <summary>Opens (or switches) the terminal view to <paramref name="tab"/>.</summary>
    internal void OpenTerminalView(TabViewModel tab) => OpenTerminalView(tab, null);

    /// <summary>The view with <paramref name="model"/> (a screenshot's sample) instead of the tab's mirror.</summary>
    internal void OpenTerminalView(TabViewModel tab, TerminalViewModel? model)
    {
        if (!_vm.Tabs.Contains(tab)) return;
        CloseUsageDetail();
        CloseStatusPeek(restoreFocus: false);
        if (_terminal is null) _terminalReturn = (FocusManager?.GetFocusedElement(), ListScroll.Offset);
        _terminal?.Dispose();
        _terminal = model ?? TerminalViewModel.For(tab);
        _terminal.OwnsSize = OwnsTerminalSize;
        TerminalPage.Show(_terminal, TerminalTabs(tab));
        MainPage.IsVisible = false;
        TerminalPage.IsVisible = true;
        // Enter goes to the agent, never to the main page's default button.
        LaunchButton.IsDefault = false;
        TerminalViewOpened?.Invoke(tab);
        Dispatcher.UIThread.Post(TerminalPage.FocusTerminal, DispatcherPriority.Loaded);
    }

    /// <summary>Back to the main page; the CLI gets the tab terminal's own size back.</summary>
    internal void CloseTerminalView()
    {
        if (_terminal is null) return;
        _terminal.Dispose();
        _terminal = null;
        TerminalPage.Show(null, []);
        TerminalPage.IsVisible = false;
        MainPage.IsVisible = true;
        LaunchButton.IsDefault = true;
        var back = _terminalReturn;
        _terminalReturn = null;
        if (back is not { } r) return;
        ListScroll.Offset = r.Offset;
        Dispatcher.UIThread.Post(() =>
        {
            ListScroll.Offset = r.Offset;
            if (r.Focus is InputElement { IsEffectivelyVisible: true } element) element.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnTerminalTabsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_terminal?.Tab is { } tab && !_vm.Tabs.Contains(tab)) CloseTerminalView();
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
