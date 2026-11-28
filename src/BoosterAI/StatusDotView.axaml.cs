using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>The tab's status dot (#227): one drawing for the status column and the status popup.</summary>
public partial class StatusDotView : UserControl
{
    public StatusDotView() => InitializeComponent();
}

/// <summary>
/// How a working tab's dot shows a CPU level (#286, #308): an arc around the dot, <see cref="Sweep"/> degrees long, that turns
/// once every <see cref="Seconds"/> (Styles.axaml, Path.status-spin.spin.low/medium/high, keeps these periods). The higher the
/// level, the longer the arc and the faster it turns, so pace and amplitude both rise. With animations off the arc stands still,
/// starting at twelve o'clock, and its length alone shows the level, like a gauge a quarter, half or three quarters full.
/// </summary>
public sealed record DotSpin(double Seconds, double Sweep)
{
    /// <summary>The arc's centre line: a circle of this radius around the 16 px box's centre, 2 px wide, so it fits the box.</summary>
    public const double Radius = 6.5;
    /// <summary>The working dot inside the arc; smaller than the plain 9 px dot so a clear gap separates the two.</summary>
    public const double DotSize = 7;

    /// <summary>Calm: a short arc turning slowly, the pace of an agent's turn waiting on its model.</summary>
    public static readonly DotSpin Low = new(2.8, 90);
    /// <summary>About one busy core; also the default for a working tab without a CPU reading.</summary>
    public static readonly DotSpin Medium = new(1.6, 180);
    /// <summary>A build or test run on several cores: a long arc turning fast.</summary>
    public static readonly DotSpin High = new(0.8, 270);

    public static DotSpin For(CpuLevel level) => level switch { CpuLevel.Low => Low, CpuLevel.High => High, _ => Medium };

    private Geometry? _arc;

    /// <summary>The arc in the 16 px box, clockwise from twelve o'clock; the turning animation rotates it around the box's centre.</summary>
    public Geometry Arc => _arc ??= MakeArc(Sweep);

    private static Geometry MakeArc(double sweep)
    {
        const double c = 8;
        var end = sweep * Math.PI / 180;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(c, c - Radius), false);
            ctx.ArcTo(new Point(c + Radius * Math.Sin(end), c - Radius * Math.Cos(end)), new Size(Radius, Radius), 0, sweep > 180, SweepDirection.Clockwise);
            ctx.EndFigure(false);
        }
        return geometry;
    }
}
