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
/// Backspace return to the main page with the list's scroll position and the focus it had. Enter/Space on the status dot still opens
/// the popup, and a click on the row itself still shows the tab in Windows Terminal (#253).
/// </summary>
public partial class MainWindow
{
    private UsageDetailViewModel? _usageDetail;
    private ModelGaugeBox? _statisticsCard;
    private (IInputElement? Focus, Vector Offset, NavigationMethod Method)? _usageReturn;

    /// <summary>The tab the detail view shows; null while the main page shows.</summary>
    internal TabViewModel? UsageDetailTab => _usageDetail?.Tab;

    /// <summary>The detail view's model; screenshots seed its history.</summary>
    internal UsageDetailViewModel? UsageDetailModel => _usageDetail;

    /// <summary>Opens the detail view for <paramref name="tab"/>; <paramref name="from"/> gets the focus back when it closes.</summary>
    internal void OpenUsageDetail(TabViewModel tab, IInputElement? from = null, NavigationMethod method = NavigationMethod.Pointer,
        bool showResourceHistory = false)
    {
        CloseAccountStatistics();
        if (_usageDetail is null) _vm.Tabs.CollectionChanged += OnUsageDetailTabsChanged;
        _usageDetail?.Dispose();
        _usageDetail = new UsageDetailViewModel(_vm, tab, showResourceHistory);
        UsageDetail.DataContext = _usageDetail;
        UsageDetail.BackRequested -= CloseUsageDetail;
        UsageDetail.BackRequested += CloseUsageDetail;
        UsageDetail.RestartRequested -= OnUsageDetailRestart;
        UsageDetail.RestartRequested += OnUsageDetailRestart;
        UsageDetail.UseResetRequested -= OnUsageDetailUseReset;
        UsageDetail.UseResetRequested += OnUsageDetailUseReset;
        ShowUsagePage(UsageDetail, from, method, () => UsageDetail.FocusBack(method));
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
        var model = _vm.AccountStatistics(card, sample);
        AccountStatisticsPage.DataContext = model;
        AccountStatisticsPage.BackRequested -= CloseAccountStatistics;
        AccountStatisticsPage.BackRequested += CloseAccountStatistics;
        ShowUsagePage(AccountStatisticsPage, from, method, () => AccountStatisticsPage.FocusBack(method));
        if (!sample) _ = model.RefreshAsync();
        return model;
    }

    internal void CloseAccountStatistics()
    {
        if (_statisticsCard is not { } card) return;
        _statisticsCard = null;
        // A new quota reading can replace the original button while the page is open.
        ReturnFromUsagePage(AccountStatisticsPage, () => ModelGaugeRow.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.IsEffectivelyEnabled && b.DataContext is ModelGaugeBox current && current.Agent == card.Agent && current.Key == card.Key));
    }

    private void ShowUsagePage(Control page, IInputElement? from, NavigationMethod method, Action focusBack)
    {
        CloseStatusPeek(restoreFocus: false);
        CloseTerminalView();
        if (from is Control control) ToolTip.SetIsOpen(control, false);
        _usageReturn ??= (from ?? FocusManager?.GetFocusedElement(), ListScroll.Offset, method);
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
        MainPage.IsVisible = true;
        LaunchButton.IsDefault = true;
        var back = _usageReturn;
        _usageReturn = null;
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
