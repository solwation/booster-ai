using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// A closed, focused ComboBox picks the next or previous item on the mouse wheel. Scrolling a page back up over a choice just
/// picked silently changed it (#347: Sammanfatta became Rensa vid inaktivitet; #348: the same for the Agent, Model and start
/// command of a project row and in the setup wizard). Every BoosterAI window installs this one handler: the wheel scrolls the
/// surrounding list or page instead, while an open drop-down still scrolls its own list.
/// </summary>
internal static class ComboBoxWheel
{
    /// <summary>Makes the wheel over a closed ComboBox inside <paramref name="root"/> scroll its surroundings.</summary>
    public static void Install(Interactive root) => root.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);

    private static void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Source is not Visual source || source.FindAncestorOfType<ComboBox>(includeSelf: true) is not { IsDropDownOpen: false } combo) return;
        e.Handled = true;
        // The nearest ancestor that has something to scroll; a list that fits hands the wheel to the page around it.
        foreach (var page in combo.GetVisualAncestors().OfType<ScrollViewer>())
        {
            var max = Math.Max(0, page.Extent.Height - page.Viewport.Height);
            if (max <= 0) continue;
            page.Offset = page.Offset.WithY(Math.Clamp(page.Offset.Y - e.Delta.Y * 50, 0, max));
            return;
        }
    }
}
