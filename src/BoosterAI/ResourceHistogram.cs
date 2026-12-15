using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// One bar per time interval with a measured peak; an empty interval leaves a gap. The pointer or the keyboard (#479) marks a bar
/// and a box shows its interval and peak with the unit, or that nothing was measured there.
/// </summary>
public sealed class ResourceHistogram : IndexedHoverChart
{
    public static readonly StyledProperty<ResourceHistogramData?> DataProperty =
        AvaloniaProperty.Register<ResourceHistogram, ResourceHistogramData?>(nameof(Data));

    public ResourceHistogramData? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }

    static ResourceHistogram() => AffectsRender<ResourceHistogram>(DataProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataProperty) RefreshHover();
    }

    protected override int PointCount => Data?.Peaks.Count ?? 0;

    protected override int? IndexAt(Point position)
    {
        if (Data is not { } data || Bounds.Width < 100 || Bounds.Height < 40) return null;
        var plot = Plot(Text(Loc.Number(data.Scale, "0.#") + " " + data.Unit, Brushes.Transparent));
        if (position.Y < plot.Top || position.Y > plot.Bottom || position.X < plot.Left || position.X > plot.Right) return null;
        if (data.Peaks.Count == 0) return null;
        return Math.Max(0, (int)Math.Ceiling((position.X - plot.Left) / plot.Width * data.Peaks.Count) - 1);
    }

    protected override DateTimeOffset? TimeAt(int index, Point? pointer)
    {
        if (Data is not { } data || data.End <= data.Start) return null;
        var plot = Plot(Text(Loc.Number(data.Scale, "0.#") + " " + data.Unit, Brushes.Transparent));
        return new DateTimeOffset(data.Start) + (data.End - data.Start) *
            ((index + ChartHover.BucketFraction(pointer, plot, index, data.Peaks.Count)) / data.Peaks.Count);
    }

    internal int? LinkedBucket
    {
        get
        {
            if (LinkedTime is not { } at || Data is not { Peaks.Count: > 0 } data) return null;
            var start = new DateTimeOffset(data.Start);
            var end = new DateTimeOffset(data.End);
            if (at < start || at > end || start >= end) return null;
            // Peaks are aggregated into intervals closed on the right, matching the samples used to build the chart.
            var index = Math.Max(0, (int)(((at - start).Ticks * (decimal)data.Peaks.Count - 1) / (end - start).Ticks));
            return data.Peaks[index].HasValue ? index : null;
        }
    }

    protected override string Readout(int index) => Data is { } data
        ? ChartHover.Readout(Interval(data, index), Rows(data, index).Select(r => (r.Label, r.Value))) : "";

    private static IReadOnlyList<HoverRow> Rows(ResourceHistogramData data, int index)
    {
        var rows = new List<HoverRow> { new(Loc.Get("chart.value.peak"), Value(data, index), ThemeBrushes.Get(data.BrushKey)) };
        var boost = BoostText(data, index);
        if (boost.Length > 0) rows.Add(new(Loc.Get("resource.boost.label"), boost, ThemeBrushes.Get("BoostBrush")));
        return rows;
    }

    /// <summary>Exact overlap with the interval, never a claim that its peak happened during boost.</summary>
    internal static string BoostText(ResourceHistogramData data, int index)
    {
        var span = data.End - data.Start;
        return BoostPeriod.Describe(data.BoostPeriods, data.Start + span * index / data.Peaks.Count,
            data.Start + span * (index + 1) / data.Peaks.Count, showOngoing: index == data.Peaks.Count - 1);
    }

    /// <summary>The interval bar <paramref name="index"/> covers.</summary>
    public static string Interval(ResourceHistogramData data, int index)
    {
        var span = data.End - data.Start;
        return ChartHover.Interval(data.Start + span * index / data.Peaks.Count, data.Start + span * (index + 1) / data.Peaks.Count);
    }

    /// <summary>A bar's peak with its unit, or no reading for a gap: an empty interval is never 0.</summary>
    public static string Value(ResourceHistogramData data, int index) =>
        data.Peaks[index] is { } peak ? ChartHover.Measure(peak, data.Unit) : ChartHover.NoReading;

    private FormattedText Text(string text, IBrush brush) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
        new Typeface(GetValue(Avalonia.Controls.Documents.TextElement.FontFamilyProperty)), 11, brush);

    private Rect Plot(FormattedText top)
    {
        var left = Math.Max(60, top.Width + 10);
        return new Rect(left, 8, Math.Max(1, Bounds.Width - left - 4), Bounds.Height - 29);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Data is not { } data || Bounds.Width < 100 || Bounds.Height < 40) return;
        var muted = ThemeBrushes.Get("MutedBrush");
        var grid = new Pen(ThemeBrushes.Get("BorderBrush"), 1);
        var bar = ThemeBrushes.Get(data.BrushKey);
        FormattedText Text(string text) => this.Text(text, muted);
        var top = Text(Loc.Number(data.Scale, "0.#") + " " + data.Unit);
        var plot = Plot(top);
        BoostTimeline.Draw(context, plot, data.Start, data.End, data.BoostPeriods);
        for (var i = 0; i <= 2; i++)
        {
            var y = plot.Top + plot.Height * i / 2;
            context.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = i == 0 ? top : Text(Loc.Number(data.Scale * (2 - i) / 2, "0.#"));
            context.DrawText(label, new Point(plot.Left - label.Width - 6, y - label.Height / 2));
        }

        var width = plot.Width / data.Peaks.Count;
        for (var i = 0; i < data.Peaks.Count; i++)
        {
            if (data.Peaks[i] is not { } peak) continue;
            // A measured zero leaves a baseline mark, while a missing interval has no mark.
            var height = Math.Max(2, plot.Height * peak / data.Scale);
            context.FillRectangle(bar, new Rect(plot.Left + width * i, plot.Bottom - height, width * 0.9, height));
        }
        // The marked bar: a guide through its interval and an outline in the text colour, also round a gap's empty interval.
        if ((HoverIndex ?? LinkedBucket) is { } hover)
        {
            var x = plot.Left + width * hover;
            var height = data.Peaks[hover] is { } peak ? Math.Max(2, plot.Height * peak / data.Scale) : 0;
            context.DrawLine(new Pen(muted, 1, new DashStyle([2, 3], 0)), new Point(x + width * 0.45, plot.Top), new Point(x + width * 0.45, plot.Bottom - height));
            context.DrawRectangle(null, new Pen(ThemeBrushes.Get("TextBrush"), 1.5), new Rect(x - 0.75, plot.Bottom - height - 0.75, width * 0.9 + 1.5, height + 1.5));
        }

        var span = data.End - data.Start;
        var format = span.TotalMinutes <= 1 ? "HH:mm:ss" : "HH:mm";
        for (var i = 0; i <= 2; i++)
        {
            var time = data.Start + span * (i / 2.0);
            var label = Text(time.ToLocalTime().ToString(format, CultureInfo.InvariantCulture));
            var x = i == 0 ? plot.Left : i == 2 ? plot.Right - label.Width : plot.Center.X - label.Width / 2;
            if (i != 1 || plot.Width >= label.Width * 4)
                context.DrawText(label, new Point(x, plot.Bottom + 4));
        }
        if (!data.HasReadings)
        {
            var empty = Text(Loc.Get("resource.history.empty"));
            context.DrawText(empty, new Point(Math.Max(plot.Left, plot.Center.X - empty.Width / 2), plot.Center.Y - empty.Height / 2));
        }
        if (HoverIndex is { } shown)
        {
            var box = new HoverBox(this, Interval(data, shown), Rows(data, shown), fontSize: 11);
            box.Draw(context, ChartHover.PlaceBox(box.Size, plot.Left + width * (shown + 0.45), new Rect(0, plot.Top, Bounds.Width, plot.Height + 4), width / 2 + 4));
        }
    }
}
