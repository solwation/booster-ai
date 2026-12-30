using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

public partial class MainWindow : ZoomableWindow
{
    private void OnProjectGridLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Grid grid) ApplyProjectColumns(grid);
    }

    private void ApplyProjectColumns(Grid grid)
    {
        // The width the content is laid out at (#298): the window's own width at 100 %, more when zoomed out, less when zoomed in.
        var width = ZoomLayoutWidth;
        var columns = ProjectColumns(width, _vm.ShowOrchestraColumn);
        if (grid.Tag as string == columns) return;
        grid.Tag = columns;
        // #300: the compact Agent box has no room for the account label (see Styles.axaml), so the row is marked.
        grid.Classes.Set("compact", IsCompact(width));
        grid.ColumnDefinitions = new ColumnDefinitions(columns);
    }

    /// <summary>
    /// Stripe, handle, Start, project, status, usage, agent, model, orchestra, ⋯. The project takes all the free room; the status is a
    /// narrow fixed column with a compact indicator and the row actions, its details in the popup (#209); the usage meters have
    /// their own fixed column (#330); agent, model and orchestra are fixed, and the orchestra column is 0 while no visible row can
    /// use it (#152). The row's ⋯ stays last (#196).
    /// </summary>
    internal static string ProjectColumns(double width, bool orchestra)
    {
        var compact = IsCompact(width);
        var fixedColumns = compact ? $"{UsageColumnCompact},150,140" : $"{UsageColumnWide},200,187";
        return $"4,20,46,*,{StatusColumnWidth},{fixedColumns},{(orchestra ? 168 : 0)},{MoreColumnWidth}";
    }

    internal static bool IsCompact(double width) => width is > 0 and < 1050;

    /// <summary>
    /// The status column (#330): the dot with "!", "…" or a meterless row's remaining share, and ↻ / Continue or Start beside it
    /// (Screenshot's --check-clipping measures it). Together with the usage column it takes the 168 px the status column had alone
    /// from #309 to #330, plus 8 px of the wide Model column (195 → 187), so neither layout needs more room than before (the
    /// Agent column keeps its width: its account label clips in less).
    /// </summary>
    internal const int StatusColumnWidth = 68;

    /// <summary>
    /// The usage column (#330): the two meters, each an icon, a bar and a percentage wide enough for "100 %", and the gap to the
    /// Agent box; the bars are 44 px long in the wide layout and 36 px in the compact one, the same on every row.
    /// </summary>
    internal const int UsageColumnWide = 108;
    internal const int UsageColumnCompact = 100;

    internal const int MoreColumnWidth = 32;

    private void ApplyAllProjectColumns()
    {
        foreach (var grid in this.GetVisualDescendants().OfType<Grid>().Where(g => g.Classes.Contains("project-columns")))
            ApplyProjectColumns(grid);
    }

    /// <summary>
    /// The window zoom (#298) through <see cref="ZoomableWindow"/>, which every BoosterAI window shares (#304). The main window
    /// keeps its own (remembered) size, draws at its view model's level and hands its screen
    /// factor (#301) to the view model. The project columns follow the zoomed width, so a zoomed-in window gets the compact
    /// columns as a narrow one does.
    /// </summary>
    protected override bool ScalesWindowSize => false;

    protected override double ComputeZoomScale() => _vm.MainZoomScale;

    protected override void OnScreenZoomFactorChanged() => _vm.ScreenZoomFactor = ScreenZoomFactor;

    protected override void OnZoomLayout() => ApplyAllProjectColumns();

    private static readonly DataFormat<string> TabDragFormat = DataFormat.CreateStringApplicationFormat("boosterai-tab-index");
    private readonly MainViewModel _vm;

    // Required by the XAML previewer.
    public MainWindow() : this(new MainViewModel(new AppConfig())) { }

    public MainWindow(MainViewModel vm, bool background = false)
    {
        _vm = vm;
        _startInBackground = background;
        DataContext = vm;
        InitializeComponent();
        Closed += (_, _) => StopStatusPeek();
        Closed += (_, _) => CloseUsageDetail();
        vm.ConfirmContact = ConfirmContact;
        Closed += (_, _) => vm.ConfirmContact = null;
        vm.InstallOrkesterRequested += ConfirmInstallOrkester;
        Closed += (_, _) => vm.InstallOrkesterRequested -= ConfirmInstallOrkester;
        Closed += (_, _) => vm.Dispose();
        vm.TabCloseNeedsAttention += ShowTabClose;
        vm.TerminalNotFound += OpenStatusPeek;
        Closed += (_, _) => vm.TerminalNotFound -= OpenStatusPeek;
        SetUpTerminalView();
        SetUpVoice();
        SetUpHints();
        SetUpChannelNotices();
        SetUpFullScreen();
        SetUpSystemUpdateWindow();
        SetUpBoostCard();
        // #679: a row of the AI notice's flagged tabs goes to its tab, as the tab's AI badge does.
        // Keep the terminal and list usable even with all twelve tabs flagged in a small window.
        Workspace.SizeChanged += (_, e) => MonitorToast.MaxHeight = Math.Clamp(e.NewSize.Height / 2, 104, 240);
        MonitorToast.TabChosen += GoToApproval;
        Closed += (_, _) => MonitorToast.TabChosen -= GoToApproval;
        // #732: the summary button opened with the keyboard moves focus to the speaker button in the details, which the terminal's
        // Tab would never reach; a click leaves focus where it was.
        foreach (var summaryButton in new[] { MainMonitorButton, TerminalPage.SummaryButton })
            summaryButton.IsCheckedChanged += (_, _) =>
            {
                if (summaryButton is { IsChecked: true } && summaryButton.Classes.Contains(":focus-visible"))
                    Dispatcher.UIThread.Post(MonitorToast.FocusSpeakerButton, DispatcherPriority.Loaded);
            };
        Closed += (_, _) => vm.TabCloseNeedsAttention -= ShowTabClose;
        ActualThemeVariantChanged += (_, _) => _vm.RaiseThemeBrushes();
        PropertyChanged += OnStatusWindowVisibilityChanged;
        ZoomState = vm.WindowZoom;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.ShowOrchestraColumn)) ApplyAllProjectColumns();
            else if (e.PropertyName == nameof(MainViewModel.MainZoomScale)) ApplyZoom();
        };
        if (background)
        {
            ShowActivated = false;
            WindowState = WindowState.Minimized;
            Opened += OnBackgroundOpened;
        }
        Closing += OnClosing;
        vm.LaunchFromWindow = () => OnLaunch(null, new RoutedEventArgs());
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized
                && TrayPolicy.HideOnMinimize(_vm.CloseButton, TrayAvailable)) HideToTray();
        };
        _vm.WindowVisible = ProbeVisible;
        // #505: the terminal view's timer slows down while the window is hidden or minimized. Not ProbeVisible: that also asks Windows
        // whether other windows cover this one, too much for every tick, and a covered window must be up to date when it is uncovered.
        TerminalPage.WindowVisible = () => WindowVisibility.IsVisibleSimple(IsVisible, WindowState == WindowState.Minimized);
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty || e.Property == WindowStateProperty) TerminalPage.WindowVisibilityChanged(); };
        Activated += (_, _) => { using var uiActivity = UiActivity.Enter("window-activated"); _vm.SetMainWindowFocused(true); _vm.Update.WindowActive(true); _vm.SetupWindowActive(); _vm.RefreshOrkester(); _vm.RefreshCommands(); _vm.ArmLimitAnimations(); _ = _vm.RefreshAccountLimitsAsync(); _vm.PollNowIfStale(); TerminalPage.WindowVisibilityChanged(); };
        // Pick up an orchestra installed or removed outside the app (#189); idle while hidden or minimized.
        var orchestraTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        orchestraTimer.Tick += (_, _) => { using var uiActivity = UiActivity.Enter("orchestra-check"); if (IsVisible && WindowState != WindowState.Minimized) _vm.RefreshOrkester(); };
        orchestraTimer.Start();
        Closed += (_, _) => orchestraTimer.Stop();
        // Quota reads run in the background too. Each account caches status reads for five minutes and backs off on errors.
        var limitsTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        // A paused launch can recover after its tab closes and while the window is hidden.
        limitsTimer.Tick += (_, _) =>
        {
            using var uiActivity = UiActivity.Enter("limits-refresh");
            _ = _vm.RefreshAccountLimitsAsync();
            _ = _vm.RefreshTabIssuesAsync();
            if (!IsVisible || WindowState == WindowState.Minimized) _ = _vm.RefreshPendingQuotaRecoveryAsync();
        };
        limitsTimer.Start();
        Closed += (_, _) => limitsTimer.Stop();
        Deactivated += (_, _) => { _vm.SetMainWindowFocused(false); _vm.Update.WindowActive(false); };
        // Model switch questions (#279): asked while the window has focus; an unfocused one gets them on its next activation
        // (a notification's click activates it).
        vm.SwitchOffered += () => Avalonia.Threading.Dispatcher.UIThread.Post(ShowSwitchOffers);
        Activated += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(ShowSwitchOffers);
    }

    private bool _askingSwitch;

    /// <summary>Asks each waiting switch question in turn (#279): Byt, Avbryt, and "Aktiviteten är okänd, byt ändå?" when needed.</summary>
    private async void ShowSwitchOffers()
    {
        if (_askingSwitch || !IsActive || !IsVisible || _vm.SystemUpdate.IsWindowOpen) return; // #468: asked once the update window closes
        _askingSwitch = true;
        try
        {
            while (_vm.SwitchOffers.FirstOrDefault() is { } offer)
            {
                // With the handover setting on Ask the question has "Skicka med kontexten" (#375); otherwise the setting decides.
                var question = ChoiceQuestion.Switch(offer, _vm.AsksSwitchHandoff);
                if (await new ConfirmChoiceWindow(question).ShowDialog<ChoiceAnswer>(this) != ChoiceAnswer.Confirm) { _vm.DeclineSwitch(offer); continue; }
                bool? send = question.HasCheck ? question.Checked : null;
                if (_vm.AcceptSwitch(offer, sendContext: send) != SwitchResult.ConfirmUnknown) continue;
                if (await new ConfirmChoiceWindow(ChoiceQuestion.SwitchUnknown(offer)).ShowDialog<ChoiceAnswer>(this) == ChoiceAnswer.Confirm)
                    _vm.AcceptSwitch(offer, unknownConfirmed: true, sendContext: send);
                else _vm.DeclineSwitch(offer);
            }
        }
        finally { _askingSwitch = false; }
    }

    private void OnBackgroundOpened(object? sender, EventArgs e)
    {
        // Opened fires again when a tray-hidden window is shown. Only startup may hide it automatically.
        Opened -= OnBackgroundOpened;
        if (WindowState != WindowState.Minimized) WindowState = WindowState.Minimized;
        if (IsVisible && TrayPolicy.HideOnMinimize(_vm.CloseButton, TrayAvailable)) HideToTray();
    }

    /// <summary>Is this window visible to the user (#325, <see cref="WindowVisibility"/>); marshalled to the UI thread when needed.</summary>
    private bool ProbeVisible()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) return Avalonia.Threading.Dispatcher.UIThread.Invoke(ProbeVisible);
        var simple = WindowVisibility.IsVisibleSimple(IsVisible, WindowState == WindowState.Minimized);
        if (!simple || !OperatingSystem.IsWindows()) return simple;
        return WindowVisibility.IsVisibleWindows(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
    }

    /// <summary>Optional test overrides for headless close/exit verification (#607).</summary>
    internal Func<bool>? TrayAvailableOverride { get; set; }
    internal Func<ChoiceQuestion, Task<ChoiceAnswer>>? AskExitOverride { get; set; }
    internal Func<CloseAllOperation, Task>? CloseExitOverride { get; set; }
    internal Action? ShutdownOverride { get; set; }

    /// <summary>Windows only (Linux trays need a StatusNotifierItem host, missing on plain GNOME); shows the tray icon as a side effect.</summary>
    private bool TrayAvailable() => TrayAvailableOverride?.Invoke()
        ?? (OperatingSystem.IsWindows() && Application.Current is App app && app.ShowTray(this));

    /// <summary>
    /// Hides the window in the tray icon; the first time ever a notification says where BoosterAI went (#657). After Start's
    /// Close hides it whatever the close button setting, so that notice names After Start instead (#677).
    /// </summary>
    private void HideToTray(bool afterStart = false)
    {
        Hide();
        _vm.NoteHiddenInTray(afterStart);
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (HandleClosing(e.CloseReason, e.IsProgrammatic)) e.Cancel = true;
    }

    internal bool HandleClosing(WindowCloseReason closeReason, bool isProgrammatic)
    {
        _vm.Save();
        // The close button setting (#657): only the user's own close minimizes or hides; the tray is probed only for the tray
        // mode, so no icon appears for a real exit or a minimize to the taskbar.
        switch (TrayPolicy.OnClose(_vm.CloseButton, TrayAvailable, closeReason, isProgrammatic, App.QuitRequested, WindowState == WindowState.Minimized))
        {
            case CloseAction.Hide:
                HideToTray();
                return true;
            case CloseAction.Minimize:
                WindowState = WindowState.Minimized;
                return true;
        }
        if (_vm.MaintenanceRestart.IsBusy) return true;
        if (_vm.SystemUpdate.DeferClose(closeReason, isProgrammatic, App.QuitRequested)) return true;
        // The close button that exits (#393, #607): with tabs open it asks first, and Exit closes them. An update restart, After Start's
        // Close and an OS shutdown are programmatic or not the user's close, so they never ask.
        if (TrayPolicy.AsksOnClose(closeReason, isProgrammatic, App.QuitRequested) && _vm.AsksBeforeExit)
        {
            Dispatcher.UIThread.Post(RequestExit);
            return true;
        }
        return false;
    }

    private bool _askingExit;
    internal bool IsAskingExit => _askingExit;

    /// <summary>
    /// Exit (#393, #607), from the close button or the tray's Quit: asks while tabs are open (Minimize, Save and quit,
    /// Cancel, or explicit non-default Force close), closes the tabs and their Windows Terminal windows through Close all's flow
    /// (<see cref="MainViewModel.RequestExitAsync"/>), then ends BoosterAI.
    /// </summary>
    internal async void RequestExit()
    {
        if (_askingExit) return;
        _askingExit = true;
        try
        {
            // The question needs a visible owner (Quit from the tray, or the taskbar's Close window on a minimized window).
            if ((_vm.AsksBeforeExit || _vm.SystemUpdate.IsBusy) && (!IsVisible || WindowState == WindowState.Minimized)) App.Restore(this);
            var outcome = await _vm.RequestExitAsync(
                question => AskExitOverride is { } ask ? ask(question) : new ConfirmChoiceWindow(question).ShowDialog<ChoiceAnswer>(this),
                operation =>
                {
                    if (CloseExitOverride is { } close) return close(operation);
                    operation.Start();
                    return new CloseAllWindow(operation).ShowDialog(this);
                });
            switch (outcome)
            {
                case ExitOutcome.Exit:
                    if (ShutdownOverride is { } shutdown) shutdown();
                    else if (Application.Current is App app) app.Shutdown();
                    break;
                case ExitOutcome.Minimize: // where the close button setting sends the window (#657)
                    if (TrayPolicy.HideOnMinimize(_vm.CloseButton, TrayAvailable)) HideToTray();
                    else WindowState = WindowState.Minimized;
                    break;
            }
        }
        finally { _askingExit = false; }
    }

    private async void OnSettings(object? sender, RoutedEventArgs e)
    {
        await new SettingsWindow(_vm).ShowDialog(this);
    }

    private async void OnAddProject(object? sender, RoutedEventArgs e)
    {
        _vm.AddTab();
        await new SettingsWindow(_vm).ShowDialog(this);
    }

    private async void OnFindProjects(object? sender, RoutedEventArgs e) => await ImportProjectsWindow.FindProjects(this, _vm);

    /// <summary>The start command list's install entry (#255) asks before an AI installs the orchestra.</summary>
    private async void ConfirmInstallOrkester(TabViewModel tab)
    {
        if (await new ConfirmInstallWindow(tab).ShowDialog<bool>(this)) _vm.InstallOrkester(tab);
    }

    private void OnOpenFolder(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabViewModel tab) _vm.OpenFolder(tab);
    }

    /// <summary>The row menu's Create subtab (#196): a new subtab last in the row's project, its name focused and selected.</summary>
    private void OnAddSubTab(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not TabViewModel tab) return;
        var child = _vm.AddSubTab(tab);
        Dispatcher.UIThread.Post(() => FocusSubTabName(child), DispatcherPriority.Loaded);
    }

    /// <summary>The row menu's Rename… and F2 (#258): the name cell turns into a box with the name selected.</summary>
    private void OnRenameRow(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabViewModel tab) BeginRename(tab);
    }

    /// <summary>The row menu's Arguments… (#260): a small dialog; Save stores the trimmed line, Cancel keeps the old value.</summary>
    private async void OnEditArguments(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not TabViewModel tab) return;
        var command = tab.Orkester ? StartCommands.Orkester : tab.Command;
        if (await new CommandArgsWindow(command, tab.CommandArgs).ShowDialog<string?>(this) is { } args) tab.CommandArgs = args;
    }

    internal bool BeginRename(TabViewModel tab)
    {
        if (_vm.IsClosingAll) return false;
        tab.BeginRename();
        // Posted after the menu has closed and given its focus back, so the box keeps the focus.
        Dispatcher.UIThread.Post(() => FocusRenameBox(tab), DispatcherPriority.Input);
        return true;
    }

    private bool FocusRenameBox(TabViewModel tab)
    {
        if (!tab.IsRenaming || RenameBox(tab) is not { } box) return false;
        box.BringIntoView();
        if (!box.Focus(NavigationMethod.Tab)) return false;
        box.SelectAll();
        return true;
    }

    private TextBox? RenameBox(TabViewModel tab) =>
        this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.Classes.Contains("rename") && b.DataContext == tab);

    /// <summary>Enter in a subtab's name box confirms the name (#748): it is saved and the focus moves to the row's grip.
    /// Handled here, so the key never reaches the default button (Start).</summary>
    private void OnSubTabNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        e.Handled = true;
        _vm.Save();
        FocusRowGrip(box);
    }

    /// <summary>Enter saves (an invalid name keeps the box open with the reason), Esc cancels; focus then returns to the row.</summary>
    private void OnRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: TabViewModel tab } box || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (tab.CommitRename()) FocusRowGrip(box);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            tab.EndRename();
            FocusRowGrip(box);
        }
    }

    /// <summary>Leaving the box saves a valid name; an invalid one is dropped (the reason goes to the status line), so a
    /// half-typed name never stays open or reaches the config.</summary>
    private void OnRenameLostFocus(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not TabViewModel { IsRenaming: true } tab) return;
        if (!tab.CommitRename()) tab.EndRename();
    }

    private static void FocusRowGrip(Control from)
    {
        var row = from.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("row"));
        row?.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("grip"))?.Focus(NavigationMethod.Tab);
    }

    internal bool FocusSubTabName(TabViewModel tab)
    {
        if (this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.Classes.Contains("name") && b.DataContext == tab) is not { } box) return false;
        box.BringIntoView();
        if (!box.Focus(NavigationMethod.Tab)) return false;
        box.SelectAll();
        return true;
    }

    /// <summary>
    /// The row's ⋯ (#196) opens the same menu as a right-click, below the button. The menu is shared, so its placement goes
    /// back to the pointer when it closes, and a later right-click opens at the pointer again.
    /// </summary>
    private void OnRowMore(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("row")) is not { ContextMenu: { } menu } row) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.BottomEdgeAlignedRight;
        menu.Open(row);
        e.Handled = true;
    }

    private void OnRowMenuClosed(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        menu.PlacementTarget = null;
        menu.Placement = PlacementMode.Pointer;
    }

    private void OnRemoveSubTab(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabViewModel tab) _vm.RemoveSubTab(tab);
    }

    /// <summary>Alt+Up/Down moves the row holding the focus one step and saves the order (#156). A ComboBox keeps its own
    /// Alt+Down (open the list): it handles the key first, so a handled event is left alone. Enter on a live row (its grip
    /// or status line has the focus) shows its terminal tab (#253); buttons and lists handle their own Enter first, as
    /// does a subtab's name box, which only confirms the name (#748).</summary>
    private void OnRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || (sender as Control)?.DataContext is not TabViewModel tab) return;
        if (SelectVoiceRowWithKey(e, tab)) return;
        // F2 typed into a text box on the row (a subtab's name, the start command's arguments) stays there (#263).
        if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None && !tab.IsRenaming && e.Source is not TextBox)
        {
            e.Handled = true;
            BeginRename(tab);
            return;
        }
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && e.Source is not TextBox && tab.CanShowTerminal)
        {
            e.Handled = true;
            ShowTerminal(tab);
            return;
        }
        if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down)) return;
        e.Handled = true;
        MoveRow(tab, e.Key == Key.Up ? -1 : 1);
    }

    /// <summary>A left press on a free part of a live row (#253): the click completes on release, unless the pointer moved.</summary>
    private (Border Row, Point At, bool ProjectCell)? _rowPress;
    /// <summary>How far the pointer may move between press and release and still count as a click, not a drag.</summary>
    private const double RowClickSlop = 4;

    private void OnRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _rowPress = null;
        // The press decides where the click is: the Project cell of a tab with a terminal opens the embedded view (#367, on any
        // platform), the rest of the row shows the tab where that is supported.
        if (sender is Border { DataContext: TabViewModel tab } row && e.GetCurrentPoint(row).Properties.IsLeftButtonPressed
            && IsFreeRowArea(row, e.Source as Visual) && IsProjectCell(row, e.Source as Visual) is var cell
            && (tab.CanShowTerminal || cell && tab.HasOpenTerminal))
            _rowPress = (row, e.GetPosition(row), cell);
    }

    private void OnRowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_rowPress is not { } press || !ReferenceEquals(sender, press.Row)) return;
        _rowPress = null;
        var moved = e.GetPosition(press.Row) - press.At;
        if (e.InitialPressMouseButton != MouseButton.Left || Math.Abs(moved.X) > RowClickSlop || Math.Abs(moved.Y) > RowClickSlop
            || !IsFreeRowArea(press.Row, e.Source as Visual) || press.Row.DataContext is not TabViewModel tab) return;
        // The Project cell of a running tab opens its terminal inside BoosterAI (#367); the rest of the row shows Windows Terminal.
        if (press.ProjectCell && tab.HasOpenTerminal && !_vm.IsClosingAll)
        {
            e.Handled = true;
            OpenTerminalView(tab);
            return;
        }
        if (!tab.CanShowTerminal) return;
        e.Handled = true;
        ShowTerminal(tab);
    }

    /// <summary>
    /// The row's hover preview (#429) opens only for a tab with a terminal to show and never over the row's other popups: not while
    /// the status popup a click or key opened is up, the row menu is open, the row is renamed or pressed, or all tabs close.
    /// </summary>
    private void OnRowPreviewOpening(object? sender, CancelRoutedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, sender)) return;
        if (!PreviewAllowed(sender as Border)) e.Cancel = true;
    }

    internal bool PreviewAllowed(Border? row) =>
        row is { DataContext: TabViewModel { OpensTerminal: true, IsRenaming: false } } && !_vm.IsClosingAll && _statusPeek?.IsOpen != true
        && row.ContextMenu?.IsOpen != true && _rowPress is null;

    /// <summary>
    /// Whether <paramref name="source"/> is a free part of <paramref name="row"/> (#253): the row's background, name or other
    /// plain text. Its controls keep their own clicks: buttons (status, Start, ↻, Continue, folder, ×, the question badge, ⋯),
    /// the tick, the lists, the subtab's name box, the grip, the usage meters and the agent's status line. Anything in a popup
    /// (a list's dropdown, the status or question panel) is outside the row's visual tree.
    /// </summary>
    internal static bool IsFreeRowArea(Border row, Visual? source)
    {
        if (source is null || !(ReferenceEquals(source, row) || row.IsVisualAncestorOf(source))) return false;
        for (var v = source; v is not null && !ReferenceEquals(v, row); v = v.GetVisualParent())
            if (v is Button or ToggleButton or ComboBox or TextBox or MenuItem
                || v is StyledElement el && (el.Classes.Contains("grip") || el.Classes.Contains("limit-meter") || el.Classes.Contains("quota-meters") || el.Classes.Contains("agent-status")))
                return false;
        return true;
    }

    /// <summary>Raised before a row's terminal tab is shown (#253), so tests can see which clicks and keys reach it.</summary>
    internal event Action<TabViewModel>? TerminalShown;

    /// <summary>The row click, Enter and the row menu all use the same path as the old terminal icon (#213).</summary>
    private void ShowTerminal(TabViewModel tab)
    {
        if (_vm.IsClosingAll) return;
        TerminalShown?.Invoke(tab);
        if (ActivateDetached(tab)) return;
        _vm.ShowTerminal(tab);
    }

    private void OnRowMoveUp(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabViewModel tab) MoveRow(tab, -1);
    }

    private void OnRowMoveDown(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabViewModel tab) MoveRow(tab, 1);
    }

    /// <summary>The list rebuilds its rows after a move, so the moved row's grip takes the focus back (Alt+Down again moves it on).</summary>
    private void MoveRow(TabViewModel tab, int delta)
    {
        if (!_vm.MoveStep(tab, delta)) return;
        Dispatcher.UIThread.Post(() => FocusGrip(tab), DispatcherPriority.Loaded);
    }

    internal bool FocusGrip(TabViewModel tab) =>
        this.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("grip") && b.DataContext == tab)
            ?.Focus(NavigationMethod.Tab) == true;

    private async void OnTabDragStart(object? sender, PointerPressedEventArgs e)
    {
        // Only the left button drags; the right one opens the row menu (#156).
        if ((sender as Control)?.DataContext is not TabViewModel tab || !e.GetCurrentPoint(sender as Visual).Properties.IsLeftButtonPressed) return;
        var index = _vm.Tabs.IndexOf(tab);
        if (index < 0) return;
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(TabDragFormat, index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        e.Handled = true;
        _dragSource = tab;
        try { await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Move); }
        finally
        {
            _dragSource = null;
            ClearDropTarget();
        }
    }

    /// <summary>The row being dragged from this window, so the drop line can show where the drop really lands (#196).</summary>
    private TabViewModel? _dragSource;
    private Border? _dropMarked;

    private void OnTabDragOver(object? sender, DragEventArgs e)
    {
        if (sender is not Border { DataContext: TabViewModel target } row || !e.DataTransfer.Contains(TabDragFormat)
            || DropMark(row, _dragSource, target, e.GetPosition(row).Y < row.Bounds.Height / 2) is not { } mark)
        {
            ClearDropTarget();
            e.DragEffects = DragDropEffects.None;
            return;
        }
        e.DragEffects = DragDropEffects.Move;
        SetDropTarget(mark.Border, mark.Before);
        e.Handled = true;
    }

    /// <summary>
    /// Where the drop line goes: a subtab moves within its own project, so the line sits on the row inside the card; a
    /// project lands before or after a whole group (MoveTabRelative), so the line marks the card's top or bottom edge.
    /// Null where the drop would do nothing (a subtab over another project, a project over its own group).
    /// </summary>
    internal (Border Border, bool Before)? DropMark(Border row, TabViewModel? source, TabViewModel target, bool before)
    {
        if (source is null) return (row, before); // a drag from elsewhere: as before
        if (source.Parent is { } parent) return target.Parent == parent && target != source ? (row, before) : null;
        var project = target.Parent ?? target;
        if (project == source) return null;
        var edge = before ? project : _vm.Tabs.LastOrDefault(t => t == project || t.Parent == project) ?? project;
        var segment = this.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("segment") && b.DataContext == edge);
        return segment is null ? (row, before) : (segment, before);
    }

    private void OnTabDragLeave(object? sender, DragEventArgs e) => ClearDropTarget();

    private void OnTabDrop(object? sender, DragEventArgs e)
    {
        if (sender is not Border target || target.DataContext is not TabViewModel tab
            || !int.TryParse(e.DataTransfer.TryGetValue(TabDragFormat), out var sourceIndex)) return;

        var targetIndex = _vm.Tabs.IndexOf(tab);
        if (targetIndex < 0) return;
        var after = e.GetPosition(target).Y >= target.Bounds.Height / 2;
        if (sourceIndex < 0 || sourceIndex >= _vm.Tabs.Count) return;
        _vm.MoveTabRelative(_vm.Tabs[sourceIndex], tab, after);
        ClearDropTarget();
        e.DragEffects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void SetDropTarget(Border target, bool before)
    {
        var name = before ? "drop-before" : "drop-after";
        if (_dropMarked == target && target.Classes.Contains(name)) return;
        ClearDropTarget();
        target.Classes.Add(name);
        _dropMarked = target;
    }

    private void ClearDropTarget()
    {
        if (_dropMarked is not { } target) return;
        target.Classes.Remove("drop-before");
        target.Classes.Remove("drop-after");
        _dropMarked = null;
    }

    private bool _askingResume;

    private async void OnLaunch(object? sender, RoutedEventArgs e)
    {
        if (_vm.SystemUpdate.IsWindowOpen) return; // #468: no agent starts while the update window locks the main window
        // Context that Close all saved (#378): with the setting on Ask, Start all first asks whether the tabs that have it use it.
        bool? withContext = null;
        if (_vm.AsksResume)
        {
            if (_askingResume) return;
            _askingResume = true;
            try
            {
                var answer = await new ConfirmChoiceWindow(_vm.ResumeQuestion()).ShowDialog<ChoiceAnswer>(this);
                if (answer == ChoiceAnswer.Cancel) return;
                withContext = answer == ChoiceAnswer.Confirm;
            }
            finally { _askingResume = false; }
        }
        // The blocking part runs off the UI thread (#383): the window keeps drawing while a cold WSL boots.
        if (!await _vm.LaunchAsync(withContext)) return;
        var (close, showTray, minimize) = AfterLaunchPolicy.Decide(_vm.AfterLaunch, OperatingSystem.IsWindows());
        // The ghost window (#393): closing would leave the tabs running where nobody can see them, so BoosterAI goes to the tray.
        if (close && _vm.TerminalsHidden && TerminalHider.Supported) { if (TrayAvailable()) HideToTray(afterStart: true); else WindowState = WindowState.Minimized; return; }
        if (close) { Close(); return; }
        // Windows gets the tray icon whether the window stays open or is minimized. With the tray setting on (and a
        // tray), minimizing hides the window to the tray icon; otherwise the taskbar button stays.
        if (showTray && Application.Current is App app) app.ShowTray(this);
        if (minimize) WindowState = WindowState.Minimized;
    }

    private async void OnUpdateInstall(object? sender, RoutedEventArgs e)
    {
        // The prompt is the confirmation: open tabs keep running but are no longer watched. Also Try again (#331);
        // "Restarting …" stays in the bar until the process exits.
        if (await InstallAvailableAppUpdateAsync()
            && Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime life)
            life.Shutdown();
    }

    private async void OnUpdatePage(object? sender, RoutedEventArgs e)
    {
        try { if (TopLevel.GetTopLevel(this)?.Launcher is { } l) await l.LaunchUriAsync(new Uri(_vm.Update.PageUrl)); }
        catch (Exception ex) { _vm.ShowError(ErrorKind.Link, Loc.Format("status.linkOpenFailed", ex.Message), () => OnUpdatePage(sender, e)); }
    }

    private ReleaseNotesWindow? _news;

    /// <summary>Where What's new gets its data; tests replace it so no request leaves the machine.</summary>
    internal static Func<IReleaseNotesSource> NewsSource { get; set; } = ReleaseNotesSource.ForApp;

    /// <summary>The open What's new view, if any.</summary>
    internal ReleaseNotesWindow? News => _news;

    /// <summary>
    /// "Show more" in the update bar and the version link (#252): What's new in BoosterAI, from the running version to
    /// the offered release, or what is new since the version this one was updated from. An open view is reused.
    /// </summary>
    private async void OnUpdateMore(object? sender, RoutedEventArgs e)
    {
        var range = _vm.Update.MoreRange;
        if (_news is { } open && open.ViewModel.LatestOnly && open.ViewModel.Range == range)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        _news?.Close();
        var news = new ReleaseNotesWindow(new ReleaseNotesViewModel(NewsSource(), range, _vm.Update.OfferedRelease, latestOnly: true));
        _news = news;
        news.Closed += (_, _) => { if (_news == news) _news = null; };
        news.Show(this);
        await news.LoadAsync();
    }

    private void OnUpdateLater(object? sender, RoutedEventArgs e) => _vm.Update.Later();

    private void OnUpdateClose(object? sender, RoutedEventArgs e) => _vm.Update.Close();

    private void OnUpdateSkip(object? sender, RoutedEventArgs e) => _vm.Update.Skip();

    private void OnAllowDenied(object? sender, RoutedEventArgs e) => _vm.AllowDenied();

    private void OnDismissDenied(object? sender, RoutedEventArgs e) => _vm.DismissDenied();

    private void OnInstallCli(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is CliOffer offer) _vm.InstallCli(offer.Cli);
    }

    private void OnDismissMissing(object? sender, RoutedEventArgs e) => _vm.Setup.DismissMissing();

    private async void OnInstallWsl(object? sender, RoutedEventArgs e)
    {
        if (await ConfirmSetupWindow.Wsl().ShowDialog<bool>(this)) _vm.InstallWsl();
    }

    private void OnStartTab(object? sender, RoutedEventArgs e)
    {
        if (!_vm.IsClosingAll && (sender as Control)?.DataContext is TabViewModel tab) _vm.StartTab(tab);
    }

    /// <summary>
    /// The row's checkbox (#272), bound one way so that only this decides: ticking includes the tab at Start, and starts it at once
    /// while a session runs (#339); unticking a running tab closes it, after a question when it is not resting. Cancel restores the tick without touching the config.
    /// </summary>
    private async void OnEnabledClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.DataContext is not TabViewModel tab) return;
        if (box.IsChecked == true) { tab.RequestTick(); return; }
        await UntickAsync(tab);
        if (!tab.Enabled) EmptyDetachedOf(tab);
        // The click unticked the box itself; a cancelled question keeps the tab ticked, and re-raising an unchanged Enabled does not
        // reach a one-way binding the click overrode, so the box is set back to the tab's state here (found with #433's test).
        box.SetCurrentValue(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, tab.Enabled);
    }

    /// <summary>
    /// Unticks <paramref name="tab"/> as its row's checkbox does (#272): a resting tab closes at once, an active one asks first and
    /// cancelling keeps it ticked. The terminal view's ⋮ menu item Stäng av (#433) uses exactly this.
    /// </summary>
    internal async Task UntickAsync(TabViewModel tab)
    {
        if (!tab.Enabled) return;
        if (tab.RequestUntick() != UntickOutcome.Confirm) return;
        switch (await new ConfirmCloseTabWindow(CloseTabQuestion.For(tab, _vm.Tabs)).ShowDialog<CloseTabChoice>(DialogOwner))
        {
            case CloseTabChoice.Save: tab.ConfirmUntick(force: false); break;
            case CloseTabChoice.Force: tab.ConfirmUntick(force: true); break;
            default: tab.CancelUntick(); break;
        }
    }

    /// <summary>An unticked tab could not close (or took too long): its progress dialog offers Force close and Cancel.</summary>
    private void ShowTabClose(CloseAllOperation operation) => Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
    {
        if (operation.Active && IsVisible) await new CloseAllWindow(operation).ShowDialog(this);
    });

    private async void OnCloseAll(object? sender, RoutedEventArgs e)
    {
        if (_vm.CanCloseAll) await new CloseAllWindow(_vm.PrepareCloseAll()).ShowDialog(this);
    }

    private void OnShowTerminal(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabViewModel { CanShowTerminal: true } tab) ShowTerminal(tab);
    }

    private async void OnRestart(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabViewModel tab) await RestartTabAsync(tab);
    }

    /// <summary>
    /// The row's restart button: reloads the orchestra, restarts, or, for a changed running tab, asks the same questions and restarts
    /// now. The terminal view's agent and model menu (#394) uses it as is.
    /// </summary>
    internal async Task RestartTabAsync(TabViewModel tab)
    {
        if (_vm.IsClosingAll) return;
        if (tab.IsAlive && !tab.IsChanged) { _vm.ReloadOrchestra(tab); return; }
        if (!tab.IsChanged) { _vm.Restart(tab, resume: tab.ContinuesOnRestart); return; }
        // A changed running tab: a second click cancels the wait; an idle CLI restarts at once; otherwise ask.
        // A waiting model switch (#279) is cancelled with its choices restored; any other wait just ends.
        if (tab.PendingRestart) { if (tab.PendingSwitch is not null) _vm.CancelSwitch(tab); else { tab.PendingRestart = false; tab.SendContext = null; } return; }
        // A fresh start of another agent, account or model with the handover setting on Ask (#375): send the context along?
        if (_vm.AsksHandoff(tab))
        {
            var answer = await new ConfirmChoiceWindow(ChoiceQuestion.SendContext(tab)).ShowDialog<ChoiceAnswer>(DialogOwner);
            if (answer == ChoiceAnswer.Cancel) return;
            tab.SendContext = answer == ChoiceAnswer.Confirm;
        }
        if (tab.Activity == Activity.Idle) { _vm.RestartChanged(tab); return; }
        switch (await new ConfirmRestartWindow(tab).ShowDialog<RestartChoice>(DialogOwner))
        {
            case RestartChoice.Now: _vm.RestartChanged(tab); break;
            default: tab.SendContext = null; break;
        }
    }

    private async void OnRestartAll(object? sender, RoutedEventArgs e)
    {
        if (!_vm.CanRestartAll) return;
        var plan = _vm.PlanRestartAll();
        var choice = RestartChoice.Now;
        // Busy changed tabs are never interrupted silently: one question for all of them.
        if (plan.Busy.Count > 0) choice = await new ConfirmRestartWindow(plan.Busy).ShowDialog<RestartChoice>(this);
        _vm.RestartAll(plan, choice);
    }

    private async void OnOptimizeWsl(object? sender, RoutedEventArgs e)
    {
        var sw = new SettingsWindow(_vm) { SelectedTabIndex = 2, SelectedOptimizationSectionIndex = 1 };
        await sw.ShowDialog(this);
    }

    private void OnDismissOptimization(object? sender, RoutedEventArgs e) => _vm.Optimization.DismissBanner();

    private void OnErrorFirst(object? sender, RoutedEventArgs e) => RunErrorAction(0);

    private void OnErrorSecond(object? sender, RoutedEventArgs e) => RunErrorAction(1);

    private void OnErrorClose(object? sender, RoutedEventArgs e) => _vm.Error.Hide();

    private void OnQuotaClose(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is QuotaNotice notice) _vm.Quota.Close(notice);
    }

    private void OnModelUpgradeSwitch(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ModelUpgradeRow row) _vm.ApplyModelUpgrade(row);
    }

    private void OnModelUpgradeLater(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ModelUpgradeRow row) _vm.PostponeModelUpgrade(row);
    }

    private async void RunErrorAction(int index)
    {
        var error = _vm.Error;
        if (!error.IsVisible || index >= error.Actions.Count) return;
        var action = error.Actions[index];
        switch (action)
        {
            case ErrorAction.Retry:
                error.Retry();
                break;
            case ErrorAction.Details:
                if (error.Tab is { } tab) OpenStatusPeek(tab);
                break;
            default:
                // The banner stays until closed: the fix in Settings does not by itself show that the cause is gone.
                var settings = new SettingsWindow(_vm);
                switch (action)
                {
                    case ErrorAction.TerminalSettings when OperatingSystem.IsWindows():
                        settings.SelectedTabIndex = 2;
                        settings.SelectedOptimizationSectionIndex = 2;
                        break;
                    case ErrorAction.TerminalSettings: settings.ShowGeneral(SettingsWindow.GeneralTerminal); break;
                    case ErrorAction.AgentSettings: settings.SelectedTabIndex = 4; break;
                    default: settings.SelectedTabIndex = 0; break;
                }
                await settings.ShowDialog(this);
                break;
        }
    }
}
