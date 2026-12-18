using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// The BoosterAI icon beside a boosted tab's name (#525): with the "pulse" class it swells and fades softly, in step with the status
/// dot's sparks, on BoosterAI's shared animation pace (#623); without it, it stands at full size.
/// </summary>
public sealed class BoostIcon : Image
{
    protected override Type StyleKeyOverride => typeof(Image);

    public BoostIcon()
    {
        RenderTransform = new ScaleTransform();
        AnimationPace.Loop(this, "pulse", s => Pulse(PulseAt(s)), () => { Pulse(null); ClearValue(OpacityProperty); });
    }

    /// <summary>How far into its swell the icon is <paramref name="seconds"/> into the shared time: 0 small and faint, 1 full.</summary>
    internal static double PulseAt(double seconds) => 0.5 - 0.5 * Math.Cos(BoostSparks.PhaseAt(seconds) * 2 * Math.PI);

    /// <summary>The icon's scale at swell <paramref name="k"/>: from 0.86 to 1.1, as the round's quiet and full moments.</summary>
    internal static double ScaleAt(double k) => 0.86 + (1.1 - 0.86) * k;

    private void Pulse(double? k)
    {
        if (RenderTransform is not ScaleTransform scale) return;
        scale.ScaleX = scale.ScaleY = k is { } v ? ScaleAt(v) : 1;
        if (k is { } o) Opacity = 0.7 + 0.3 * o;
    }
}
