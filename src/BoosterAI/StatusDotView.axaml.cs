using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>The tab's status dot (#227): one drawing for the status column and the status popup.</summary>
public partial class StatusDotView : UserControl
{
    public StatusDotView()
    {
        InitializeComponent();
        // #623: the working arc turns on BoosterAI's shared animation pace, not on a 60 frames/s style animation.
        foreach (var arc in ((Panel)Content!).Children.OfType<Avalonia.Controls.Shapes.Path>().Where(p => p.Classes.Contains("status-spin")))
            AnimationPace.Loop(arc, "spin", seconds => Turn(arc, seconds), () => Turn(arc, null));
    }

    /// <summary>The arc's angle <paramref name="seconds"/> into the shared time at its level's pace; null puts it back at twelve o'clock.</summary>
    internal static void Turn(Avalonia.Controls.Shapes.Path arc, double? seconds)
    {
        if (arc.RenderTransform is not RotateTransform rotate) return;
        rotate.Angle = seconds is { } s ? AngleAt(s, PaceOf(arc.Classes)) : 0;
    }

    internal static DotSpin PaceOf(Classes classes) =>
        classes.Contains("high") ? DotSpin.High : classes.Contains("low") ? DotSpin.Low : DotSpin.Medium;

    /// <summary>The arc's angle after <paramref name="seconds"/> at <paramref name="spin"/>'s pace: one turn every <see cref="DotSpin.Seconds"/>.</summary>
    internal static double AngleAt(double seconds, DotSpin spin) => seconds / spin.Seconds % 1 * 360;
}

/// <summary>
/// How a working tab's dot shows a CPU level (#286, #308): an arc around the dot, <see cref="Sweep"/> degrees long, that turns
/// once every <see cref="Seconds"/> (Styles.axaml, Path.status-spin.spin.low/medium/high, keeps these periods). The higher the
/// level, the longer the arc and the faster it turns, so pace and amplitude both rise. With animations off the arc stands still,
/// starting at twelve o'clock, and its length alone shows the level, like a gauge a quarter, half or three quarters full.
/// The arc's colour shows which resource is heavy (#322, GPU #335): see TabViewModel.StatusResources; two or three heavy resources split it in equal segments.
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
    private readonly Dictionary<(int, int), Geometry> _segments = [];

    /// <summary>The arc in the 16 px box, clockwise from twelve o'clock; the turning animation rotates it around the box's centre.</summary>
    public Geometry Arc => _arc ??= MakeArc(Sweep);

    /// <summary>
    /// Segment <paramref name="index"/> of <paramref name="count"/> equal parts of <see cref="Arc"/> (#322 halves, #335 thirds), one
    /// per heavy resource; together they span the whole arc.
    /// </summary>
    public Geometry Segment(int index, int count)
    {
        lock (_segments)
        {
            if (!_segments.TryGetValue((index, count), out var g))
                _segments[(index, count)] = g = MakeArc(Sweep * index / count, Sweep * (index + 1) / count);
            return g;
        }
    }

    private static Geometry MakeArc(double sweep) => MakeArc(0, sweep);

    private static Geometry MakeArc(double from, double to)
    {
        const double c = 8;
        var sweep = to - from;
        var start = from * Math.PI / 180;
        var end = to * Math.PI / 180;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(c + Radius * Math.Sin(start), c - Radius * Math.Cos(start)), false);
            ctx.ArcTo(new Point(c + Radius * Math.Sin(end), c - Radius * Math.Cos(end)), new Size(Radius, Radius), 0, sweep > 180, SweepDirection.Clockwise);
            ctx.EndFigure(false);
        }
        return geometry;
    }
}
