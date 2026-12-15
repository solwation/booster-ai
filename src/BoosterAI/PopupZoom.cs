using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// Popups follow the window zoom (#588). A popup (a ContextMenu, MenuFlyout or Flyout, a ToolTip such as the status popup, a
/// ComboBox list) opens in its own <see cref="PopupRoot"/>, a top level outside the <see cref="ZoomableWindow"/>'s scaled content.
/// Every popup root that opens from a zoomable window, directly or through a parent popup (a submenu), gets that window's
/// <see cref="ZoomableWindow.ZoomScale"/> as its <see cref="PopupRoot.Transform"/> (an <see cref="OverlayPopupHost"/> where the
/// platform has no popup windows, as headless), which the theme's popup host template applies
/// with a LayoutTransformControl around the content: text, icons, padding and row height grow together, and the root's own size
/// is the scaled one, so the platform places it at its anchor and keeps it within the screen as at 100 %. The scale is set when the
/// root's template is applied, in its first layout before it is shown, and follows zoom changes while it is open. The zoom keys
/// pressed in any such popup reach the window too.
/// A popup with <see cref="Popup.InheritsTransform"/> (the Fluent ComboBox list) already takes its anchor's scale, which includes
/// the window's zoom, and is left to Avalonia.
/// </summary>
internal static class PopupZoom
{
    private static bool _installed;

    /// <summary>Registers the class handlers once; <see cref="ZoomableWindow"/>'s type initializer calls it.</summary>
    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<PopupRoot>((host, _) => Attach(host));
        // Where the platform has no popup windows (the headless tests and --screenshot) popups open in the window's overlay layer instead.
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<OverlayPopupHost>((host, _) => Attach(host));
    }

    /// <summary>The zoomable window <paramref name="target"/> is in, through any popups (a submenu's item lies in its menu's popup root).</summary>
    internal static ZoomableWindow? OwnerWindow(Visual? target)
    {
        var level = target is null ? null : TopLevel.GetTopLevel(target);
        while (level is PopupRoot parent) level = parent.ParentTopLevel;
        return level as ZoomableWindow;
    }

    private static void Attach(IPopupHost host)
    {
        if (((Control)host).Parent is not Popup { InheritsTransform: false } popup) return;
        var target = popup.PlacementTarget ?? popup.FindLogicalAncestorOfType<Control>();
        if ((OwnerWindow(target) ?? OwnerWindow((host as PopupRoot)?.ParentTopLevel)) is not { } window) return;
        void OnZoom(object? sender, EventArgs e) => Scale(host, popup, window.ZoomScale);
        void OnClosed(object? sender, EventArgs e)
        {
            window.ZoomScaleChanged -= OnZoom;
            popup.Closed -= OnClosed;
        }
        Scale(host, popup, window.ZoomScale);
        window.ZoomScaleChanged += OnZoom;
        popup.Closed += OnClosed;
        // A key pressed in the popup is routed to the popup, not to the window: forward Ctrl+Plus/Minus/0 (and F11 in the main window)
        // from every popup, as ZoomableWindow.ForwardZoomKeys does for single popup contents (#403). The host lives as long as this opening.
        ((Control)host).AddHandler(InputElement.KeyDownEvent, (_, e) => window.TryHandleWindowKey(e), RoutingStrategies.Tunnel);
    }

    /// <summary>Scales <paramref name="host"/> and its size limits, as Avalonia does for a popup that inherits its anchor's transform.</summary>
    internal static void Scale(IPopupHost host, Popup popup, double scale)
    {
        if (!(scale > 0)) scale = 1;
        var current = host.Transform is ScaleTransform t ? t.ScaleX : host.Transform is null ? 1 : double.NaN;
        if (current != scale) host.Transform = scale == 1 ? null : new ScaleTransform(scale, scale);
        host.Width = popup.Width * scale;
        host.MinWidth = popup.MinWidth * scale;
        host.MaxWidth = popup.MaxWidth * scale;
        host.Height = popup.Height * scale;
        host.MinHeight = popup.MinHeight * scale;
        host.MaxHeight = popup.MaxHeight * scale;
    }
}
