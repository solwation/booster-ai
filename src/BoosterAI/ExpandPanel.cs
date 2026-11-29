using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;

namespace BoosterAI;

/// <summary>
/// A block that unfolds (#292): when <see cref="IsExpanded"/> turns on, its height grows from 0 to its content's and it fades
/// in; when it turns off, it folds back and fades out, then hides. <see cref="IsOpen"/> stays true until the fold has ended,
/// so the agent status's card can stay around the block while it folds. Without system animations (<see cref="Motion"/>), in
/// a screenshot, or before the block is on screen, it shows and hides at once. The content keeps its full height and is
/// clipped while the block grows, so the text does not reflow during the animation.
/// </summary>
public sealed class ExpandPanel : Decorator
{
    public static readonly StyledProperty<bool> IsExpandedProperty =
        AvaloniaProperty.Register<ExpandPanel, bool>(nameof(IsExpanded));

    /// <summary>0 folded, 1 unfolded; the height share and opacity drawn, animated by a transition.</summary>
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<ExpandPanel, double>(nameof(Progress));

    public static readonly DirectProperty<ExpandPanel, bool> IsOpenProperty =
        AvaloniaProperty.RegisterDirect<ExpandPanel, bool>(nameof(IsOpen), p => p.IsOpen);

    internal static readonly TimeSpan ExpandDuration = TimeSpan.FromMilliseconds(220);
    internal static readonly TimeSpan CollapseDuration = TimeSpan.FromMilliseconds(180);

    /// <summary>
    /// Stretches both durations; only tests change it (#329). Avalonia's animation clock is internal and follows real time,
    /// so a test slows the animation down until a sample taken on a loaded machine still lands inside it.
    /// </summary>
    internal static double DurationScale { get; set; } = 1;

    /// <summary>Whether changes animate; tests turn it on or off. A still screenshot shows the end state.</summary>
    internal static bool Animate { get; set; } = Motion.Animate && !Screenshot.Active;

    private bool _isOpen;
    private readonly DoubleTransition _transition = new() { Property = ProgressProperty };

    static ExpandPanel()
    {
        AffectsMeasure<ExpandPanel>(ProgressProperty);
        ClipToBoundsProperty.OverrideDefaultValue<ExpandPanel>(true);
    }

    public ExpandPanel()
    {
        IsVisible = false;
        Opacity = 0;
    }

    public bool IsExpanded
    {
        get => GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    /// <summary>Shown or still folding: true from the moment the block expands until it has folded away.</summary>
    public bool IsOpen
    {
        get => _isOpen;
        private set => SetAndRaise(IsOpenProperty, ref _isOpen, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsExpandedProperty) Apply(Animate && VisualRoot is not null);
        else if (change.Property == ProgressProperty)
        {
            Opacity = Progress;
            if (Progress <= 0 && !IsExpanded) Close();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // A recycled or newly shown row starts in its end state.
        Apply(animate: false);
    }

    private void Apply(bool animate)
    {
        var target = IsExpanded ? 1.0 : 0.0;
        if (IsExpanded) { IsOpen = true; IsVisible = true; }
        if (!animate)
        {
            Transitions = null;
            Progress = target;
            if (!IsExpanded) Close();
            return;
        }
        // One transition instance: a fold that starts mid-unfold continues from where the block is.
        _transition.Duration = (IsExpanded ? ExpandDuration : CollapseDuration) * DurationScale;
        _transition.Easing = IsExpanded ? new CubicEaseOut() : new CubicEaseIn();
        Transitions ??= [_transition];
        Progress = target;
    }

    private void Close()
    {
        IsVisible = false;
        IsOpen = false;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var full = base.MeasureOverride(availableSize);
        return new Size(full.Width, full.Height * Math.Clamp(Progress, 0, 1));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // The content keeps its full height, top-aligned; the panel's clip hides what has not unfolded yet.
        var child = Child;
        if (child is null) return finalSize;
        var padding = Padding;
        var height = Math.Max(finalSize.Height, child.DesiredSize.Height + padding.Top + padding.Bottom);
        child.Arrange(new Rect(padding.Left, padding.Top, Math.Max(0, finalSize.Width - padding.Left - padding.Right),
            Math.Max(0, height - padding.Top - padding.Bottom)));
        return finalSize;
    }
}
