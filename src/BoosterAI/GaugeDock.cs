using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace BoosterAI;

/// <summary>
/// The tab list with the model gauges under it (#431): the first child is the list, the second the gauge row. The row gets its
/// height only when <see cref="ModelGauges.Fits"/> says the list keeps enough room; otherwise it is laid out below the panel's edge
/// and clipped, so a short window never squeezes the tabs. The rule looks at the list's full height and the room of both together,
/// not at whether the row shows now, so resizing never makes it flicker.
/// </summary>
public sealed class GaugeDock : Panel
{
    /// <summary>The space between the list and the gauge row.</summary>
    public const double Gap = 12;

    /// <summary>Whether the last layout gave the gauge row its room (tests, screenshots).</summary>
    public bool GaugesShown { get; private set; }

    public GaugeDock() => ClipToBounds = true;

    private Control? List => Children.Count > 0 ? Children[0] : null;
    private Control? Gauges => Children.Count > 1 ? Children[1] : null;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = availableSize.Width;
        Gauges?.Measure(new Size(width, double.PositiveInfinity));
        var row = Gauges is { IsVisible: true } g ? g.DesiredSize.Height + Gap : 0;
        if (List is not { } list) return new Size(0, row);
        // The list's full height (a ScrollViewer measured without a limit asks for its whole content).
        list.Measure(new Size(width, double.PositiveInfinity));
        var needs = list.DesiredSize.Height;
        GaugesShown = !double.IsInfinity(availableSize.Height) ? ModelGauges.Fits(availableSize.Height, needs, row) : row > 0;
        var listRoom = double.IsInfinity(availableSize.Height) ? double.PositiveInfinity : Math.Max(0, availableSize.Height - (GaugesShown ? row : 0));
        list.Measure(new Size(width, listRoom));
        return new Size(list.DesiredSize.Width, list.DesiredSize.Height + (GaugesShown ? row : 0));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var row = Gauges is { IsVisible: true } g ? g.DesiredSize.Height + Gap : 0;
        var shown = GaugesShown && row > 0;
        var listHeight = Math.Max(0, finalSize.Height - (shown ? row : 0));
        List?.Arrange(new Rect(0, 0, finalSize.Width, listHeight));
        // A row that does not fit lies below the edge, clipped away, without taking the list's room. It also leaves the
        // accessibility tree and hit testing, so a screen reader never announces gauges nobody can see.
        if (Gauges is { } gauges)
        {
            var view = shown ? AccessibilityView.Content : AccessibilityView.Raw;
            if (AutomationProperties.GetAccessibilityView(gauges) != view) AutomationProperties.SetAccessibilityView(gauges, view);
            gauges.IsHitTestVisible = shown;
        }
        Gauges?.Arrange(new Rect(0, shown ? listHeight + Gap : finalSize.Height + 1, finalSize.Width, Math.Max(0, row - Gap)));
        return finalSize;
    }
}
