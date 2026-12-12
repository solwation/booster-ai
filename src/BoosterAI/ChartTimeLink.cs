using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>One hover source and its timestamp for the charts within a single view.</summary>
internal sealed class ChartTimeLink : AvaloniaObject
{
    private static readonly AttachedProperty<ChartTimeLink?> ScopeProperty =
        AvaloniaProperty.RegisterAttached<ChartTimeLink, Control, ChartTimeLink?>("Scope");

    private readonly HashSet<TimeHoverChart> _charts = [];
    private TimeHoverChart? _source;
    private DateTimeOffset? _at;
    private Visual[] _sourcePath = [];

    internal static void Enable(Control view) => view.SetValue(ScopeProperty, new ChartTimeLink());

    internal static ChartTimeLink? Find(TimeHoverChart chart) => chart.GetVisualAncestors().OfType<Control>()
        .Select(view => view.GetValue(ScopeProperty)).FirstOrDefault(scope => scope is not null);

    internal void Add(TimeHoverChart chart) => _charts.Add(chart);

    internal void Remove(TimeHoverChart chart)
    {
        _charts.Remove(chart);
        Publish(chart, null);
    }

    internal DateTimeOffset? TimeFor(TimeHoverChart chart) =>
        chart.IsEffectivelyVisible && _source is { IsEffectivelyVisible: true } && _source != chart ? _at : null;

    internal void Publish(TimeHoverChart chart, DateTimeOffset? at)
    {
        if (at is null && chart != _source || at is not null && !chart.IsEffectivelyVisible) return;
        var source = at.HasValue ? chart : null;
        if (source == _source && at == _at) return;

        if (source != _source)
        {
            foreach (var visual in _sourcePath) visual.PropertyChanged -= OnSourceVisibilityChanged;
            _sourcePath = source is null ? [] : source.GetSelfAndVisualAncestors().ToArray();
            foreach (var visual in _sourcePath) visual.PropertyChanged += OnSourceVisibilityChanged;

            var previous = _source;
            _source = source;
            _at = at;
            previous?.ClearLocalHover();
        }
        else _at = at;

        foreach (var other in _charts)
            if (other != chart && other.IsEffectivelyVisible) other.InvalidateVisual();
    }

    private void OnSourceVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == Visual.IsVisibleProperty && change.NewValue is false) _source?.ClearLocalHover();
    }
}

/// <summary>Linked hover is paint-only. Each chart keeps its own input, readout and automation state.</summary>
public abstract class TimeHoverChart : Control
{
    private ChartTimeLink? _timeLink;

    internal ChartTimeLink? TimeLink => _timeLink;
    protected DateTimeOffset? LinkedTime => _timeLink?.TimeFor(this);

    protected void PublishHoverTime(DateTimeOffset? at) => _timeLink?.Publish(this, at);

    internal abstract void ClearLocalHover();

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // Keep the entire plot hit-testable, including the space between curves or bars.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timeLink = ChartTimeLink.Find(this);
        _timeLink?.Add(this);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timeLink?.Remove(this);
        _timeLink = null;
        ClearLocalHover();
        base.OnDetachedFromVisualTree(e);
    }
}
