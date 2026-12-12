using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// #507: one click on a button is enough, in every window. Avalonia drops a click in three situations that the user sees as
/// "the first click did not count"; class handlers cover them for all buttons, so no view needs its own workaround:
/// <list type="bullet">
/// <item>Focus moves between press and release (a queued <c>FocusTerminal</c>, a question that takes the keyboard): the button
/// forgets its press. The release then clicks it all the same, as long as it still holds the pointer.</item>
/// <item>A menu, dropdown or popup is open elsewhere: the press only closes it. A press on a button now also reaches the button.
/// The popup's own opener keeps the old behaviour, so a second click on it closes the popup instead of opening it again, and so
/// does everything that is not a button (a terminal or a row must not react to the click that closes a menu).</item>
/// <item>The layout moves the button while the pointer stands still (#434, #447): the release lands outside it.</item>
/// </list>
/// Releasing off the button on purpose still cancels the click.
/// </summary>
internal static class FirstClick
{
    /// <summary>How far the pointer may move (DIPs) for a release off a button to count as the button having moved.</summary>
    internal const double StillPointer = 4;

    private sealed record Press(Button Button, TopLevel Root, Point At)
    {
        /// <summary>Focus left the button while the mouse button was down, so the button itself no longer counts the release.</summary>
        public bool Forgotten { get; set; }
        /// <summary>The release has begun: focus that moves from here on is the click's own doing (it opened a popup, for example).</summary>
        public bool Releasing { get; set; }
    }

    // UI thread only, as all input.
    private static Press? _press;
    private static readonly List<Popup> Open = [];
    private static bool _installed;

    /// <summary>Called once by the App, after which every button of the process is covered.</summary>
    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        // Registered after Avalonia's own class handlers, so each of these runs after the button's.
        InputElement.PointerPressedEvent.AddClassHandler<Button>(OnPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        InputElement.PointerReleasedEvent.AddClassHandler<Button>((button, _) => { if (_press?.Button == button) _press.Releasing = true; }, RoutingStrategies.Tunnel, handledEventsToo: true);
        InputElement.PointerReleasedEvent.AddClassHandler<Button>(OnReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        InputElement.PointerCaptureLostEvent.AddClassHandler<Button>((button, _) => { if (_press?.Button == button) _press = null; }, handledEventsToo: true);
        InputElement.LostFocusEvent.AddClassHandler<Button>(OnLostFocus, handledEventsToo: true);
        Popup.IsOpenProperty.Changed.AddClassHandler<Popup>(OnPopupChanged);
        InputElement.PointerPressedEvent.AddClassHandler<LightDismissOverlayLayer>(OnDismissing, RoutingStrategies.Tunnel);
    }

    private static void OnPressed(Button button, PointerPressedEventArgs e)
    {
        // A button inside a button: the inner one took the press.
        if (!button.IsPressed || button is RepeatButton || button.ClickMode != ClickMode.Release) return;
        if (!e.GetCurrentPoint(button).Properties.IsLeftButtonPressed || TopLevel.GetTopLevel(button) is not { } root) return;
        _press = new Press(button, root, e.GetPosition(root));
    }

    private static bool CanStillClick(Button button) =>
        button.IsEffectivelyEnabled && button.IsEffectivelyVisible && button.IsAttachedToVisualTree()
        && TopLevel.GetTopLevel(button) is not Window { IsActive: false };

    private static void OnLostFocus(Button button, RoutedEventArgs e)
    {
        if (_press is { Releasing: false } press && press.Button == button && e.Source == button) press.Forgotten = true;
    }

    private static void OnReleased(Button button, PointerReleasedEventArgs e)
    {
        if (_press is not { } press || press.Button != button || e.InitialPressMouseButton != MouseButton.Left) return;
        _press = null;
        var over = button.GetVisualsAt(e.GetPosition(button)).Any(v => v == button || button.IsVisualAncestorOf(v));
        if (over && !press.Forgotten) return; // the button has clicked
        var moved = e.GetPosition(press.Root) - press.At;
        var still = Math.Abs(moved.X) <= StillPointer && Math.Abs(moved.Y) <= StillPointer;
        if (!over && !still || !CanStillClick(button)) return;
        e.Handled = true; // as the button does for its own click: a row behind it must not react too
        // The peers are the public way to the button's own click: command, flyout, toggle and Click event alike.
        switch (ControlAutomationPeer.CreatePeerForElement(button))
        {
            case IToggleProvider toggle: toggle.Toggle(); break;
            case IInvokeProvider invoke: invoke.Invoke(); break;
        }
    }

    private static void OnPopupChanged(Popup popup, AvaloniaPropertyChangedEventArgs e)
    {
        Open.Remove(popup);
        if (popup.IsOpen) Open.Add(popup);
    }

    /// <summary>A press beside an open popup, before the popup closes itself: decides whether the press goes on to what lies under it.</summary>
    private static void OnDismissing(LightDismissOverlayLayer layer, PointerPressedEventArgs e)
    {
        var popups = Open.Where(p => p.IsLightDismissEnabled).ToList();
        foreach (var popup in popups) popup.OverlayDismissEventPassThrough = false;
        if (popups.Count == 0 || TopLevel.GetTopLevel(layer) is not { } root) return;
        if (!e.GetCurrentPoint(layer).Properties.IsLeftButtonPressed) return;
        if (root.InputHitTest(e.GetPosition(root), v => v != layer) is not Visual hit) return;
        var target = hit.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(c => c is Button or ComboBox or TabItem);
        if (target is null || popups.Any(p => IsOpener(p, target))) return;
        // Passing the press on marks it handled, which would keep popups that were opened later from closing: the last one passes it on.
        popups[^1].OverlayDismissEventPassThrough = true;
    }

    private static bool IsOpener(Popup popup, Control target) =>
        popup.TemplatedParent == target
        || (popup.PlacementTarget ?? popup.Parent) is Visual opener && (opener == target || opener.IsVisualAncestorOf(target) && opener is Button or ComboBox || target.IsVisualAncestorOf(opener));
}
