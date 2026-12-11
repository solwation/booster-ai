using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// Token totals for consecutive time buckets. The pointer, a click or the arrow keys, Home, End and Escape (#479) pick a bucket: it is
/// marked, and a box beside it shows its interval and token count; <see cref="Selection"/> says the same below the chart.
/// </summary>
public sealed class TokenHistogram : IndexedHoverChart
{
    public static readonly StyledProperty<IReadOnlyList<TokenBar>> BarsProperty =
        AvaloniaProperty.Register<TokenHistogram, IReadOnlyList<TokenBar>>(nameof(Bars), Array.Empty<TokenBar>());
    public static readonly DirectProperty<TokenHistogram, string> SelectionProperty =
        AvaloniaProperty.RegisterDirect<TokenHistogram, string>(nameof(Selection), chart => chart.Selection);

    private string _selection = Loc.Get("stats.chart.hint");
    public IReadOnlyList<TokenBar> Bars { get => GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    public string Selection => _selection;

    static TokenHistogram() => AffectsRender<TokenHistogram>(BarsProperty);

    private Rect Plot => new(64, 10, Math.Max(0, Bounds.Width - 72), Math.Max(0, Bounds.Height - 34));

    protected override int PointCount => Bars.Count;

    protected override int? IndexAt(Point point)
    {
        var plot = Plot;
        return point.Y < plot.Top || point.Y > plot.Bottom ? null : ChartHover.BucketAt(point.X, plot.Left, plot.Width, Bars.Count);
    }

    protected override string Readout(int index) => ChartHover.Readout(Bars[index].Range, [("", ChartHover.Tokens(Bars[index].Tokens))]);

    protected override void OnHoverChanged() =>
        SetAndRaise(SelectionProperty, ref _selection, HoverIndex is { } i ? Bars[i].Summary : Loc.Get("stats.chart.hint"));

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BarsProperty) RefreshHover();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var plot = Plot;
        if (Bars.Count == 0 || plot.Width <= 0 || plot.Height <= 0) return;
        var max = Bars.Max(b => b.Tokens);
        if (max == 0) return;
        var exponent = Math.Pow(10, Math.Max(0, Math.Floor(Math.Log10(max)) - 1));
        var step = Math.Ceiling(max / (3 * exponent)) * exponent;
        var barBrush = ThemeBrushes.Get("PrimaryFillBrush");
        var selectedBrush = ThemeBrushes.Get("TextBrush");
        var muted = ThemeBrushes.Get("MutedBrush");
        var border = new Pen(ThemeBrushes.Get("BorderBrush"), 1);
        FormattedText Text(string text) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 11, muted);
        for (var i = 0; i <= 3; i++)
        {
            var y = plot.Bottom - plot.Height * i / 3;
            context.DrawLine(border, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = Text(AxisText(step * i));
            context.DrawText(label, new Point(plot.Left - 8 - label.Width, y - label.Height / 2));
        }
        var width = plot.Width / Bars.Count;
        var half = Math.Min(18, width * .31);
        var lastLabel = plot.Left - 16;
        for (var i = 0; i < Bars.Count; i++)
        {
            var center = plot.Left + width * (i + .5);
            var height = Bars[i].Tokens > 0 ? Math.Max(1, plot.Height * Bars[i].Tokens / (3 * step)) : 0;
            if (i == HoverIndex)
                context.DrawLine(new Pen(muted, 1, new DashStyle([2, 3], 0)), new Point(center, plot.Top), new Point(center, plot.Bottom));
            if (height > 0)
                context.DrawRectangle(i == HoverIndex ? selectedBrush : barBrush, null, new Rect(center - half, plot.Bottom - height, half * 2, height), 2, 2);
            var label = Text(Bars[i].Label);
            var left = Math.Clamp(center - label.Width / 2, 0, Math.Max(0, Bounds.Width - label.Width));
            if (left < lastLabel + 10) continue;
            context.DrawText(label, new Point(left, plot.Bottom + 6));
            lastLabel = left + label.Width;
        }
        if (HoverIndex is { } hover)
        {
            var bar = Bars[hover];
            var box = new HoverBox(this, bar.Range, [new("", ChartHover.Tokens(bar.Tokens))], fontSize: 11);
            box.Draw(context, ChartHover.PlaceBox(box.Size, plot.Left + width * (hover + .5), new Rect(0, plot.Top, Bounds.Width, plot.Height), half + 6));
        }
    }

    private static string AxisText(double tokens) => tokens switch
    {
        >= 1e12 => Loc.Format("stats.axis.trillion", Loc.Number(tokens / 1e12, "0.#")),
        >= 1e9 => Loc.Format("stats.axis.billion", Loc.Number(tokens / 1e9, "0.#")),
        >= 1e6 => Loc.Format("stats.axis.million", Loc.Number(tokens / 1e6, "0.#")),
        >= 1e3 => Loc.Format("stats.axis.thousand", Loc.Number(tokens / 1e3, "0.#")),
        _ => Loc.Number(tokens, "0"),
    };
}
