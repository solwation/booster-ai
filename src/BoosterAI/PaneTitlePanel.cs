using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>The tab picker followed by as many whole issue numbers as fit, with one more button for overflow (#793).</summary>
public sealed class PaneTitlePanel : Panel
{
    public static readonly StyledProperty<IReadOnlyList<PaneIssue>?> IssuesProperty =
        AvaloniaProperty.Register<PaneTitlePanel, IReadOnlyList<PaneIssue>?>(nameof(Issues));

    public IReadOnlyList<PaneIssue>? Issues
    {
        get => GetValue(IssuesProperty);
        set => SetValue(IssuesProperty, value);
    }

    public event EventHandler<RoutedEventArgs>? IssuesRequested;
    internal Func<string, int, Task<string?>> ReadTime { get; set; } = IssueflowBrowser.RemainingAsync;
    private const double Gap = 6, MinName = 70;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IssuesProperty) return;
        // The first child is the tab picker, which must keep its selection and focus.
        while (Children.Count > 1) Children.RemoveAt(Children.Count - 1);
        if (Issues is not { Count: > 0 } issues) return;
        for (var i = 0; i < issues.Count; i++)
        {
            var item = issues[i];
            Add(item.Label + (i + 1 < issues.Count ? "," : ""), item.Description, item.Row);
        }
        Add("…", string.Join("\n", issues.Take(10).Select(i => i.Description)), null);
    }

    private void Add(string label, string description, TabIssueRow? row)
    {
        var button = new Button
        {
            Classes = { "tab-issue", "pane-issue" }, Content = label, VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true
        };
        AutomationProperties.SetName(button, description);
        AutomationProperties.SetHelpText(button, Loc.Get("issues.show"));
        button.Click += (_, e) => IssuesRequested?.Invoke(this, e);
        var tip = new TextBlock { MaxWidth = 380, TextWrapping = TextWrapping.Wrap };
        string Text(string? time) => (row?.Tip ?? description)
            + (row is { Repository.Length: > 0 } ? "\n" + (time is null ? Loc.Get("tabIssues.noTime") : "Issueflow · " + time) : "")
            + "\n" + Loc.Get("issues.show");
        tip.Text = Text(null);
        ToolTip.SetTip(button, new ToolTip { Content = tip });
        if (row is { Repository.Length: > 0 })
        {
            // Each opening reads the board again. A late reply cannot update another button or a newer opening.
            var request = 0;
            ToolTip.AddToolTipOpeningHandler(button, async (_, _) =>
            {
                var current = ++request;
                tip.Text = Text(null);
                var time = await ReadTime(row.Repository, row.Number);
                if (current == request) tip.Text = Text(time);
            });
        }
        Children.Add(button);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Children[0].Measure(availableSize);
        var size = Children[0].DesiredSize;
        double width = size.Width, height = size.Height;
        for (var i = 1; i < Children.Count; i++)
        {
            Children[i].Measure(new Size(double.PositiveInfinity, availableSize.Height));
            if (i == Children.Count - 1) break; // Overflow replaces at least one label.
            width += Children[i].DesiredSize.Width + (i == 1 ? Gap : 0);
            height = Math.Max(height, Children[i].DesiredSize.Height);
        }
        return new Size(Math.Min(availableSize.Width, width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var picker = Children[0];
        if (Children.Count == 1)
        {
            picker.Arrange(new Rect(finalSize));
            return finalSize;
        }

        // If the name is long, trim it enough to leave the first number and the overflow button.
        var last = Children.Count - 1;
        var more = Children[last].DesiredSize.Width;
        var first = Children[1].DesiredSize.Width + (last > 2 ? more : 0);
        var reserve = finalSize.Width >= MinName + Gap + first ? first : more;
        var name = Math.Min(picker.DesiredSize.Width, Math.Max(MinName, finalSize.Width - Gap - reserve));
        var x = name + Gap;
        picker.Arrange(new Rect(0, 0, Math.Min(name, finalSize.Width), finalSize.Height));
        var overflow = false;
        for (var i = 1; i <= last; i++)
        {
            var item = Children[i];
            var width = item.DesiredSize.Width;
            if (i < last && x + width + (i < last - 1 ? more : 0) > finalSize.Width) overflow = true;
            var show = i == last ? overflow && x + width <= finalSize.Width : !overflow;
            item.Focusable = item.IsHitTestVisible = show;
            item.Arrange(show ? new Rect(x, 0, width, finalSize.Height) : default);
            if (show) x += width;
        }
        return finalSize;
    }
}
