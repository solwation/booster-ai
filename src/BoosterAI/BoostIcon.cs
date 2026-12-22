using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// The boost marker in the project list and terminal pane headers (#739). Its pulse uses the shared animation pace (#623).
/// With animations off the icon stays at full size.
/// </summary>
public sealed class BoostIcon : Image
{
    protected override Type StyleKeyOverride => typeof(Image);

    public BoostIcon()
    {
        RenderTransform = new ScaleTransform();
        AnimationPace.Loop(this, "pulse", s => Pulse(PulseAt(s)), () => { Pulse(null); ClearValue(OpacityProperty); });
    }

    private const double PeriodSeconds = 1.5;

    /// <summary>How far into its swell the icon is <paramref name="seconds"/> into the shared time: 0 small and faint, 1 full.</summary>
    internal static double PulseAt(double seconds) => 0.5 - 0.5 * Math.Cos(seconds / PeriodSeconds % 1 * 2 * Math.PI);

    /// <summary>The icon's scale at swell <paramref name="k"/>: from 0.86 to 1.1, as the round's quiet and full moments.</summary>
    internal static double ScaleAt(double k) => 0.86 + (1.1 - 0.86) * k;

    private void Pulse(double? k)
    {
        if (RenderTransform is not ScaleTransform scale) return;
        scale.ScaleX = scale.ScaleY = k is { } v ? ScaleAt(v) : 1;
        if (k is { } o) Opacity = 0.7 + 0.3 * o;
    }
}
