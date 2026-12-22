using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// A round gauge (#352, #534): a three-quarter track from lower left to lower right and an arc for <see cref="Fraction"/> (0–1) in the
/// resource's colour (<see cref="BrushKey"/>, the same token as the main window's working arc, #322, #335). The arc glides to each new
/// reading and a ripple leaves its end; outside the track a thin band with a mark at each end shows the lowest and highest reading
/// (<see cref="Low"/>, <see cref="High"/>). An unknown value (<see cref="Fraction"/> null) draws the empty track only: unknown is never drawn as 0.
/// </summary>
public sealed class ResourceRing : Control
{
    public static readonly StyledProperty<double?> FractionProperty = AvaloniaProperty.Register<ResourceRing, double?>(nameof(Fraction));
    public static readonly StyledProperty<double?> LowProperty = AvaloniaProperty.Register<ResourceRing, double?>(nameof(Low));
    public static readonly StyledProperty<double?> HighProperty = AvaloniaProperty.Register<ResourceRing, double?>(nameof(High));
    public static readonly StyledProperty<DateTime> ReadAtProperty = AvaloniaProperty.Register<ResourceRing, DateTime>(nameof(ReadAt));
    public static readonly StyledProperty<string> BrushKeyProperty = AvaloniaProperty.Register<ResourceRing, string>(nameof(BrushKey), "ResourceCpuBrush");

    public double? Fraction { get => GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public double? Low { get => GetValue(LowProperty); set => SetValue(LowProperty, value); }
    public double? High { get => GetValue(HighProperty); set => SetValue(HighProperty, value); }
    /// <summary>When the reading was taken: a new time sends a ripple, also when the value is the same.</summary>
    public DateTime ReadAt { get => GetValue(ReadAtProperty); set => SetValue(ReadAtProperty, value); }
    public string BrushKey { get => GetValue(BrushKeyProperty); set => SetValue(BrushKeyProperty, value); }

    internal static readonly TimeSpan Glide = TimeSpan.FromMilliseconds(700), Ripple = TimeSpan.FromMilliseconds(1000);
    private const double StartAngle = 135, Sweep = 270;

    /// <summary>Whether the gauges move; off with Windows' animations off and in still screenshots (tests set it).</summary>
    internal static bool Animate { get; set; } = Motion.Animate && !Screenshot.Active;

    private (double From, double To, TimeSpan Start) _move;
    private TimeSpan? _rippleStart;
    private bool _frameAsked;
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>The clock of the movement (tests replace it).</summary>
    internal Func<TimeSpan> Now { get; set; } = () => Clock.Elapsed;

    static ResourceRing() => AffectsRender<ResourceRing>(FractionProperty, LowProperty, HighProperty, BrushKeyProperty);

    /// <summary>The share the arc shows now, on its way to <see cref="Fraction"/>.</summary>
    internal double Shown
    {
        get
        {
            var t = Math.Clamp((Now() - _move.Start) / Glide, 0, 1);
            return _move.From + (_move.To - _move.From) * (1 - Math.Pow(1 - t, 3));
        }
    }

    /// <summary>Whether something still moves, so another frame is needed.</summary>
    internal bool Moving => Fraction is not null && (Now() - _move.Start < Glide && _move.From != _move.To || _rippleStart is { } r && Now() - r < Ripple);

    private bool MayMove => Animate && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is { } top && top is not Window { WindowState: WindowState.Minimized };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ThemeVariantScope.ActualThemeVariantProperty) InvalidateVisual();
        else if (change.Property == FractionProperty)
        {
            var to = Math.Clamp(Fraction ?? 0, 0, 1);
            var from = change.OldValue is double ? Shown : 0;
            _move = MayMove ? (from, to, Now()) : (to, to, Now());
        }
        else if (change.Property == ReadAtProperty)
        {
            _rippleStart = MayMove ? Now() : null;
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // The page opens with the arcs running up from zero.
        if (Animate && Fraction is { } f) _move = (0, Math.Clamp(f, 0, 1), Now());
    }

    protected override Size MeasureOverride(Size availableSize) => new(132, 132);

    /// <summary>The angle of a share, in degrees clockwise from three o'clock.</summary>
    internal static double AngleOf(double share) => StartAngle + Sweep * Math.Clamp(share, 0, 1);

    private static Point At(Point centre, double radius, double angle)
    {
        var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
        return new Point(centre.X + radius * cos, centre.Y + radius * sin);
    }

    private static void Arc(DrawingContext context, IPen pen, Point centre, double radius, double from, double to)
    {
        if (to - from < 0.1) return;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(At(centre, radius, from), false);
            g.ArcTo(At(centre, radius, to), new Size(radius, radius), 0, to - from > 180, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    public override void Render(DrawingContext context)
    {
        const double thickness = 11, room = 10;
        var size = Math.Min(Bounds.Width, Bounds.Height);
        var radius = (size - thickness) / 2 - room;
        if (radius <= 0) return;
        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2);
        Arc(context, new Pen(ThemeBrushes.Get("BorderBrush"), thickness, lineCap: PenLineCap.Round), centre, radius, AngleOf(0), AngleOf(1));
        var brush = ThemeBrushes.Get(BrushKey);
        if (Low is { } low && High is { } high)
        {
            var outside = radius + thickness / 2 + 4;
            using (context.PushOpacity(0.45)) Arc(context, new Pen(brush, 2), centre, outside, AngleOf(low), AngleOf(high));
            var mark = new Pen(brush, 2, lineCap: PenLineCap.Round);
            foreach (var share in new[] { low, high })
                context.DrawLine(mark, At(centre, outside - 2.5, AngleOf(share)), At(centre, outside + 3.5, AngleOf(share)));
        }
        if (Fraction is null) return;
        var shown = Shown;
        var head = At(centre, radius, AngleOf(shown));
        if (shown > 0)
        {
            Arc(context, new Pen(brush, thickness, lineCap: PenLineCap.Round), centre, radius, AngleOf(0), AngleOf(shown));
            if (shown * Sweep < 0.1) context.DrawEllipse(brush, null, head, thickness / 2, thickness / 2);
        }
        if (_rippleStart is { } start && (Now() - start) / Ripple is >= 0 and < 1 and var age)
            using (context.PushOpacity(0.5 * (1 - age))) context.DrawEllipse(null, new Pen(brush, 2), head, thickness / 2 + 8 * age, thickness / 2 + 8 * age);
        if (shown > 0) context.DrawEllipse(ThemeBrushes.Get("BackgroundBrush"), null, head, 2.5, 2.5);
        if (Moving) AskFrame();
    }

    /// <summary>The next frame, only while something moves: a gauge at rest costs nothing.</summary>
    private void AskFrame()
    {
        if (_frameAsked || TopLevel.GetTopLevel(this) is not { } top) return;
        _frameAsked = true;
        top.RequestAnimationFrame(_ =>
        {
            _frameAsked = false;
            InvalidateVisual();
        });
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
    public static readonly StyledProperty<IReadOnlyList<BoostPeriod>> BoostPeriodsProperty = AvaloniaProperty.Register<Sparkline, IReadOnlyList<BoostPeriod>>(nameof(BoostPeriods), []);
    public static readonly StyledProperty<string> BrushKeyProperty = AvaloniaProperty.Register<Sparkline, string>(nameof(BrushKey), "ResourceCpuBrush");

    public static readonly StyledProperty<bool> FilledProperty = AvaloniaProperty.Register<Sparkline, bool>(nameof(Filled));
    public bool Filled { get => GetValue(FilledProperty); set => SetValue(FilledProperty, value); }

    /// <summary>How many readings fit the line's width; the history keeps this many.</summary>
    public const int Capacity = 90;

    public IReadOnlyList<double?>? Values { get => GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }

    /// <summary>Each value's time and text with its unit, in the same order; without them the label shows the percentage.</summary>
    public IReadOnlyList<SparkReading>? Readings { get => GetValue(ReadingsProperty); set => SetValue(ReadingsProperty, value); }

    public string BrushKey { get => GetValue(BrushKeyProperty); set => SetValue(BrushKeyProperty, value); }

    public IReadOnlyList<BoostPeriod> BoostPeriods { get => GetValue(BoostPeriodsProperty); set => SetValue(BoostPeriodsProperty, value); }

    static Sparkline() => AffectsRender<Sparkline>(FilledProperty, ValuesProperty, ReadingsProperty, BrushKeyProperty, BoostPeriodsProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValuesProperty || change.Property == ReadingsProperty || change.Property == BoostPeriodsProperty) RefreshHover();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 120 : availableSize.Width, 32);

    private Rect Area => new(1, 2, Math.Max(1, Bounds.Width - 2), Math.Max(1, Bounds.Height - 4));

    protected override int PointCount => Values?.Count ?? 0;

    // Keep the existing occupied width, but locate irregularly spaced polls by their actual time.
    // Legacy callers without matching/ordered timestamps retain the index-based layout and show no temporal bands.
    private bool HasTimeAxis => Readings is { Count: > 1 } readings && readings.Count == PointCount
        && readings[^1].At > readings[0].At && readings.Zip(readings.Skip(1), (a, b) => a.At <= b.At).All(ordered => ordered);
    private Rect TimeArea => new(Area.Right - (PointCount - 1) * Area.Width / (Capacity - 1), Area.Top,
        (PointCount - 1) * Area.Width / (Capacity - 1), Area.Height);
    internal double ReadingX(int index) => ReadingX(index, HasTimeAxis);
    private double ReadingX(int index, bool timeAxis) => timeAxis
        ? BoostTimeline.X(Readings![index].At, Readings[0].At, Readings[^1].At, TimeArea)
        : Area.Right - (PointCount - 1 - index) * Area.Width / (Capacity - 1);

    protected override int? IndexAt(Point position)
    {
        if (!HasTimeAxis) return ChartHover.NearestAt(position.X, Area.Right, Area.Width / (Capacity - 1), PointCount);
        if (position.X < TimeArea.Left - Area.Width / (Capacity - 1) / 2) return null;
        return Enumerable.Range(0, PointCount).MinBy(i => Math.Abs(ReadingX(i, true) - position.X));
    }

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
        return reading is null ? value : ChartHover.Clock(reading.At) + " · " + value
            + (BoostPeriods.Any(p => p.Contains(reading.At)) ? " · " + Loc.Get("resource.boost.active") : "");
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var area = Area;
        var baseline = new Pen(ThemeBrushes.Get("BorderBrush"), 1);
        context.DrawLine(baseline, new Point(area.Left, area.Bottom + 0.5), new Point(area.Right, area.Bottom + 0.5));
        if (Values is not { Count: > 0 } values) return;
        var pen = new Pen(ThemeBrushes.Get(BrushKey), 1.75, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
        var timeAxis = HasTimeAxis;
        if (timeAxis) BoostTimeline.Draw(context, TimeArea, Readings![0].At, Readings[^1].At, BoostPeriods);
        double X(int i) => ReadingX(i, timeAxis);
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
                if (Filled)
                {
                    // Fill each run separately so missing readings stay visible as gaps.
                    var fill = new StreamGeometry();
                    using (var c = fill.Open())
                    {
                        c.BeginFigure(new Point(run[0].X, area.Bottom), true);
                        foreach (var p in run) c.LineTo(p);
                        c.LineTo(new Point(run[^1].X, area.Bottom));
                        c.EndFigure(true);
                    }
                    using (context.PushOpacity(0.16)) context.DrawGeometry(pen.Brush, null, fill);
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
