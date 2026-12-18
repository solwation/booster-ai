using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// The boost's mark on the status dot (#525): sparks thrown outwards from the working arc over a softly pulsing glow. They are drawn
/// over the dot's surroundings and take no room. <see cref="Phase"/> runs from 0 to 1 (Styles.axaml); with animations off it
/// rests at <see cref="Rest"/>, so the sparks stand still but still tell a boosted tab from others.
/// </summary>
public sealed class BoostSparks : Control
{
    public const double Rest = 0.3;

    public static readonly StyledProperty<double> PhaseProperty = AvaloniaProperty.Register<BoostSparks, double>(nameof(Phase), Rest);
    public static readonly StyledProperty<IBrush?> BrushProperty = AvaloniaProperty.Register<BoostSparks, IBrush?>(nameof(Brush));

    // Angle in degrees clockwise from twelve o'clock, and when in the round the spark leaves; uneven, so they do not read as a wheel.
    private static readonly (double Angle, double Delay)[] Sparks =
        [(15, 0), (70, 0.45), (118, 0.2), (165, 0.7), (212, 0.35), (262, 0.85), (310, 0.6)];

    static BoostSparks() => AffectsRender<BoostSparks>(PhaseProperty, BrushProperty);

    /// <summary>One round of the sparks and the bolt's swell, in seconds.</summary>
    internal const double Round = 1.5;

    /// <summary>The phase 0 to 1 of the round <paramref name="seconds"/> into the shared animation time (#623).</summary>
    internal static double PhaseAt(double seconds) => seconds / Round % 1;

    // #623: the round runs on BoosterAI's shared animation pace while the "spark" class is set.
    public BoostSparks() => AnimationPace.Loop(this, "spark", s => Phase = PhaseAt(s), () => ClearValue(PhaseProperty));

    public double Phase { get => GetValue(PhaseProperty); set => SetValue(PhaseProperty, value); }
    public IBrush? Brush { get => GetValue(BrushProperty); set => SetValue(BrushProperty, value); }

    /// <summary>A spark's distance from the dot's centre and its opacity at <paramref name="age"/> (0 leaves, 1 gone).</summary>
    internal static (double Distance, double Opacity) At(double age)
    {
        var eased = 1 - (1 - age) * (1 - age);
        return (6.5 + 4.5 * eased, age < 0.5 ? 1 : 2 * (1 - age));
    }

    public override void Render(DrawingContext context)
    {
        if (Brush is not { } brush) return;
        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var pulse = 0.5 - 0.5 * Math.Cos(Phase * 2 * Math.PI);
        using (context.PushOpacity(0.14 + 0.16 * pulse)) context.DrawEllipse(brush, null, centre, 8 + 1.5 * pulse, 8 + 1.5 * pulse);
        var pen = new Pen(brush, 1.5, lineCap: PenLineCap.Round);
        foreach (var (angle, delay) in Sparks)
        {
            var (distance, opacity) = At((Phase + delay) % 1);
            var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
            var direction = new Vector(sin, -cos);
            using (context.PushOpacity(opacity)) context.DrawLine(pen, centre + direction * distance, centre + direction * (distance + 2));
        }
    }
}

/// <summary>
/// The bolt of BoosterAI's icon on the status dot of a boosted tab (#539): the same shape as in assets/boosterai-small.svg, on a plate
/// in the background's colour so it stands clear of the dot. It swells a little with <see cref="Phase"/>, in step with the sparks, and
/// keeps still with animations off.
/// </summary>
public sealed class BoostBolt : Control
{
    /// <summary>The bolt's height in the dot's 16 px square; the arc runs outside it.</summary>
    internal const double Height0 = 11.5;
    /// <summary>The radius of the plate under it: over the dot, inside the arc.</summary>
    private const double Plate = 5.4;

    public static readonly StyledProperty<double> PhaseProperty = AvaloniaProperty.Register<BoostBolt, double>(nameof(Phase));
    public static readonly StyledProperty<IBrush?> BrushProperty = AvaloniaProperty.Register<BoostBolt, IBrush?>(nameof(Brush));
    public static readonly StyledProperty<IBrush?> EdgeBrushProperty = AvaloniaProperty.Register<BoostBolt, IBrush?>(nameof(EdgeBrush));

    /// <summary>The polygon of assets/boosterai-small.svg; a test compares them.</summary>
    internal const string IconPoints = "150,22 62,142 122,142 100,234 196,104 134,104 164,22";
    private static readonly Point[] Shape = [.. IconPoints.Split(' ').Select(Point.Parse)];

    static BoostBolt() => AffectsRender<BoostBolt>(PhaseProperty, BrushProperty, EdgeBrushProperty);

    public BoostBolt() => AnimationPace.Loop(this, "spark", s => Phase = BoostSparks.PhaseAt(s), () => ClearValue(PhaseProperty));

    public double Phase { get => GetValue(PhaseProperty); set => SetValue(PhaseProperty, value); }
    public IBrush? Brush { get => GetValue(BrushProperty); set => SetValue(BrushProperty, value); }
    public IBrush? EdgeBrush { get => GetValue(EdgeBrushProperty); set => SetValue(EdgeBrushProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Brush is not { } brush) return;
        var (left, right, top, bottom) = (Shape.Min(p => p.X), Shape.Max(p => p.X), Shape.Min(p => p.Y), Shape.Max(p => p.Y));
        var scale = Height0 / (bottom - top) * (1 + 0.12 * (0.5 - 0.5 * Math.Cos(Phase * 2 * Math.PI)));
        var points = Shape.Select(p => new Point(Bounds.Width / 2 + (p.X - (left + right) / 2) * scale, Bounds.Height / 2 + (p.Y - (top + bottom) / 2) * scale)).ToArray();
        var bolt = new PolylineGeometry(points, isFilled: true);
        if (EdgeBrush is { } edge) context.DrawEllipse(edge, null, new Point(Bounds.Width / 2, Bounds.Height / 2), Plate, Plate);
        context.DrawGeometry(brush, null, bolt);
    }
}
