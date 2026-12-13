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
