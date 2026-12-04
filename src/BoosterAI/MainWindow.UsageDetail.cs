using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// The usage detail view (#350): a pointer click on a row's status dot or usage meters (or the status popup's "Användning och
/// historik") replaces the main page's content with <see cref="UsageDetailView"/> for that tab, in this window. Tillbaka, Esc and
/// Backspace return to the main page with the list's scroll position and the focus it had. Enter/Space on the status dot still opens
/// the popup, and a click on the row itself still shows the tab in Windows Terminal (#253).
/// </summary>
public partial class MainWindow
{
    private UsageDetailViewModel? _usageDetail;
    private (IInputElement? Focus, Vector Offset, NavigationMethod Method)? _usageReturn;

    /// <summary>The tab the detail view shows; null while the main page shows.</summary>
    internal TabViewModel? UsageDetailTab => _usageDetail?.Tab;

    /// <summary>The detail view's model; screenshots seed its history.</summary>
    internal UsageDetailViewModel? UsageDetailModel => _usageDetail;

    /// <summary>Opens the detail view for <paramref name="tab"/>; <paramref name="from"/> gets the focus back when it closes.</summary>
    internal void OpenUsageDetail(TabViewModel tab, IInputElement? from = null, NavigationMethod method = NavigationMethod.Pointer)
    {
        CloseStatusPeek(restoreFocus: false);
        CloseTerminalView();
        if (from is Control control) ToolTip.SetIsOpen(control, false);
        if (_usageDetail is null)
        {
            var focused = FocusManager?.GetFocusedElement();
            _usageReturn = (from ?? focused, ListScroll.Offset, method);
            _vm.Tabs.CollectionChanged += OnUsageDetailTabsChanged;
        }
        _usageDetail?.Dispose();
        _usageDetail = new UsageDetailViewModel(_vm, tab);
        UsageDetail.DataContext = _usageDetail;
        UsageDetail.BackRequested -= CloseUsageDetail;
        UsageDetail.BackRequested += CloseUsageDetail;
        UsageDetail.RestartRequested -= OnUsageDetailRestart;
        UsageDetail.RestartRequested += OnUsageDetailRestart;
        UsageDetail.UseResetRequested -= OnUsageDetailUseReset;
        UsageDetail.UseResetRequested += OnUsageDetailUseReset;
        MainPage.IsVisible = false;
        UsageDetail.IsVisible = true;
        // Enter on the detail view must never start the tabs through the main page's default button.
        LaunchButton.IsDefault = false;
        Dispatcher.UIThread.Post(() => UsageDetail.FocusBack(method), DispatcherPriority.Loaded);
    }

    /// <summary>Back to the main page, with the list scrolled and focused as before the view opened.</summary>
    internal void CloseUsageDetail()
    {
        if (_usageDetail is null) return;
        _vm.Tabs.CollectionChanged -= OnUsageDetailTabsChanged;
        _usageDetail.Dispose();
        _usageDetail = null;
        UsageDetail.IsVisible = false;
        UsageDetail.DataContext = null;
        MainPage.IsVisible = true;
        LaunchButton.IsDefault = true;
        var back = _usageReturn;
        _usageReturn = null;
        if (back is not { } r) return;
        ListScroll.Offset = r.Offset;
        // After the page's layout: the list's extent is back, so the offset holds, and the control can take the focus again.
        Dispatcher.UIThread.Post(() =>
        {
            ListScroll.Offset = r.Offset;
            if (r.Focus is InputElement { IsEffectivelyVisible: true } element) element.Focus(r.Method);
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
