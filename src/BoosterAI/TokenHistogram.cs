using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// Input and output tokens for consecutive time buckets, as separate lines or stacked bars.
/// </summary>
public sealed class TokenHistogram : IndexedHoverChart
{
    private const string InputBrush = "ResourceCpuBrush", OutputBrush = "ResourceMemoryBrush";
    public static readonly StyledProperty<IReadOnlyList<TokenBar>> BarsProperty =
        AvaloniaProperty.Register<TokenHistogram, IReadOnlyList<TokenBar>>(nameof(Bars), Array.Empty<TokenBar>());
    public static readonly StyledProperty<bool> ShowLinesProperty = AvaloniaProperty.Register<TokenHistogram, bool>(nameof(ShowLines));
    public static readonly DirectProperty<TokenHistogram, string> SelectionProperty =
        AvaloniaProperty.RegisterDirect<TokenHistogram, string>(nameof(Selection), chart => chart.Selection);

    private string _selection = Loc.Get("stats.chart.hint");
    public IReadOnlyList<TokenBar> Bars { get => GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    public bool ShowLines { get => GetValue(ShowLinesProperty); set => SetValue(ShowLinesProperty, value); }
    public string Selection => _selection;

    static TokenHistogram() => AffectsRender<TokenHistogram>(BarsProperty, ShowLinesProperty);

    private Rect Plot => new(64, 10, Math.Max(0, Bounds.Width - 72), Math.Max(0, Bounds.Height - 52));

    protected override int PointCount => Bars.Count;

    protected override int? IndexAt(Point point)
    {
        var plot = Plot;
        return point.Y < plot.Top || point.Y > plot.Bottom ? null : ChartHover.BucketAt(point.X, plot.Left, plot.Width, Bars.Count);
    }

    protected override DateTimeOffset? TimeAt(int index, Point? pointer)
    {
        if (Bars[index] is not { Start: { } start, End: { } end } || end <= start) return null;
        return start + (end - start) * ChartHover.BucketFraction(pointer, Plot, index, Bars.Count);
    }

    /// <summary>The occupied bucket for a linked instant. Adjacent buckets share an edge; the final edge is inclusive.</summary>
    internal int? BucketAt(DateTimeOffset at)
    {
        for (var i = 0; i < Bars.Count; i++)
            if (Bars[i] is { Start: { } start, End: { } end } && start < end && at >= start && (at < end || i == Bars.Count - 1 && at == end))
                return Bars[i].HasReading ? i : null;
        return null;
    }

    internal int? LinkedBucket => LinkedTime is { } at ? BucketAt(at) : null;

    protected override string Readout(int index) =>
        ChartHover.Readout(Bars[index].Range, HoverRows(Bars[index]).Select(row => (row.Label, row.Value)));

    protected override void OnHoverChanged() =>
        SetAndRaise(SelectionProperty, ref _selection, HoverIndex is { } i ? HoverText : Loc.Get("stats.chart.hint"));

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
        if (!Bars.Any(bar => bar.HasReading)) return;
        var max = ShowLines
            ? Bars.Max(b => Math.Max(b.Input.GetValueOrDefault(), b.Output.GetValueOrDefault()))
            : Bars.Max(b => b.Tokens);
        var exponent = max > 0 ? Math.Pow(10, Math.Max(0, Math.Floor(Math.Log10(max)) - 1)) : 1;
        var step = Math.Max(1, Math.Ceiling(max / (3 * exponent)) * exponent);
        var inputBrush = ThemeBrushes.Get(InputBrush);
        var outputBrush = ThemeBrushes.Get(OutputBrush);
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
        double X(int index) => plot.Left + width * (index + .5);
        double Y(long tokens) => plot.Bottom - plot.Height * tokens / (3 * step);
        var marked = HoverIndex ?? LinkedBucket;
        if (marked is { } index)
            context.DrawLine(new Pen(muted, 1, new DashStyle([2, 3], 0)), new Point(X(index), plot.Top), new Point(X(index), plot.Bottom));

        if (ShowLines)
        {
            DrawSeries(context, bar => bar.Input, inputBrush, X, Y);
            DrawSeries(context, bar => bar.Output, outputBrush, X, Y);

            if (marked is { } i)
            {
                if (Bars[i].Input is { } input) HoverBox.Dot(context, inputBrush, new Point(X(i), Y(input)));
                if (Bars[i].Output is { } output) HoverBox.Dot(context, outputBrush, new Point(X(i), Y(output)));
            }
        }
        else DrawBars(context, plot, half, inputBrush, outputBrush, marked, X, Y);

        var lastLabel = plot.Left - 16;
        for (var i = 0; i < Bars.Count; i++)
        {
            var label = Text(Bars[i].Label);
            var left = Math.Clamp(X(i) - label.Width / 2, 0, Math.Max(0, Bounds.Width - label.Width));
            if (left < lastLabel + 10) continue;
            context.DrawText(label, new Point(left, plot.Bottom + 6));
            lastLabel = left + label.Width;
        }
        var legendX = plot.Left;
        if (Bars.Any(bar => bar.Input.HasValue)) Legend("stats.tokens.input", inputBrush);
        if (Bars.Any(bar => bar.Output.HasValue)) Legend("stats.tokens.output", outputBrush);
        void Legend(string key, IBrush brush)
        {
            var label = Text(Loc.Get(key));
            var y = plot.Bottom + 24;
            if (ShowLines) context.DrawLine(new Pen(brush, 2, lineCap: PenLineCap.Round), new Point(legendX, y + 7), new Point(legendX + 10, y + 7));
            else context.FillRectangle(brush, new Rect(legendX, y + 3, 10, 8));
            context.DrawText(label, new Point(legendX + 15, y));
            legendX += 26 + label.Width;
        }
        if (HoverIndex is { } hover)
        {
            var bar = Bars[hover];
            var box = new HoverBox(this, bar.Range, HoverRows(bar), fontSize: 11);
            box.Draw(context, ChartHover.PlaceBox(box.Size, X(hover), new Rect(0, plot.Top, Bounds.Width, plot.Height), ShowLines ? 10 : half + 6));
        }
    }

    private void DrawSeries(DrawingContext context, Func<TokenBar, long?> read, IBrush brush, Func<int, double> x, Func<long, double> y)
    {
        var pen = new Pen(brush, 2, lineCap: PenLineCap.Round);
        Point? previous = null;
        for (var i = 0; i < Bars.Count; i++)
        {
            if (read(Bars[i]) is not { } value)
            {
                previous = null;
                continue;
            }

            var point = new Point(x(i), y(value));
            if (previous is { } from) context.DrawLine(pen, from, point);
            else if (i == Bars.Count - 1 || read(Bars[i + 1]) is null) context.DrawEllipse(brush, null, point, 2, 2);
            previous = point;
        }
    }

    private void DrawBars(DrawingContext context, Rect plot, double half, IBrush input, IBrush output, int? marked,
        Func<int, double> x, Func<long, double> y)
    {
        var selected = new Pen(ThemeBrushes.Get("TextBrush"), 1);
        for (var i = 0; i < Bars.Count; i++)
        {
            var bar = Bars[i];
            var left = x(i) - half;
            if (bar.Tokens > 0)
            {
                var height = Math.Max(1, plot.Bottom - y(bar.Tokens));
                var inputHeight = height * bar.Input.GetValueOrDefault() / bar.Tokens;
                var outputHeight = height - inputHeight;
                var bounds = new Rect(left, plot.Bottom - height, half * 2, height);
                if (inputHeight > 0) context.FillRectangle(input, new Rect(left, plot.Bottom - inputHeight, bounds.Width, inputHeight));
                if (outputHeight > 0) context.FillRectangle(output, new Rect(left, bounds.Top, bounds.Width, outputHeight));
                if (i == marked) context.DrawRectangle(null, selected, bounds);
            }
            else if (bar.HasReading)
                context.FillRectangle(bar.Input.HasValue ? input : output, new Rect(left, plot.Bottom - 1, half * 2, 1));
        }
    }

    private static List<HoverRow> HoverRows(TokenBar bar)
    {
        var rows = new List<HoverRow>(3);
        if (bar.Input is { } input) rows.Add(new(Loc.Get("stats.tokens.input"), ChartHover.Tokens(input), ThemeBrushes.Get(InputBrush)));
        if (bar.Output is { } output) rows.Add(new(Loc.Get("stats.tokens.output"), ChartHover.Tokens(output), ThemeBrushes.Get(OutputBrush)));
        if (rows.Count == 2) rows.Add(new(Loc.Get("stats.tokens.total"), ChartHover.Tokens(bar.Tokens)));
        if (rows.Count == 0) rows.Add(new("", ChartHover.NoReading));
        return rows;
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
