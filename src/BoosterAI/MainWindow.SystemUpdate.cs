using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

public partial class MainWindow
{
    private async void OnMaintenanceRestartNow(object? sender, RoutedEventArgs e)
    {
        var confirmed = await ConfirmSetupWindow.MaintenanceRestart(_vm.MaintenanceRestart.Affected).ShowDialog<bool>(this);
        await _vm.MaintenanceRestart.RestartAsync(confirmed);
    }
    private async void OnMaintenanceRestartWait(object? sender, RoutedEventArgs e)
    {
        var confirmed = await ConfirmSetupWindow.MaintenanceRestart(_vm.MaintenanceRestart.Affected, wait: true).ShowDialog<bool>(this);
        _vm.MaintenanceRestart.Wait(confirmed);
    }
    private void OnMaintenanceRestartClose(object? sender, RoutedEventArgs e) => _vm.MaintenanceRestart.Dismiss();
    private void OnMaintenanceRestartCancel(object? sender, RoutedEventArgs e) => _vm.MaintenanceRestart.CancelWait();
    private async void OnMaintenanceRestartRetry(object? sender, RoutedEventArgs e) => await _vm.MaintenanceRestart.RetryAsync();

    /// <summary>Now (#468): the update window over the main window asks for confirmation, then shows the run and its outcome.</summary>
    private void OnSystemUpdateNow(object? sender, RoutedEventArgs e)
    {
        if (!_vm.CanInstallSystemUpdate) return;
        _vm.SystemUpdate.OpenWindow();
    }

    private async void OnSystemUpdateConfirm(object? sender, RoutedEventArgs e)
    {
        if (!_vm.CanInstallSystemUpdate) return;
        await _vm.SystemUpdate.ConfirmWindowAsync();
    }

    private void OnSystemUpdateClose(object? sender, RoutedEventArgs e) => _vm.SystemUpdate.CloseWindow();

    /// <summary>
    /// While the update window is open the rest of the main window is locked (#468): its pages are disabled under the overlay, so
    /// neither a click, Tab nor a default button such as Start reaches them; the window takes the keyboard focus.
    /// </summary>
    private void SetUpSystemUpdateWindow()
    {
        void Apply()
        {
            var locked = _vm.SystemUpdate.IsWindowOpen;
            foreach (var page in new Control[] { MainPage, UsageDetail, AccountStatisticsPage, TerminalPage, MonitorToast, BoostCard }.Concat(_detached.Select(w => w.View))) page.IsEnabled = !locked;
            TerminalPage.IsUnderWindowPopup = locked; // #781: the Issueflow page's native window would cover this one
            if (locked) Dispatcher.UIThread.Post(FocusSystemUpdateWindow);
            else if (_vm.SwitchOffers.Count > 0) Dispatcher.UIThread.Post(ShowSwitchOffers); // questions that waited for the update
        }
        void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SystemUpdateViewModel.IsWindowOpen)) Apply();
            else if (e.PropertyName is nameof(SystemUpdateViewModel.IsConfirming) or nameof(SystemUpdateViewModel.ShowWindowClose))
                Dispatcher.UIThread.Post(FocusSystemUpdateWindow);
        }
        _vm.SystemUpdate.PropertyChanged += Changed;
        Closed += (_, _) => _vm.SystemUpdate.PropertyChanged -= Changed;
        SystemUpdateWindow.AddHandler(PointerPressedEvent, OnSystemUpdateBackdrop, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, OnSystemUpdateKey, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnSystemUpdateEscape, RoutingStrategies.Bubble);
        Apply();
    }

    /// <summary>The window's own button gets the focus: Update while confirming, Close once the run ended, else the window itself.</summary>
    private void FocusSystemUpdateWindow()
    {
        if (!_vm.SystemUpdate.IsWindowOpen) return;
        Control target = _vm.SystemUpdate.IsConfirming ? SystemUpdateConfirmButton
            : _vm.SystemUpdate.ShowWindowClose ? SystemUpdateCloseButton : SystemUpdateCard;
        target.Focus();
    }

    /// <summary>A click on the dimmed main window behind the card closes the window only once nothing runs.</summary>
    private void OnSystemUpdateBackdrop(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source && (source == SystemUpdateCard || SystemUpdateCard.IsVisualAncestorOf(source))) return;
        e.Handled = true;
        if (_vm.SystemUpdate.IsRunView) _vm.SystemUpdate.CloseWindow();
    }

    /// <summary>Esc cancels the confirmation or closes the outcome; while a part runs it does nothing.</summary>
    private void OnSystemUpdateEscape(object? sender, KeyEventArgs e)
    {
        if (!_vm.SystemUpdate.IsWindowOpen || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        _vm.SystemUpdate.CloseWindow();
    }

    /// <summary>
    /// Keys while the update window is open: the main window's shortcuts that open tabs or pages (Ctrl+Tab and the like) do not
    /// reach the locked pages. Zoom and full screen stay (they are handled before).
    /// </summary>
    private void OnSystemUpdateKey(object? sender, KeyEventArgs e)
    {
        if (!_vm.SystemUpdate.IsWindowOpen || e.Handled) return;
        if (e.Key == Key.Escape) return; // the window's own controls (a pinned output) close first, then OnSystemUpdateEscape
        if (e.Source is Visual source && !SystemUpdateWindow.IsVisualAncestorOf(source) && source != SystemUpdateWindow)
        {
            // Focus left the window (it was on a page when the window opened): bring it back instead of acting on a locked page.
            e.Handled = true;
            FocusSystemUpdateWindow();
        }
    }

    private void OnSystemUpdateLater(object? sender, RoutedEventArgs e) => _vm.SystemUpdate.Later();

    private async void OnSystemUpdateCopy(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is { } clipboard)
            await ClipboardPaste.TryAsync(() => clipboard.SetTextAsync(_vm.SystemUpdate.ManualCommand), m => _vm.ShowError(ErrorKind.Link, m, () => OnSystemUpdateCopy(sender, e)));
    }

    private async void OnSystemUpdateHelp(object? sender, RoutedEventArgs e)
    {
        try { if (Avalonia.Controls.TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(new Uri(WslUpdateLogic.HelpUrl)); }
        catch (Exception ex) { _vm.ShowError(ErrorKind.Link, Loc.Format("status.linkOpenFailed", ex.Message), () => OnSystemUpdateHelp(sender, e)); }
    }
}

public partial class ConfirmSetupWindow
{
    internal static ConfirmSetupWindow MaintenanceRestart(string affected, bool wait = false) => new(
        Loc.Get("maintenanceRestart.heading"), Loc.Get(wait ? "maintenanceRestart.wait.body" : "maintenanceRestart.body"),
        Loc.Get("maintenanceRestart.affected"), string.IsNullOrWhiteSpace(affected) ? Loc.Get("maintenanceRestart.none") : affected,
        Loc.Get("maintenanceRestart.detail"), Loc.Get(wait ? "maintenanceRestart.wait" : "maintenanceRestart.now"), Loc.Get("cancel"));
}
