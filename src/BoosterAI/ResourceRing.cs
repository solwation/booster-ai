using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// A ring gauge (#352): a full circle as the track and an arc from twelve o'clock clockwise for <see cref="Fraction"/> (0–1) in the
/// resource's colour (<see cref="BrushKey"/>, the same token as the main window's working arc, #322, #335). An unknown value
/// (<see cref="Fraction"/> null) draws the empty track only: unknown is never drawn as 0.
/// </summary>
public sealed class ResourceRing : Control
{
    public static readonly StyledProperty<double?> FractionProperty = AvaloniaProperty.Register<ResourceRing, double?>(nameof(Fraction));
    public static readonly StyledProperty<string> BrushKeyProperty = AvaloniaProperty.Register<ResourceRing, string>(nameof(BrushKey), "ResourceCpuBrush");

    public double? Fraction { get => GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public string BrushKey { get => GetValue(BrushKeyProperty); set => SetValue(BrushKeyProperty, value); }

    static ResourceRing() => AffectsRender<ResourceRing>(FractionProperty, BrushKeyProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ThemeVariantScope.ActualThemeVariantProperty) InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(88, 88);

    public override void Render(DrawingContext context)
    {
        const double thickness = 9;
        var size = Math.Min(Bounds.Width, Bounds.Height);
        var radius = (size - thickness) / 2;
        if (radius <= 0) return;
        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2);
        context.DrawEllipse(null, new Pen(ThemeBrushes.Get("BorderBrush"), thickness), centre, radius, radius);
        if (Fraction is not { } f || f <= 0) return;
        var pen = new Pen(ThemeBrushes.Get(BrushKey), thickness, lineCap: PenLineCap.Round);
        if (f >= 0.999)
        {
            context.DrawEllipse(null, pen, centre, radius, radius);
            return;
        }
        // A round cap adds half the thickness at each end: shorten the sweep so the arc ends where the value says.
        var sweep = Math.Max(0.5, f * 360 - 2 * (thickness / 2 / radius) * 180 / Math.PI);
        var start = -Math.PI / 2;
        var end = start + sweep * Math.PI / 180;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(centre.X + radius * Math.Cos(start), centre.Y + radius * Math.Sin(start)), false);
            g.ArcTo(new Point(centre.X + radius * Math.Cos(end), centre.Y + radius * Math.Sin(end)), new Size(radius, radius), 0, sweep > 180,
                SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }
}

/// <summary>
/// A short live history line (#352): <see cref="Values"/> (fractions 0–1, oldest first, null where nothing was measured) as a line
/// on a fixed 0–1 scale, with a gap for every unknown reading, so unknown never reads as 0. The pointer or the keyboard (#479) marks
/// a reading with a vertical line and a dot, and a one-line label inside the line's 32 px shows its time and value from
/// <see cref="Readings"/> (the gauge's own text with its unit, so it says what the ring says).
/// </summary>
public sealed class Sparkline : IndexedHoverChart
{
    public static readonly StyledProperty<IReadOnlyList<double?>?> ValuesProperty = AvaloniaProperty.Register<Sparkline, IReadOnlyList<double?>?>(nameof(Values));
    public static readonly StyledProperty<IReadOnlyList<SparkReading>?> ReadingsProperty = AvaloniaProperty.Register<Sparkline, IReadOnlyList<SparkReading>?>(nameof(Readings));
    public static readonly StyledProperty<string> BrushKeyProperty = AvaloniaProperty.Register<Sparkline, string>(nameof(BrushKey), "ResourceCpuBrush");

    /// <summary>How many readings fit the line's width; the history keeps this many.</summary>
    public const int Capacity = 90;

    public IReadOnlyList<double?>? Values { get => GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }

    /// <summary>Each value's time and text with its unit, in the same order; without them the label shows the percentage.</summary>
    public IReadOnlyList<SparkReading>? Readings { get => GetValue(ReadingsProperty); set => SetValue(ReadingsProperty, value); }

    public string BrushKey { get => GetValue(BrushKeyProperty); set => SetValue(BrushKeyProperty, value); }

    static Sparkline() => AffectsRender<Sparkline>(ValuesProperty, ReadingsProperty, BrushKeyProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValuesProperty || change.Property == ReadingsProperty) RefreshHover();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 120 : availableSize.Width, 32);

    private Rect Area => new(1, 2, Math.Max(1, Bounds.Width - 2), Math.Max(1, Bounds.Height - 4));

    protected override int PointCount => Values?.Count ?? 0;

    protected override int? IndexAt(Point position) => ChartHover.NearestAt(position.X, Area.Right, Area.Width / (Capacity - 1), PointCount);

    protected override DateTimeOffset? TimeAt(int index, Point? pointer) =>
        Readings is { } readings && readings.Count == PointCount ? new DateTimeOffset(readings[index].At) : null;

    internal int? LinkedReading
    {
        get
        {
            if (LinkedTime is not { } at || Readings is not { Count: > 0 } readings || readings.Count != PointCount) return null;

            // Match the nearest recorded slot, including missing readings. Use the timestamps even if the clock moved.
            var before = false;
            var after = false;
            var closest = 0;
            var distance = TimeSpan.MaxValue;
            for (var i = 0; i < readings.Count; i++)
            {
                var delta = new DateTimeOffset(readings[i].At) - at;
                before |= delta <= TimeSpan.Zero;
                after |= delta >= TimeSpan.Zero;
                if (delta.Duration() > distance) continue;
                closest = i;
                distance = delta.Duration();
            }
            return before && after && Values![closest].HasValue ? closest : null;
        }
    }

    protected override string Readout(int index) => Label(index);

    /// <summary>"14:05:32 · 37 %": the reading's time and value, or that nothing was measured then.</summary>
    public string Label(int index)
    {
        var reading = Readings is { } r && index < r.Count && r.Count == PointCount ? r[index] : null;
        var value = Values![index] is not { } v ? ChartHover.NoReading
            : reading is { Value.Length: > 0 } ? reading.Value : ChartHover.Percent(v * 100, "0");
        return reading is null ? value : ChartHover.Clock(reading.At) + " · " + value;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var area = Area;
        var baseline = new Pen(ThemeBrushes.Get("BorderBrush"), 1);
        context.DrawLine(baseline, new Point(area.Left, area.Bottom + 0.5), new Point(area.Right, area.Bottom + 0.5));
        if (Values is not { Count: > 0 } values) return;
        var pen = new Pen(ThemeBrushes.Get(BrushKey), 1.75, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
        double X(int i) => area.Right - (values.Count - 1 - i) * (area.Width / (Capacity - 1));
        double Y(double v) => area.Bottom - area.Height * Math.Clamp(v, 0, 1);
        var run = new List<Point>();
        void Flush()
        {
            if (run.Count == 1) context.DrawEllipse(pen.Brush, null, run[0], 1.5, 1.5);
            else if (run.Count > 1)
            {
                var g = new StreamGeometry();
                using (var c = g.Open())
                {
                    c.BeginFigure(run[0], false);
                    foreach (var p in run.Skip(1)) c.LineTo(p);
                    c.EndFigure(false);
                }
                context.DrawGeometry(null, pen, g);
            }
            run.Clear();
        }
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is { } v) run.Add(new Point(X(i), Y(v)));
            else Flush();
        }
        Flush();

        if ((HoverIndex ?? LinkedReading) is not { } hover) return;
        var x = X(hover);
        HoverBox.Line(context, x, area.Top, area.Bottom);
        if (values[hover] is { } value) HoverBox.Dot(context, pen.Brush!, new Point(x, Y(value)), 3);
        if (HoverIndex is null) return;
        // 32 px leave room for one line: a compact label at the top, beside the line and inside the graph.
        var box = new HoverBox(this, Label(hover), [], fontSize: 11, compact: true);
        box.Draw(context, ChartHover.PlaceBox(box.Size, x, new Rect(Bounds.Size), 6));
    }
}
