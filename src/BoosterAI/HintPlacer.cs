using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// Puts a shortcut hint in a header row beside the button it is about (#537), or else in the page's fixed place for hints: centred at the
/// top of the row (#560). The hint lies in a <see cref="Canvas"/> over the row, so it takes no room and moves nothing; it only shows in a
/// gap that nothing visible uses.
/// </summary>
internal static class HintPlacer
{
    /// <summary>The space kept on each side of the hint, and the farthest a hint may lie from its button's edge to count as beside it.</summary>
    internal const double Space = 16;

    /// <summary>The free stretches of a row of <paramref name="room"/> that <paramref name="taken"/> leaves, less <see cref="Space"/> beside each thing in it.</summary>
    private static IEnumerable<(double From, double To)> Gaps(double room, IEnumerable<(double From, double To)> taken)
    {
        var from = 0.0;
        var any = false;
        foreach (var (start, end) in taken.Where(t => t.To > t.From).OrderBy(t => t.From))
        {
            if (start > from) yield return (any ? from + Space : from, start - Space);
            from = Math.Max(from, end);
            any = true;
        }
        if (room > from) yield return (any ? from + Space : from, room);
    }

    /// <summary>
    /// The left edge for a hint of <paramref name="width"/> beside the target, against the side that faces it; null when no gap within
    /// <see cref="Space"/> of the target's edge has room. A gap farther away would tie the hint to whatever it lies beside instead (#560).
    /// </summary>
    internal static double? Left(double width, double room, (double From, double To) target, IEnumerable<(double From, double To)> taken)
    {
        double? best = null;
        var nearest = double.MaxValue;
        foreach (var (a, b) in Gaps(room, taken))
        {
            if (b - a < width) continue;
            var left = Math.Clamp(target.To <= a ? a : target.From >= b ? b - width : target.From, a, b - width);
            var distance = left >= target.To ? left - target.To : target.From >= left + width ? target.From - left - width : 0;
            if (distance <= Space + 0.5 && distance < nearest) (best, nearest) = (left, distance);
        }
        return best;
    }

    /// <summary>
    /// The page's fixed place for a hint of <paramref name="width"/> that has no room beside its button (#560): centred in the row when
    /// that is free, else centred in the widest free gap; null when no gap holds it.
    /// </summary>
    internal static double? Centred(double width, double room, IEnumerable<(double From, double To)> taken)
    {
        var mid = (room - width) / 2;
        (double From, double To)? widest = null;
        foreach (var (a, b) in Gaps(room, taken))
        {
            if (b - a < width) continue;
            if (mid >= a && mid + width <= b) return mid;
            if (widest is not { } w || b - a > w.To - w.From) widest = (a, b);
        }
        return widest is { } g ? Math.Round((g.From + g.To - width) / 2) : null;
    }

    /// <summary>
    /// Shows <paramref name="line"/> beside <paramref name="target"/>, else centred at the top of the row, else centred in the target's
    /// band. Without room it turns transparent but stays in the layout: a control that is not visible measures as nothing, so it would
    /// seem to fit and come and go with every layout pass. Returns whether it shows.
    /// </summary>
    internal static bool Place(Canvas layer, TextBlock line, Control target)
    {
        double? left = null;
        var top = 0.0;
        line.IsVisible = true;
        if (layer.Parent is Panel row && target.IsEffectivelyVisible && At(target, layer) is { } spot && layer.Bounds.Width > 0)
        {
            line.Measure(Size.Infinity);
            var size = line.DesiredSize;
            List<(double, double)> Taken(double from)
            {
                var taken = new List<(double, double)>();
                foreach (var child in row.Children)
                    if (!ReferenceEquals(child, layer)) Collect(child, layer, from, from + size.Height, taken);
                return taken;
            }
            top = Math.Round(spot.Center.Y - size.Height / 2);
            var band = Taken(top);
            left = Left(size.Width, layer.Bounds.Width, (spot.X, spot.Right), band);
            if (left is null)
            {
                (top, left) = Centred(size.Width, layer.Bounds.Width, Taken(0)) is { } x ? (0, x)
                    : (top, Centred(size.Width, layer.Bounds.Width, band));
            }
            if (left is { } at)
            {
                if (Math.Abs(Canvas.GetLeft(line) - at) is not < 0.5) Canvas.SetLeft(line, at);
                if (Math.Abs(Canvas.GetTop(line) - top) is not < 0.5) Canvas.SetTop(line, top);
            }
        }
        line.Opacity = left is null ? 0 : 1;
        return left is not null;
    }

    private static Rect? At(Visual visual, Visual layer) =>
        visual.TranslatePoint(default, layer) is { } p ? new Rect(p, visual.Bounds.Size) : null;

    /// <summary>The widths that visible things take in the hint's band: a text by its letters, a button or a framed box as a whole.</summary>
    private static void Collect(Visual visual, Visual layer, double top, double bottom, List<(double, double)> taken)
    {
        if (!visual.IsVisible || At(visual, layer) is not { } at) return;
        if (visual is TextBlock text)
        {
            if (string.IsNullOrEmpty(text.Text)) return;
            at = at.WithWidth(Math.Min(at.Width, text.TextLayout.WidthIncludingTrailingWhitespace));
        }
        else if (visual is Panel or ContentPresenter or ItemsControl or ItemsPresenter && visual is not SelectingItemsControl)
        {
            foreach (var child in visual.GetVisualChildren()) Collect(child, layer, top, bottom, taken);
            return;
        }
        if (at.Bottom > top && at.Top < bottom) taken.Add((at.X, at.Right));
    }
}
