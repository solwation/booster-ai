using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>The boost (#525): the question's floating card (#527), the row's icon and the row's menu entry.</summary>
public partial class MainWindow
{
    private IInputElement? _boostReturn;

    /// <summary>The card never takes the focus by itself, but a click on it does; when it goes, the keyboard returns to where it was.</summary>
    private void SetUpBoostCard()
    {
        bool InCard(object? element) => element is Visual visual && (visual == BoostCard || BoostCard.IsVisualAncestorOf(visual));
        BoostCard.AddHandler(PointerPressedEvent, (_, _) =>
        {
            if (FocusManager?.GetFocusedElement() is { } focused && !InCard(focused)) _boostReturn = focused;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        void Closing()
        {
            var (back, held) = (_boostReturn, InCard(FocusManager?.GetFocusedElement()));
            _boostReturn = null;
            if (!held) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_vm.SystemUpdate.IsWindowOpen) return;
                if (back is Visual { IsEffectivelyVisible: true } visual && GetTopLevel(visual) == this) back.Focus();
                else if (_terminalOpen) TerminalPage.FocusTerminal();
            });
        }
        _vm.BoostOfferClosing += Closing;
        Closed += (_, _) => _vm.BoostOfferClosing -= Closing;
    }

    private void OnStopBoost(object? sender, RoutedEventArgs e) => ((sender as Control)?.DataContext as TabViewModel)?.StopBoost();
    private void OnToggleBoost(object? sender, RoutedEventArgs e) => ((sender as Control)?.DataContext as TabViewModel)?.ToggleBoost();
}
