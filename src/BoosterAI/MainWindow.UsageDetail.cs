using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// A pointer click on a row's status dot or usage meters replaces the main page with <see cref="UsageDetailView"/> for that tab,
/// opening with resource or usage details respectively. Both views are also available from the status popup. Tillbaka, Esc and
/// Backspace return to the main page with the list's scroll position and the focus it had. Enter/Space open the respective page
/// too, and a click on the row itself still opens its terminal. #482: a terminal pane header's status dot and usage meters open the
/// same page over the terminal view, which stays open behind it (panes, layout and sessions untouched); Tillbaka returns to it with
/// the same pane focused.
/// </summary>
public partial class MainWindow
{
    private UsageDetailViewModel? _usageDetail;
    private ModelGaugeBox? _statisticsCard;
    private (IInputElement? Focus, Vector Offset, NavigationMethod Method)? _usageReturn;

    /// <summary>
    /// #482: the terminal view waits hidden behind a usage page, and gets its focused pane back on Tillbaka: the pane that then shows
    /// <see cref="_terminalBehindModel"/> (a resize may rearrange the panes meanwhile), else the one at <see cref="_terminalBehindPane"/>.
    /// </summary>
    private bool _terminalBehindUsage;
    private int _terminalBehindPane;
    private TerminalViewModel? _terminalBehindModel;

    /// <summary>Whether the terminal view waits behind a usage page (tests).</summary>
    internal bool TerminalBehindUsagePage => _terminalBehindUsage;

    /// <summary>The tab the detail view shows; null while the main page shows.</summary>
    internal TabViewModel? UsageDetailTab => _usageDetail?.Tab;

    /// <summary>The detail view's model; screenshots seed its history.</summary>
    internal UsageDetailViewModel? UsageDetailModel => _usageDetail;

    /// <summary>Opens the detail view for <paramref name="tab"/>; <paramref name="from"/> gets the focus back when it closes.</summary>
    internal void OpenUsageDetail(TabViewModel tab, IInputElement? from = null, NavigationMethod method = NavigationMethod.Pointer,
        bool showResourceHistory = false, bool sample = false)
    {
        CloseAccountStatistics();
        if (_usageDetail is null) _vm.Tabs.CollectionChanged += OnUsageDetailTabsChanged;
        _usageDetail?.Dispose();
        _usageDetail = new UsageDetailViewModel(_vm, tab, showResourceHistory, sample);
        UsageDetail.DataContext = _usageDetail;
        UsageDetail.BackRequested -= CloseUsageDetail;
        UsageDetail.BackRequested += CloseUsageDetail;
        UsageDetail.RestartRequested -= OnUsageDetailRestart;
        UsageDetail.RestartRequested += OnUsageDetailRestart;
        UsageDetail.UseResetRequested -= OnUsageDetailUseReset;
        UsageDetail.UseResetRequested += OnUsageDetailUseReset;
        ShowUsagePage(UsageDetail, from, method, () => UsageDetail.FocusBack(method));
        UsageDetail.SetBackTarget(_terminalBehindUsage);
    }

    /// <summary>Back to the main page, with the list scrolled and focused as before the view opened.</summary>
    internal void CloseUsageDetail()
    {
        if (_usageDetail is null) return;
        _vm.Tabs.CollectionChanged -= OnUsageDetailTabsChanged;
        _usageDetail.Dispose();
        _usageDetail = null;
        ReturnFromUsagePage(UsageDetail);
    }

    private void OnModelGauge(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ModelGaugeBox card } button)
            OpenAccountStatistics(card, button, button.Classes.Contains(":focus-visible") ? NavigationMethod.Tab : NavigationMethod.Pointer);
    }

    internal AccountStatisticsViewModel OpenAccountStatistics(ModelGaugeBox card, IInputElement? from = null,
        NavigationMethod method = NavigationMethod.Unspecified, bool sample = false)
    {
        CloseUsageDetail();
        _statisticsCard = card;
        (AccountStatisticsPage.DataContext as AccountStatisticsViewModel)?.StopFollowingLogin();
        var model = _vm.AccountStatistics(card, sample);
        model.FollowLogin();
        AccountStatisticsPage.DataContext = model;
        AccountStatisticsPage.BackRequested -= CloseAccountStatistics;
        AccountStatisticsPage.BackRequested += CloseAccountStatistics;
        AccountStatisticsPage.SettingsCard.ModeRequested -= OnPageModeRequested;
        AccountStatisticsPage.SettingsCard.ModeRequested += OnPageModeRequested;
        AccountStatisticsPage.SettingsCard.SettingsRequested -= OnPageSettingsRequested;
        AccountStatisticsPage.SettingsCard.SettingsRequested += OnPageSettingsRequested;
        if (!sample) _vm.SetupAgentsOpened();
        ShowUsagePage(AccountStatisticsPage, from, method, () => AccountStatisticsPage.FocusBack(method));
        if (!sample) _ = model.RefreshAsync();
        return model;
    }

    /// <summary>#787: a permission mode picked on the page. While Settings is open over it, the same choice is made and asked about there.</summary>
    private async void OnPageModeRequested(AgentInfo agent, bool repair)
    {
        if (AccountStatisticsPage.DataContext is not AccountStatisticsViewModel model || OwnedWindows.OfType<SettingsWindow>().Any()) return;
        await model.ChangeModeAsync(agent, a => ConfirmSetupWindow.AgentMode(a).ShowDialog<bool>(this), repair);
    }

    private async void OnPageSettingsRequested(AgentInfo agent, int section)
    {
        var settings = new SettingsWindow(_vm);
        settings.ShowAgent(agent, section);
        await settings.ShowDialog(this);
    }

    internal void CloseAccountStatistics()
    {
        if (_statisticsCard is not { } card) return;
        _statisticsCard = null;
        (AccountStatisticsPage.DataContext as AccountStatisticsViewModel)?.StopFollowingLogin();
        // A new quota reading can replace the original button while the page is open.
        ReturnFromUsagePage(AccountStatisticsPage, () => ModelGaugeRow.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.IsEffectivelyEnabled && b.DataContext is ModelGaugeBox current && current.Agent == card.Agent && current.Key == card.Key));
    }

    private void ShowUsagePage(Control page, IInputElement? from, NavigationMethod method, Action focusBack)
    {
        CloseStatusPeek(restoreFocus: false);
        if (from is Control control) ToolTip.SetIsOpen(control, false);
        _usageReturn ??= (from ?? FocusManager?.GetFocusedElement(), ListScroll.Offset, method);
        // #482: over the terminal view the page only hides it, so Tillbaka finds the same panes, layout and sessions.
        if (_terminalOpen && !_terminalBehindUsage)
        {
            _terminalBehindUsage = true;
            _terminalBehindPane = _focusedPane;
            _terminalBehindModel = TerminalModel;
            TerminalPage.Suspended = true;
            TerminalPage.IsVisible = false;
        }
        MainPage.IsVisible = false;
        page.IsVisible = true;
        // Enter on either usage page must never start tabs through the main page's default button.
        LaunchButton.IsDefault = false;
        Dispatcher.UIThread.Post(() => { if (page.IsVisible) focusBack(); }, DispatcherPriority.Loaded);
    }

    private void ReturnFromUsagePage(Control page, Func<InputElement?>? alternateFocus = null)
    {
        page.IsVisible = false;
        page.DataContext = null;
        var back = _usageReturn;
        _usageReturn = null;
        if (_terminalBehindUsage)
        {
            ReturnToTerminalView(back);
            return;
        }
        MainPage.IsVisible = true;
        LaunchButton.IsDefault = true;
        if (back is not { } r) return;
        ListScroll.Offset = r.Offset;
        // After the page's layout: the list's extent is back, so the offset holds, and the control can take the focus again.
        Dispatcher.UIThread.Post(() =>
        {
            if (!MainPage.IsVisible) return;
            ListScroll.Offset = r.Offset;
            if (r.Focus is InputElement { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } element && element.Focus(r.Method)) return;
            alternateFocus?.Invoke()?.Focus(r.Method);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// #482: Tillbaka from a usage page opened over the terminal view: the view shows again as it was, with the same pane focused. The
    /// keyboard goes back to the header button that opened the page when the keyboard opened it, else to the pane's terminal.
    /// </summary>
    private void ReturnToTerminalView((IInputElement? Focus, Vector Offset, NavigationMethod Method)? back)
    {
        _terminalBehindUsage = false;
        var shown = _terminalBehindModel is { } model ? _panes.IndexOf(model) : -1;
        _terminalBehindModel = null;
        var pane = shown >= 0 ? shown : Math.Clamp(_terminalBehindPane, 0, Math.Max(0, _panes.Count - 1));
        _focusedPane = pane;
        TerminalPage.IsVisible = true;
        TerminalPage.Suspended = false;
        TerminalPage.SetFocusedPane(pane, focusKeyboard: false);
        LaunchButton.IsDefault = false;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_terminalOpen || !TerminalPage.IsVisible) return;
            if (back is { Method: NavigationMethod.Tab, Focus: InputElement { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } element }
                && element.Focus(NavigationMethod.Tab)) return;
            TerminalPage.FocusTerminal();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// #482: the terminal view closed while it waited behind a usage page (its last tab went away): the page stays, and its Tillbaka now
    /// leads to the main page with the list's scroll position and focus from before the terminal view opened.
    /// </summary>
    private void DetachTerminalFromUsagePage((IInputElement? Focus, Vector Offset)? terminalReturn)
    {
        _terminalBehindUsage = false;
        _terminalBehindModel = null;
        _usageReturn = (terminalReturn?.Focus, terminalReturn?.Offset ?? ListScroll.Offset, NavigationMethod.Unspecified);
        if (UsageDetail.IsVisible) UsageDetail.SetBackTarget(terminalView: false);
    }

    private void OnUsageDetailTabsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // The tab was removed while its view showed: nothing left to show.
        if (_usageDetail is { } detail && !_vm.Tabs.Contains(detail.Tab)) CloseUsageDetail();
    }

    private void OnUsageDetailRestart()
    {
        if (_usageDetail?.Tab is not { } tab) return;
        // OnRestart reads the tab from the sender's DataContext, as from the row's ↻.
        OnRestart(new Control { DataContext = tab }, new RoutedEventArgs());
    }

    private void OnUsageDetailUseReset()
    {
        if (_usageDetail?.Tab is { } tab) _ = UseResetFromPeekAsync(tab);
    }
}
