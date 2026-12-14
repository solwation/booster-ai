using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace BoosterAI;

/// <summary>
/// The tab list with the model gauges under it (#431): the first child is the list, the second the gauge row. The row gets its
/// height only when <see cref="ModelGauges.Fits"/> says the list keeps enough room; otherwise it is laid out below the panel's edge
/// and clipped, so a short window never squeezes the tabs. The rule looks at the list's full height and the room of both together,
/// not at whether the row shows now, so resizing never makes it flicker. The third child, the shortcut hint (#533), lies right under the
/// list's last row when the space left there holds it; it never takes room from the list or the gauges.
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
    private Control? Hint => Children.Count > 2 ? Children[2] : null;

    /// <summary>The space above the shortcut hint (#533); below it the gauges keep their own <see cref="Gap"/>.</summary>
    public const double HintGap = 6;

    /// <summary>Whether the last layout had free space for the shortcut hint.</summary>
    public bool HintShown { get; private set; }
    /// <summary>The free space for the hint came or went; raised during layout.</summary>
    internal event Action? HintShownChanged;
    private double _listNeeds;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = availableSize.Width;
        Gauges?.Measure(new Size(width, double.PositiveInfinity));
        var row = Gauges is { IsVisible: true } g ? g.DesiredSize.Height + Gap : 0;
        if (List is not { } list) return new Size(0, row);
        // The list's full height (a ScrollViewer measured without a limit asks for its whole content).
        list.Measure(new Size(width, double.PositiveInfinity));
        var needs = _listNeeds = list.DesiredSize.Height;
        Hint?.Measure(new Size(width, double.PositiveInfinity));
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
            gauges.IsEnabled = shown;
        }
        Gauges?.Arrange(new Rect(0, shown ? listHeight + Gap : finalSize.Height + 1, finalSize.Width, Math.Max(0, row - Gap)));
        if (Hint is { } hint)
        {
            var fits = hint.IsVisible && _listNeeds + HintGap + hint.DesiredSize.Height <= listHeight;
            var changed = fits != HintShown;
            HintShown = fits;
            if (changed) HintShownChanged?.Invoke();
            var view = HintShown ? AccessibilityView.Content : AccessibilityView.Raw;
            if (AutomationProperties.GetAccessibilityView(hint) != view) AutomationProperties.SetAccessibilityView(hint, view);
            hint.Arrange(new Rect(0, HintShown ? _listNeeds + HintGap : finalSize.Height + 1, finalSize.Width, hint.DesiredSize.Height));
        }
        return finalSize;
    }
}

/// <summary>
/// The model gauge boxes' panel (#439): as many equal columns as fit at <see cref="MinItemWidth"/>, each box as wide as its share of
/// the width up to <see cref="MaxItemWidth"/>, so a few boxes sit on one line and use it evenly; more boxes wrap to further lines,
/// each line as tall as its tallest box. Boxes keep their order, left to right.
/// </summary>
public sealed class GaugeBoxPanel : Panel
{
    public const double MinItemWidth = 250;
    public const double MaxItemWidth = 380;
    public const double Gap = 12;

    /// <summary>The columns and each box's width for <paramref name="count"/> boxes in <paramref name="width"/>.</summary>
    public static (int Columns, double ItemWidth) Grid(int count, double width)
    {
        if (count == 0) return (0, 0);
        if (double.IsInfinity(width) || double.IsNaN(width)) return (count, MaxItemWidth);
        var columns = Math.Clamp((int)Math.Floor((width + Gap) / (MinItemWidth + Gap)), 1, count);
        return (columns, Math.Max(0, Math.Min(MaxItemWidth, (width - Gap * (columns - 1)) / columns)));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var children = Children.Where(c => c.IsVisible).ToList();
        var (columns, itemWidth) = Grid(children.Count, availableSize.Width);
        double height = 0, lineHeight = 0;
        for (var i = 0; i < children.Count; i++)
        {
            children[i].Measure(new Size(itemWidth, double.PositiveInfinity));
            lineHeight = Math.Max(lineHeight, children[i].DesiredSize.Height);
            if ((i + 1) % columns == 0 || i == children.Count - 1) { height += lineHeight + (height > 0 ? Gap : 0); lineHeight = 0; }
        }
        var width = columns == 0 ? 0 : columns * itemWidth + Gap * (columns - 1);
        return new Size(double.IsInfinity(availableSize.Width) ? width : Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var children = Children.Where(c => c.IsVisible).ToList();
        var (columns, itemWidth) = Grid(children.Count, finalSize.Width);
        double y = 0;
        for (var start = 0; start < children.Count; start += columns)
        {
            var line = children.Skip(start).Take(columns).ToList();
            var lineHeight = line.Max(c => c.DesiredSize.Height);
            for (var j = 0; j < line.Count; j++)
                line[j].Arrange(new Rect(j * (itemWidth + Gap), y, itemWidth, lineHeight));
            y += lineHeight + Gap;
        }
        return finalSize;
    }
}
