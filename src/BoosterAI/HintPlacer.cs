using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// Puts a shortcut hint in a header row as near as possible to the button it is about (#537). The hint lies in a <see cref="Canvas"/> over
/// the row, so it takes no room and moves nothing; it only shows in a gap that nothing visible uses.
/// </summary>
internal static class HintPlacer
{
    /// <summary>The space kept on each side of the hint.</summary>
    internal const double Space = 16;

    /// <summary>The left edge for a hint of <paramref name="width"/> in the gap nearest to the target, against the side that faces it; null without room.</summary>
    internal static double? Left(double width, double room, (double From, double To) target, IEnumerable<(double From, double To)> taken)
    {
        double? best = null;
        var nearest = double.MaxValue;
        var from = 0.0;
        void Gap(double start, double end, bool first, bool last)
        {
            var (a, b) = (first ? start : start + Space, last ? end : end - Space);
            if (b - a < width) return;
            var left = Math.Clamp(target.To <= a ? a : target.From >= b ? b - width : target.From, a, b - width);
            var distance = left >= target.To ? left - target.To : target.From >= left + width ? target.From - left - width : 0;
            if (distance < nearest) (best, nearest) = (left, distance);
        }
        var any = false;
        foreach (var (start, end) in taken.Where(t => t.To > t.From).OrderBy(t => t.From))
        {
            if (start > from) Gap(from, start, !any, false);
            from = Math.Max(from, end);
            any = true;
        }
        if (room > from) Gap(from, room, !any, true);
        return best;
    }

    /// <summary>
    /// Shows <paramref name="line"/> beside <paramref name="target"/>. Without room it turns transparent but stays in the layout: a control
    /// that is not visible measures as nothing, so it would seem to fit and come and go with every layout pass. Returns whether it shows.
    /// </summary>
    internal static bool Place(Canvas layer, TextBlock line, Control target)
    {
        double? left = null;
        line.IsVisible = true;
        if (layer.Parent is Panel row && target.IsEffectivelyVisible && At(target, layer) is { } spot && layer.Bounds.Width > 0)
        {
            line.Measure(Size.Infinity);
            var size = line.DesiredSize;
            var top = Math.Round(spot.Center.Y - size.Height / 2);
            var taken = new List<(double, double)>();
            foreach (var child in row.Children)
                if (!ReferenceEquals(child, layer)) Collect(child, layer, top, top + size.Height, taken);
            left = Left(size.Width, layer.Bounds.Width, (spot.X, spot.Right), taken);
            if (left is { } x)
            {
                if (Math.Abs(Canvas.GetLeft(line) - x) is not < 0.5) Canvas.SetLeft(line, x);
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
