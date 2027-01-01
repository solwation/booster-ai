using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// Terminal panes in a window of their own (#761), for another monitor: opened with a pane's ⋮ <b>Öppna i eget fönster</b> or by dragging it out (#771). It shows the
/// same <see cref="TerminalView"/> as the main window with its own Layout (never saved) and its own pane list. A pane's model moves
/// between the windows as it is, as two panes swap (#616), so the session, the screen and the scrollback go on. A tab is shown in at most
/// one pane over all windows: <see cref="MainWindow"/> hands models over (MainWindow.DetachedPanes.cs). Closing the window gives its
/// panes back to the main window; it closes by itself once another window or a turned-off tab took its last pane.
/// The window has no owner, so it stays when the main window is minimized or hidden in the tray.
/// </summary>
internal sealed class DetachedTerminalWindow : ZoomableWindow, IPaneWindow, IOverNativePages
{
    private readonly MainWindow _main;
    private readonly MainViewModel _vm;
    private readonly List<TerminalViewModel?> _panes;
    private TerminalLayoutSpec _layout = TerminalLayout.Single;
    private int _focusedPane;
    private WindowState _stateBeforeFullScreen = WindowState.Normal, _stateBeforeMinimize = WindowState.Normal;

    /// <summary>The user sizes this window; the zoom scales its content only.</summary>
    protected override bool ScalesWindowSize => false;

    /// <summary>A window made smaller than its layout needs scrolls: no pane is taken away by a resize.</summary>
    protected override Size MinimumContentSize
    {
        get
        {
            var (cellW, cellH) = TerminalCanvas.BaseCellMetrics();
            var layout = TerminalLayout.MinWindowSize(_layout, cellW, cellH);
            return new Size(Math.Max(MinWidth, layout.Width), Math.Max(MinHeight, layout.Height));
        }
    }

    internal DetachedTerminalWindow(MainWindow main, MainViewModel vm, TerminalViewModel model)
    {
        _main = main;
        _vm = vm;
        _panes = [model];
        ZoomState = vm.WindowZoom;
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://BoosterAI/Assets/boosterai.ico")));
        MinWidth = 420;
        MinHeight = 280;
        // #772: the main window is always there to drop a pane on, so a 1-pane window has the drag handle too.
        View = new TerminalView { Detached = true, GrowsTo = RoomForPanes, CrossWindowDrag = true, IssueflowEnabled = main.TerminalViewControl.IssueflowEnabled };
        Content = new Border { Padding = new Thickness(TerminalLayout.WindowEdge), Child = View };
        SetUpView();
        SetUpSummary();
        Track(model);
        ShowPanes();
        View.SetFullScreenState(false, showButton: true);
        AddHandler(KeyDownEvent, (_, e) => { if (View.IsEffectivelyEnabled) View.HandleViewKey(e); }, RoutingStrategies.Tunnel);
        PropertyChanged += OnWindowPropertyChanged;
        Activated += (_, _) =>
        {
            View.WindowVisibilityChanged();
            _main.BringToFront(this);
        };
        Opened += (_, _) => FocusTerminal();
        Closed += (_, _) =>
        {
            var left = _panes.OfType<TerminalViewModel>().ToList();
            foreach (var pane in left) Untrack(pane);
            _panes.Clear();
            View.Show(null, []);
            _main.OnDetachedClosed(this, left);
        };
    }

    internal TerminalView View { get; }
    internal IReadOnlyList<TerminalViewModel?> Panes => _panes;
    internal TerminalLayoutSpec Layout => _layout;
    internal TabViewModel? FocusedTab => _panes.ElementAtOrDefault(_focusedPane)?.Tab;

    internal bool Shows(TabViewModel tab) => _panes.Any(m => m?.Tab == tab);

    internal MonitorToastView Summary { get; } = new()
    {
        Compact = true, IsVisible = false, MaxWidth = 960,
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
    };
    IEnumerable<Visual> IOverNativePages.OverNativePages => [Summary.Frame];

    private void SetUpSummary()
    {
        // The detached star pins only this window. Do not bind it to the main page's timed notice.
        var button = View.SummaryButton;
        button.DataContext = null;
        button.IsChecked = false;
        Summary.DetachedButton = button;
        Summary.DataContext = _vm;
        Summary.TabChosen += _main.GoToApproval;
        View.DetachedOverlay.Children.Add(Summary);
        // Share the existing toolbar row. The line and its expanded details never resize the panes.
        View.TopRightControls.SizeChanged += (_, e) => Summary.Margin = new Thickness(0, 4, e.NewSize.Width + 8, 0);
        View.SizeChanged += (_, e) => Summary.MaxHeight = Math.Clamp(e.NewSize.Height / 2, 104, 240);

        void Update()
        {
            button.IsVisible = _vm.HasMonitorSummary;
            var pinned = button.IsChecked == true;
            Summary.IsVisible = _vm.HasMonitorSummary && (_vm.AssistantMonitorLine || pinned);
            var tip = Loc.Get(pinned ? "monitor.toast.collapse" : "monitor.toast.button.show");
            ToolTip.SetTip(button, tip);
            Avalonia.Automation.AutomationProperties.SetName(button, tip);
        }
        button.IsCheckedChanged += (_, _) =>
        {
            Update();
            Summary.Hover(false);
            if (button.IsChecked == true && button.Classes.Contains(":focus-visible"))
                Dispatcher.UIThread.Post(Summary.FocusSpeakerButton, DispatcherPriority.Loaded);
        };
        View.MonitorSummaryRequested += () => button.IsChecked = true;
        void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(MainViewModel.AssistantMonitorLine) or nameof(MainViewModel.HasMonitorSummary))) return;
            if (!_vm.HasMonitorSummary || e.PropertyName == nameof(MainViewModel.AssistantMonitorLine) && !_vm.AssistantMonitorLine)
                button.IsChecked = false;
            Update();
        }
        _vm.PropertyChanged += Changed;
        Update();
        Closed += (_, _) =>
        {
            _vm.PropertyChanged -= Changed;
            Summary.TabChosen -= _main.GoToApproval;
            Summary.IsVisible = false;
            Summary.DataContext = null;
        };
    }

    private void SetUpView()
    {
        View.WindowVisible = () => WindowVisibility.IsVisibleSimple(IsVisible, WindowState == WindowState.Minimized);
        View.BackRequested += Close;
        View.FullScreenRequested += ToggleFullScreen;
        View.SwitchRequested += tab => SwitchPane(0, tab);
        View.PaneSwitchRequested += SwitchPane;
        View.PaneStartInactiveRequested += (index, tab) =>
        {
            if (!_vm.Tabs.Contains(tab)) return;
            if (!tab.Enabled) tab.Enabled = true;
            if (!tab.HasOpenTerminal) _vm.StartOrReopenTab(tab);
            SwitchPane(index, tab);
        };
        View.PaneClearRequested += index => SetPane(index, null);
        View.StatisticsRequested += index => SetPane(index, TerminalViewModel.ForStatistics(_vm, sample: false));
        View.WebpageRequested += index => ShowWebpage(index);
        View.IssueflowRequested += ShowIssueflow;
        View.ShellRequested += ShowShell;
        View.PaneMoveRequested += SwapPanes;
        View.PaneStepRequested += step => StepPane(step, tabsOnly: false);
        View.StepRequested += step => StepPane(step, tabsOnly: true);
        View.PaneTabsRefreshRequested += RefreshPickers;
        View.PaneDetachRequested += index => DetachPane(index);
        View.PaneDroppedOutside += (index, at) => DetachPane(index, at);
        View.OtherWindowAt = at => _main.PaneDropSpotAt(at, this, View.DraggedPaneIndex is { } dragged ? _panes.ElementAtOrDefault(dragged) : null);
        View.PaneDroppedInOtherWindow += (index, spot) => _main.MovePaneAcross(View, index, spot);
        View.LayoutChosen += SetLayout;
        View.FocusedPaneChanged += index => { _focusedPane = Math.Clamp(index, 0, Math.Max(0, _panes.Count - 1)); UpdateTitle(); };
        View.PickerRequested += tab => _ = _main.OpenAgentModelPickerAsync(tab, View.FocusedPaneView?.FindControl<Button>("AgentButton"));
        View.RestartRequested += async tab =>
        {
            await _main.RestartTabAsync(tab);
            if (IsActive && FocusedTab == tab) FocusTerminal();
        };
        View.TurnOffRequested += _main.TurnOffFromPane;
        View.IssuesRequested += tab => IssueListWindow.Show(this, _vm, tab);
        View.OpenInTerminalRequested += _main.OpenDetachedInWindowsTerminal;
        View.UsageRequested += (tab, _, _, resources) => _main.OpenUsageFromDetached(tab, resources);
        _main.SetUpDetachedVoice(this);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == WindowStateProperty) View.WindowVisibilityChanged();
        if (e.Property != WindowStateProperty) return;
        if (e.OldValue is WindowState.Normal or WindowState.Maximized && WindowState == WindowState.FullScreen)
            _stateBeforeFullScreen = (WindowState)e.OldValue;
        if (WindowState == WindowState.Minimized && e.OldValue is WindowState before) _stateBeforeMinimize = before;
        View.SetFullScreenState(WindowState == WindowState.FullScreen, showButton: true);
    }

    /// <summary>F11 as in the main window (#404).</summary>
    internal override bool TryHandleWindowKey(KeyEventArgs e)
    {
        if (base.TryHandleWindowKey(e)) return true;
        if (e.Handled || !MainWindow.IsFullScreenKey(e.Key, e.KeyModifiers)) return false;
        e.Handled = true;
        ToggleFullScreen();
        return true;
    }

    private void ToggleFullScreen()
    {
        WindowState = WindowState == WindowState.FullScreen ? _stateBeforeFullScreen : WindowState.FullScreen;
        FocusTerminal();
    }

    /// <summary>
    /// Opens over <paramref name="from"/>, a little down and to the right, within its screen: from there the user drags it away. A pane
    /// dropped at <paramref name="drop"/> (#771) opens there, on that screen, with its title bar under the pointer.
    /// </summary>
    internal void PlaceNear(Window from, PixelPoint? drop = null)
    {
        var screen = (drop is { } on ? from.Screens.ScreenFromPoint(on) : null) ?? from.Screens.ScreenFromWindow(from) ?? from.Screens.Primary;
        var scaling = screen?.Scaling ?? 1;
        var area = screen?.WorkingArea;
        Width = Math.Max(MinWidth, Math.Min(1080, area is { } w ? w.Width / scaling * 0.8 : 1080));
        Height = Math.Max(MinHeight, Math.Min(720, area is { } h ? h.Height / scaling * 0.8 : 720));
        WindowStartupLocation = WindowStartupLocation.Manual;
        var offset = (int)(48 * scaling);
        var at = drop is { } dropped ? new PixelPoint(dropped.X - offset, dropped.Y - (int)(16 * scaling))
            : new PixelPoint(from.Position.X + offset, from.Position.Y + offset);
        Position = area is { } work ? Within(work, at, Width * scaling, Height * scaling) : at;
    }

    /// <summary>Brings the window forward with the keyboard in the pane that shows <paramref name="tab"/>.</summary>
    internal void ShowTab(TabViewModel tab)
    {
        if (_panes.FindIndex(m => m?.Tab == tab) is >= 0 and var index) Focus(index);
        if (WindowState == WindowState.Minimized) WindowState = _stateBeforeMinimize;
        Activate();
        FocusTerminal();
    }

    /// <summary>The room the panes get, in unzoomed DIPs, with the window as large as its screen allows.</summary>
    private Size RoomForPanes()
    {
        if (WindowState != WindowState.Normal || WorkingArea(this) is not { } work) return default;
        var frame = FrameAllowance();
        return new Size(Math.Max(0, (work.Width - frame.Width) / ZoomScale - TerminalLayout.WindowHorizontalPadding),
            Math.Max(0, (work.Height - frame.Height) / ZoomScale - TerminalLayout.WindowVerticalPadding));
    }

    // The title bar and borders around the client area; none until the platform reports the frame.
    private Size FrameAllowance() => FrameSize is { } frame
        ? new Size(Math.Max(0, frame.Width - ClientSize.Width), Math.Max(0, frame.Height - ClientSize.Height)) : default;

    /// <summary>Grows the window to what its layout needs, within the screen's working area; it never shrinks by itself.</summary>
    private void GrowForLayout()
    {
        if (WindowState != WindowState.Normal || !_layout.IsMulti || WorkingArea(this) is not { } work) return;
        var needed = MinimumContentSize * ZoomScale;
        var frame = FrameAllowance();
        var width = Math.Max(Width, Math.Min(needed.Width, work.Width - frame.Width));
        var height = Math.Max(Height, Math.Min(needed.Height, work.Height - frame.Height));
        if (width <= Width && height <= Height) return;
        Width = width;
        Height = height;
        KeepOnScreen(width + frame.Width, height + frame.Height);
    }

    /// <summary>Moves the window so that <paramref name="width"/>×<paramref name="height"/> DIPs from its corner stay within its screen.</summary>
    private void KeepOnScreen(double width, double height)
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen) return;
        Position = Within(screen.WorkingArea, Position, width * screen.Scaling, height * screen.Scaling);
    }

    private static PixelPoint Within(PixelRect area, PixelPoint at, double width, double height) => new(
        Math.Clamp(at.X, area.X, Math.Max(area.X, area.Right - (int)width)),
        Math.Clamp(at.Y, area.Y, Math.Max(area.Y, area.Bottom - (int)height)));

    private void FocusTerminal() => Dispatcher.UIThread.Post(View.FocusTerminal, DispatcherPriority.Loaded);

    private void Focus(int index)
    {
        _focusedPane = index;
        View.SetFocusedPane(index, focusKeyboard: true);
        UpdateTitle();
    }

    private void ShowPanes()
    {
        var tabs = _main.TerminalTabsFor(_panes);
        View.ShowLayout(_layout, _layout.Id, _panes, _focusedPane, tabs, _main.InactiveTerminalTabs(tabs));
        View.ResendSize();
        UpdateTitle();
    }

    private void UpdatePanes(params int[] changed)
    {
        if (!_layout.IsMulti) { ShowPanes(); return; }
        var tabs = _main.TerminalTabsFor(_panes);
        var inactive = _main.InactiveTerminalTabs(tabs);
        foreach (var index in changed)
        {
            View.UpdatePane(index, _panes[index], tabs, inactive);
            View.ResendPaneSize(index);
        }
        View.UpdateTabs(tabs, inactive);
        UpdateTitle();
    }

    internal void RefreshPickers()
    {
        var tabs = _main.TerminalTabsFor(_panes);
        View.UpdateTabs(tabs, _main.InactiveTerminalTabs(tabs));
    }

    // The title names what the window shows, the focused pane first, so the taskbar tells the windows apart.
    private void UpdateTitle()
    {
        var names = _panes.Where((_, i) => i == _focusedPane).Concat(_panes.Where((_, i) => i != _focusedPane))
            .OfType<TerminalViewModel>().Select(m => m.Title).Where(t => t.Length > 0).Distinct();
        Title = string.Join(" – ", new[] { string.Join(", ", names), "BoosterAI" }.Where(t => t.Length > 0));
    }

    private void Track(TerminalViewModel? model)
    {
        if (model?.Tab is { } tab) tab.PropertyChanged += OnTabPropertyChanged;
    }

    private void Untrack(TerminalViewModel? model)
    {
        if (model?.Tab is { } tab) tab.PropertyChanged -= OnTabPropertyChanged;
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabViewModel.Name)) UpdateTitle();
    }

    /// <summary>Shows <paramref name="model"/> (null: nothing) in pane <paramref name="index"/>; what it showed goes on without a pane.</summary>
    private void SetPane(int index, TerminalViewModel? model, bool keepShell = false)
    {
        if (index < 0 || index >= _panes.Count) { model?.Dispose(); return; }
        var old = _panes[index];
        Untrack(old);
        _panes[index] = model;
        Track(model);
        UpdatePanes(index);
        // After the view let go of it.
        if (keepShell && old is { IsShell: true, ShellUsed: true }) _main.KeepShell(old);
        else old?.Dispose();
        Focus(index);
    }

    /// <summary>Shows <paramref name="tab"/> in pane <paramref name="index"/>: a swap within this window, else it moves here from its window.</summary>
    internal void SwitchPane(int index, TabViewModel tab) => SwitchPane(index, tab, keepShell: false);

    private void SwitchPane(int index, TabViewModel tab, bool keepShell)
    {
        if (index < 0 || index >= _panes.Count || !_vm.Tabs.Contains(tab) || _panes[index]?.Tab == tab) return;
        if (_panes.FindIndex(m => m?.Tab == tab) is >= 0 and var other) SwapPanes(other, index);
        else SetPane(index, _main.TakeForDetached(tab), keepShell);
    }

    /// <summary>#773: pane <paramref name="index"/> shows Issueflow: swapped from another pane here, or moved from the window that shows it.</summary>
    internal void ShowIssueflow(int index)
    {
        if (index < 0 || index >= _panes.Count || _panes[index]?.IsIssueflow == true || !View.IssueflowEnabled) return;
        if (_panes.FindIndex(m => m?.IsIssueflow == true) is >= 0 and var other) SwapPanes(other, index);
        else SetPane(index, _main.TakeIssueflow());
    }

    internal bool ShowsWebpage => _panes.Any(m => m?.IsWebpage == true);
    internal TerminalViewModel? TakeWebpage() => Take(_panes.FindIndex(m => m?.IsWebpage == true));

    private void ShowWebpage(int index, bool keepShell = false)
    {
        if (_panes.FindIndex(m => m?.IsWebpage == true) is >= 0 and var other) SwapPanes(other, index);
        else SetPane(index, _main.TakeWebpage(), keepShell);
    }


    internal bool ShowsIssueflow => _panes.Any(m => m?.IsIssueflow == true);

    /// <summary>#773: hands over the pane that shows Issueflow; the window closes when nothing is left in it.</summary>
    internal TerminalViewModel? TakeIssueflow() => Take(_panes.FindIndex(m => m?.IsIssueflow == true));

    /// <summary>#773: Issueflow is switched on or off (the token validated, changed or removed): off, its pane here becomes empty.</summary>
    internal void SetIssueflowEnabled(bool enabled)
    {
        View.IssueflowEnabled = enabled;
        if (!enabled && TakeIssueflow() is { } issueflow) issueflow.Dispose();
        RefreshPickers();
    }

    internal void ShowShell(int index, PaneShell shell, bool restart)
    {
        if (index < 0 || index >= _panes.Count || !restart && _panes[index]?.Shell == shell) return;
        var kept = restart || _panes[index]?.IsShell == true ? null : _main.TakeBackgroundShell();
        SetPane(index, kept ?? _main.OpenPaneShell(shell, _vm.WslDistro));
    }

    private void SwapPanes(int from, int to)
    {
        if (!_layout.IsMulti || from == to || from < 0 || to < 0 || from >= _panes.Count || to >= _panes.Count) return;
        (_panes[from], _panes[to]) = (_panes[to], _panes[from]);
        UpdatePanes(from, to);
        Focus(to);
    }

    /// <summary>The focused pane shows the next running tab that no pane shows, or (not <paramref name="tabsOnly"/>) the terminal or a special pane.</summary>
    private void StepPane(int step, bool tabsOnly)
    {
        var index = Math.Clamp(_focusedPane, 0, _panes.Count - 1);
        var current = _panes[index];
        var tabs = _main.TerminalTabsFor(_panes).Where(t => t == current?.Tab || !_main.IsShownInAnyWindow(t)).ToList();
        var choices = PaneTabChoice.BuildChoices(tabs, [], includeEmpty: _layout.IsMulti).Where(c => c.IsActive || !tabsOnly).ToList();
        if (_main.WebpageShown && current?.IsWebpage != true)
            choices.RemoveAll(c => c.IsWebpage);
        if (PaneTabChoice.Step(choices, current, step) is not { } choice || choice.Matches(current)) return;
        if (choice.Tab is { } tab) SwitchPane(index, tab, keepShell: true);
        else if (choice.IsWebpage) ShowWebpage(index, keepShell: true);
        else if (choice.IsStatistics) SetPane(index, TerminalViewModel.ForStatistics(_vm, sample: false), keepShell: true);
        else if (choice.IsEmpty) SetPane(index, null, keepShell: true);
        else ShowShell(index, PaneShellSession.Choices[0], restart: false);
    }

    /// <summary>
    /// This window's own layout. The panes keep their places; those outside a smaller layout take its empty panes, the focused one first
    /// (in the last pane if none is empty), and the rest go back to the main window as when the window closes.
    /// </summary>
    internal void SetLayout(string layoutId)
    {
        var target = TerminalLayout.Get(layoutId);
        if (target.Id == _layout.Id) return;
        View.RestoreMaximizedPane();
        var focused = _panes.ElementAtOrDefault(_focusedPane);
        var panes = new TerminalViewModel?[target.PaneCount];
        for (var i = 0; i < Math.Min(panes.Length, _panes.Count); i++) panes[i] = _panes[i];
        var left = new List<TerminalViewModel>();
        foreach (var model in _panes.Skip(panes.Length).OfType<TerminalViewModel>().OrderByDescending(m => ReferenceEquals(m, focused)))
        {
            var free = Array.IndexOf(panes, null);
            if (free < 0 && ReferenceEquals(model, focused))
            {
                free = panes.Length - 1;
                left.Add(panes[free]!);
            }
            if (free < 0) left.Add(model);
            else panes[free] = model;
        }
        _panes.Clear();
        _panes.AddRange(panes);
        _focusedPane = focused is null ? Math.Min(_focusedPane, panes.Length - 1) : _panes.IndexOf(focused);
        _layout = target;
        foreach (var model in left) Untrack(model);
        GrowForLayout();
        ShowPanes();
        ApplyZoom(); // the layout decides the smallest content size
        _main.ReturnPanes(left);
        FocusTerminal();
    }

    /// <summary>Hands over the pane at <paramref name="index"/>; the window closes when nothing is left in it.</summary>
    private TerminalViewModel? Take(int index)
    {
        if (index < 0 || index >= _panes.Count || _panes[index] is not { } model) return null;
        Untrack(model);
        _panes[index] = null;
        UpdatePanes(index);
        if (_panes.All(m => m is null)) Close();
        return model;
    }

    TerminalView? IPaneWindow.PaneView => View;
    bool IPaneWindow.HoldsUtility => true;
    int IPaneWindow.PaneCount => _panes.Count;
    TerminalViewModel? IPaneWindow.PaneModel(int index) => _panes.ElementAtOrDefault(index);

    TerminalViewModel? IPaneWindow.ExchangePane(int index, TerminalViewModel? model)
    {
        var old = _panes[index];
        Untrack(old);
        _panes[index] = model;
        Track(model);
        if (_panes.All(m => m is null)) Close();
        else UpdatePanes(index);
        return old;
    }

    void IPaneWindow.FocusPane(int index)
    {
        if (!IsVisible) return;
        Focus(index);
        Activate();
        FocusTerminal();
    }

    /// <summary>Hands over the pane that shows <paramref name="tab"/>, if one does.</summary>
    internal TerminalViewModel? Take(TabViewModel tab) => Take(_panes.FindIndex(m => m?.Tab == tab));

    private void DetachPane(int index, PixelPoint? at = null)
    {
        if (!_layout.IsMulti || _panes.ElementAtOrDefault(index) is null) return;
        // This window closes with its last pane.
        if (Take(index) is { } model) _main.OpenDetached(model, IsVisible ? this : _main, at);
    }

    /// <summary>A WSL restart ended the shell of <paramref name="old"/>: the pane shows <paramref name="model"/> instead.</summary>
    internal void ReplaceShell(TerminalViewModel old, TerminalViewModel model)
    {
        var index = _panes.IndexOf(old);
        if (index < 0) { model.Dispose(); return; }
        _panes[index] = model;
        UpdatePanes(index);
        old.Dispose();
    }

    internal void ShowQuestion(TabViewModel tab)
    {
        ShowTab(tab);
        Dispatcher.UIThread.Post(View.FocusQuestion, DispatcherPriority.Loaded);
    }
}
