using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// A line of text that a band of BoosterAI's blue and purple sweeps across once (#533). <see cref="Phase"/> runs from 0 (the band is
/// left of the text) to 1 (right of it); at rest (below 0) the text has the plain colour its style gives it.
/// </summary>
public sealed class ShimmerText : TextBlock
{
    public const double Rest = -1;
    internal static readonly TimeSpan SweepTime = TimeSpan.FromSeconds(1.8);
    /// <summary>The band's width as a share of the text's.</summary>
    private const double Band = 0.5;

    public static readonly StyledProperty<double> PhaseProperty = AvaloniaProperty.Register<ShimmerText, double>(nameof(Phase), Rest);
    public double Phase { get => GetValue(PhaseProperty); set => SetValue(PhaseProperty, value); }

    private IDisposable? _sweep;

    /// <summary>For data-bound receipts, sweep once on arrival and again when the acknowledgement changes.</summary>
    public bool SweepOnChange { get; set; }

    private void SweepIfRequested()
    {
        if (SweepOnChange && !string.IsNullOrEmpty(Text) && TabViewModel.SpinAnimates) Sweep();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SweepIfRequested();
    }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty && this.IsAttachedToVisualTree()) SweepIfRequested();
        if (change.Property != PhaseProperty) return;
        if (Phase < 0) ClearValue(ForegroundProperty);
        else SetCurrentValue(ForegroundProperty, BandAt(Phase));
    }

    private static Color ColorOf(string key) => (ThemeBrushes.Get(key) as ISolidColorBrush)?.Color ?? Colors.Transparent;

    internal static LinearGradientBrush BandAt(double phase)
    {
        var left = phase * (1 + Band) - Band;
        var rest = ColorOf("MutedBrush");
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(left, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(left + Band, 0.5, RelativeUnit.Relative),
            GradientStops = { new(rest, 0), new(ColorOf("HintShimmerStartBrush"), 0.4), new(ColorOf("HintShimmerEndBrush"), 0.65), new(rest, 1) },
        };
    }

    /// <summary>Sweeps once and rests; a sweep under way starts over. Steps on BoosterAI's shared animation pace (#623).</summary>
    internal void Sweep()
    {
        Stop();
        _sweep = AnimationPace.Once(this, SweepTime, progress => Phase = progress, () => { _sweep = null; Phase = Rest; });
    }

    internal void Stop()
    {
        if (_sweep is null) return;
        _sweep.Dispose();
        _sweep = null;
        Phase = Rest;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Stop();
    }
}
