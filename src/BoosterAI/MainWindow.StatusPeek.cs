using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace BoosterAI;

public partial class MainWindow
{
    private Flyout? _statusPeek;
    private StatusPeekButton? _statusPeekTarget;
    private Control? _hoverOutputTarget;

    private void OnStatusTipOpening(object? sender, CancelRoutedEventArgs e)
    {
        // A keyboard-opened view remains stable until dismissed; do not open a second preview over it.
        if (_statusPeek?.IsOpen == true) { e.Cancel = true; return; }
        // The agent box's preview (#221) waits while its list is open: the entries carry their own tips.
        if (sender is Panel panel && panel.Children.OfType<ComboBox>().Any(box => box.IsDropDownOpen)) { e.Cancel = true; return; }
        if (sender is Control { DataContext: TabViewModel } target)
        {
            if (ToolTip.GetTip(target) is ToolTip { Content: StatusPeekView view })
                view.MaxHeight = Math.Max(100, ClientSize.Height - 48);
            _hoverOutputTarget = target;
        }
    }

    private void OnStatusPeek(object? sender, RoutedEventArgs e)
    {
        if (sender is not StatusPeekButton { DataContext: TabViewModel tab } target) return;
        if (_statusPeekTarget == target && _statusPeek?.IsOpen == true) { CloseStatusPeek(restoreFocus: true); return; }
        // The status dot opens resource history; the meters open usage. Enter/Space open the popup with both links.
        if (!target.ActivatedByKeyboard)
        {
            OpenUsageDetail(tab, target, showResourceHistory: !target.Classes.Contains("usage-cell"));
            return;
        }
        ShowStatusPeek(target, tab);
    }

    /// <summary>The error banner's "Visa detaljer", or a Show in terminal that found no tab (#341): the tab's status popup, as a click on its status opens it.</summary>
    private void OpenStatusPeek(TabViewModel tab)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var target = this.GetVisualDescendants().OfType<StatusPeekButton>().FirstOrDefault(b => b.DataContext == tab);
            // No status button to open (the row is in a collapsed group): the explanation of this click must not wait for
            // an unrelated later opening of the popup (#343).
            if (target is null) { tab.ShowTerminalProblem = null; return; }
            target.BringIntoView();
            ShowStatusPeek(target, tab);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    internal void OpenStatusPeekForScreenshot(StatusPeekButton target, TabViewModel tab) => ShowStatusPeek(target, tab);

    private void ShowStatusPeek(StatusPeekButton target, TabViewModel tab)
    {
        CloseStatusPeek(restoreFocus: false);
        ToolTip.SetIsOpen(target, false);
        var (opensAbove, height) = StatusPeekSpace(target);
        var content = new StatusPeekView { DataContext = tab, MaxHeight = height, ShowsActions = true };
        content.DockActions(opensAbove);
        // The explanation of a Show in terminal that did nothing (#341) belongs to this opening only.
        var problem = tab.ShowTerminalProblem;
        content.RestartRequested += () =>
        {
            CloseStatusPeek(restoreFocus: true);
            OnRestart(target, new RoutedEventArgs());
        };
        content.UseResetRequested += () =>
        {
            CloseStatusPeek(restoreFocus: true);
            _ = UseResetFromPeekAsync(tab);
        };
        content.DetailsRequested += () =>
        {
            CloseStatusPeek(restoreFocus: false);
            OpenUsageDetail(tab, target, NavigationMethod.Tab);
        };
        content.ResourcesRequested += () =>
        {
            CloseStatusPeek(restoreFocus: false);
            OpenUsageDetail(tab, target, NavigationMethod.Tab, showResourceHistory: true);
        };
        var flyout = new Flyout
        {
            Content = content,
            Placement = opensAbove ? PlacementMode.TopEdgeAlignedLeft : PlacementMode.BottomEdgeAlignedLeft,
            // Keep the action row on the same side and the same left edge even if the status button gets narrower.
            PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.All
                & ~(PopupPositionerConstraintAdjustment.FlipX | PopupPositionerConstraintAdjustment.FlipY | PopupPositionerConstraintAdjustment.SlideY),
        };
        flyout.FlyoutPresenterClasses.Add("status-output");
        _statusPeek = flyout;
        _statusPeekTarget = target;
        content.AddHandler(KeyDownEvent, (_, key) => OnStatusPeekContentKeyDown(content, key), RoutingStrategies.Tunnel);
        content.AddHandler(KeyUpEvent, (_, key) =>
        {
            if (key.Key is Key.Enter or Key.Space) key.Handled = true;
        }, RoutingStrategies.Tunnel);
        flyout.Opened += (_, _) => content.FocusContent();
        flyout.Closed += (_, _) =>
        {
            if (problem is not null && tab.ShowTerminalProblem == problem) tab.ShowTerminalProblem = null;
            if (_statusPeek != flyout) return;
            _statusPeek = null;
            _statusPeekTarget = null;
        };
        flyout.ShowAt(target);
    }

    private (bool Above, double Height) StatusPeekSpace(Control target)
    {
        var top = target.TranslatePoint(default, this) ?? default;
        var bottom = target.TranslatePoint(new Point(0, target.Bounds.Height), this) ?? top;
        var above = top.Y;
        var below = ClientSize.Height - bottom.Y;
        if (Screens.ScreenFromVisual(target) is { } screen)
        {
            var screenTop = target.PointToScreen(default).Y;
            var screenBottom = target.PointToScreen(new Point(0, target.Bounds.Height)).Y;
            above = Math.Min(above, (screenTop - screen.WorkingArea.Y) / RenderScaling);
            below = Math.Min(below, (screen.WorkingArea.Bottom - screenBottom) / RenderScaling);
        }
        return (above > below, Math.Clamp(Math.Max(above, below), 100, Math.Max(100, ClientSize.Height - 48)));
    }

    /// <summary>
    /// Key handler attached to the status popup's content inside its <c>PopupRoot</c> top level: forwards window zoom keys (#403)
    /// to this window before handling Enter/Space and Escape.
    /// </summary>
    internal void OnStatusPeekContentKeyDown(StatusPeekView content, KeyEventArgs key)
    {
        if (TryHandleWindowKey(key)) return;
        if (key.Key is Key.Enter or Key.Space)
        {
            // Swallowed so it never reaches the status button again; the popup's own ↻ still answers it.
            key.Handled = true;
            if (key.Source is Button { Name: "RestartButton" }) content.RequestRestart();
            else if (key.Source is Button { Name: "UseResetButton" }) content.RequestUseReset();
            else if (key.Source is Button { Name: "DetailsButton" }) content.RequestDetails();
            else if (key.Source is Button { Name: "ResourcesButton" }) content.RequestResources();
            return;
        }
        if (key.Key != Key.Escape) return;
        key.Handled = true;
        CloseStatusPeek(restoreFocus: true);
    }

    /// <summary>"Använd reset" from the status popup (#293): the Accounts page's question, then exactly one redemption on yes.</summary>
    private async Task UseResetFromPeekAsync(TabViewModel tab)
    {
        try { await tab.UseResetAsync((name, n) => ConfirmSetupWindow.UseReset(name, n).ShowDialog<bool>(this)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* the status line and the banner already say what failed */ }
    }

    private void OnStatusPeekKeyDown(object? sender, KeyEventArgs e)
    {
        if (TryHandleWindowKey(e)) return;
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseStatusPeek(restoreFocus: true);
        if (sender is Control target) ToolTip.SetIsOpen(target, false);
    }

    private void CloseStatusPeek(bool restoreFocus)
    {
        var target = _statusPeekTarget;
        _statusPeek?.Hide();
        if (restoreFocus) target?.Focus(NavigationMethod.Tab);
    }

    private void OnStatusWindowVisibilityChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && !IsVisible
            || e.Property == WindowStateProperty && WindowState == WindowState.Minimized) StopStatusPeek();
    }

    private void StopStatusPeek()
    {
        CloseStatusPeek(restoreFocus: false);
        var target = _hoverOutputTarget;
        _hoverOutputTarget = null;
        if (target is not null) ToolTip.SetIsOpen(target, false);
    }
}
