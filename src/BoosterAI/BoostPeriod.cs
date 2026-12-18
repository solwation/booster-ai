using Avalonia;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>A confirmed boost interval, independent of resource readings. A null end means still active.</summary>
public sealed record BoostPeriod(DateTime Start, DateTime? End)
{
    public bool Contains(DateTime at) => at >= Start && (End is null || at < End);

    internal static IReadOnlyList<BoostPeriod> Clip(IEnumerable<BoostPeriod> periods, DateTime start, DateTime end, bool clipEnd = true) =>
        [.. periods.Where(p => p.Start < end && (p.End ?? end) > start && (p.End ?? end) > p.Start)
            .Select(p => new BoostPeriod(p.Start < start ? start : p.Start, p.End is { } stop ? (clipEnd && stop > end ? end : stop) : null))];

    internal static string Describe(IEnumerable<BoostPeriod> periods, DateTime start, DateTime end, bool showOngoing = false) =>
        string.Join(", ", Clip(periods, start, end).Select(p => ChartHover.Clock(p.Start) + "–" +
            (p.End is { } stop ? ChartHover.Clock(stop) : showOngoing ? Loc.Get("resource.boost.ongoing") : ChartHover.Clock(end))));
}

/// <summary>The same actual-time bands for the short live lines and the aggregated history.</summary>
internal static class BoostTimeline
{
    internal static double X(DateTime at, DateTime start, DateTime end, Rect plot) =>
        plot.Left + Math.Clamp((at - start).TotalSeconds / (end - start).TotalSeconds, 0, 1) * plot.Width;

    internal static void Draw(DrawingContext context, Rect plot, DateTime start, DateTime end, IReadOnlyList<BoostPeriod> periods)
    {
        if (end <= start) return;
        var brush = ThemeBrushes.Get("BoostBrush");
        var pen = new Pen(brush, 1.25, new DashStyle([3, 3], 0));
        foreach (var period in BoostPeriod.Clip(periods, start, end))
        {
            var left = X(period.Start, start, end, plot);
            var right = X(period.End ?? end, start, end, plot);
            using (context.PushOpacity(0.12)) context.FillRectangle(brush, new Rect(left, plot.Top, right - left, plot.Height));
            context.DrawLine(pen, new(left, plot.Top + 1), new(right, plot.Top + 1));
            context.DrawLine(pen, new(left, plot.Top), new(left, plot.Bottom));
            context.DrawLine(pen, new(right, plot.Top), new(right, plot.Bottom));
        }
    }
}
