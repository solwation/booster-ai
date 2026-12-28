using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace BoosterAI;

/// <summary>
/// A pane's title (#790): the tab switcher, then the issue it works on in the room the name leaves. With less than
/// <see cref="MinIssueWidth"/> left the issue gives way, so the name and the header's buttons keep their places; the count's tooltip still names it.
/// </summary>
public sealed class PaneTitlePanel : Panel
{
    public const double MinIssueWidth = 130;
    private const double Gap = 8;

    internal static double IssueRoom(double width, double name) => width - name - Gap is var room && room >= MinIssueWidth ? room : 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        var (name, issue) = (Children[0], Children[1]);
        name.Measure(availableSize);
        var room = issue.IsVisible ? IssueRoom(availableSize.Width, name.DesiredSize.Width) : 0;
        issue.Measure(new Size(room, availableSize.Height));
        return new Size(Math.Min(availableSize.Width, name.DesiredSize.Width + (room > 0 ? Gap + issue.DesiredSize.Width : 0)),
            Math.Max(name.DesiredSize.Height, room > 0 ? issue.DesiredSize.Height : 0));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (name, issue) = (Children[0], Children[1]);
        var room = issue.IsVisible ? IssueRoom(finalSize.Width, name.DesiredSize.Width) : 0;
        name.Arrange(new Rect(0, 0, room > 0 ? name.DesiredSize.Width : finalSize.Width, finalSize.Height));
        issue.Arrange(new Rect(room > 0 ? name.DesiredSize.Width + Gap : 0, 0, Math.Min(room, issue.DesiredSize.Width), finalSize.Height));
        // Without room it is out of the keyboard's way too.
        if (issue is InputElement input) input.Focusable = room > 0;
        return finalSize;
    }
}
