using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// The usage chart (#349): an account's used share (0–100 %) over <see cref="UsageChartData.From"/>–<see cref="UsageChartData.To"/>,
/// one line per window, dashed vertical lines where a tab with the account started or restarted, the time axis below and a legend.
/// Drawn from the theme's tokens, so it follows light and dark theme; it takes any range, for the popup and the full-screen view (#350).
/// </summary>
public sealed class UsageChart : Control
{
    public static readonly StyledProperty<UsageChartData?> DataProperty = AvaloniaProperty.Register<UsageChart, UsageChartData?>(nameof(Data));

    public UsageChartData? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    static UsageChart()
    {
        AffectsRender<UsageChart>(DataProperty);
    }

    private const double AxisWidth = 42, TimeHeight = 16, LegendHeight = 18, LabelSize = 12;

    /// <summary>The brush token of each window's line: colours that stay apart for colour-blind readers too.</summary>
    public static string BrushKey(UsageKind kind) => kind switch
    {
        UsageKind.Session => "PrimaryFillBrush",
        UsageKind.Week => "ResourceMemoryBrush",
        UsageKind.Fable => "ResourceGpuBrush",
        _ => "ResourceCpuBrush",
    };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ThemeVariantScope.ActualThemeVariantProperty) InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width, 96 + TimeHeight + LegendHeight);

    public override void Render(DrawingContext context)
    {
        if (Data is not { } data || data.Span <= TimeSpan.Zero) return;
        var muted = ThemeBrushes.Get("MutedBrush");
        var grid = new Pen(ThemeBrushes.Get("BorderBrush"), 1);
        var plot = new Rect(AxisWidth, 7, Math.Max(10, Bounds.Width - AxisWidth - 4), Math.Max(10, Bounds.Height - TimeHeight - LegendHeight - 7));
        double X(DateTimeOffset t) => plot.Left + plot.Width * Math.Clamp((t - data.From).TotalSeconds / data.Span.TotalSeconds, 0, 1);
        double Y(double used) => plot.Bottom - plot.Height * Math.Clamp(used, 0, 100) / 100;

        // Grid at 0, 50 and 100 % with their labels.
        foreach (var level in new[] { 0, 50, 100 })
        {
            var y = Math.Round(Y(level)) + 0.5;
            context.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = Text(level == 0 ? "0" : Loc.Format("account.limit.chip", level), muted);
            context.DrawText(label, new Point(plot.Left - 6 - label.Width, y - label.Height / 2));
        }

        // Time ticks: clock times within a day, day names beyond, and "nu" at the right edge.
        var step = TickStep(data.Span);
        var first = Ceil(data.From, step);
        for (var t = first; t < data.To - step / 3; t += step)
        {
            var x = Math.Round(X(t)) + 0.5;
            context.DrawLine(new Pen(grid.Brush, 1, new DashStyle([1, 3], 0)), new Point(x, plot.Top), new Point(x, plot.Bottom));
            var label = Text(TickLabel(t, step), muted);
            if (x - label.Width / 2 >= plot.Left - 4) context.DrawText(label, new Point(x - label.Width / 2, plot.Bottom + 2));
        }
        var nowLabel = Text(Loc.Get("usage.now"), muted);
        context.DrawText(nowLabel, new Point(plot.Right - nowLabel.Width, plot.Bottom + 2));

        // Tab starts and restarts: dashed vertical lines behind the curves.
        var startPen = new Pen(ThemeBrushes.Get("FaintBrush"), 1, new DashStyle([3, 2], 0));
        foreach (var start in data.Starts)
        {
            var x = Math.Round(X(start)) + 0.5;
            context.DrawLine(startPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
        }

        // The curves, the 5 h window on top.
        foreach (var line in data.Lines.Reverse())
        {
            if (line.Points.Count == 0) continue;
            var pen = new Pen(ThemeBrushes.Get(BrushKey(line.Kind)), line.Kind == UsageKind.Session ? 2 : 1.5, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(new Point(X(line.Points[0].At), Y(line.Points[0].Used)), false);
                foreach (var p in line.Points.Skip(1)) g.LineTo(new Point(X(p.At), Y(p.Used)));
                g.EndFigure(false);
            }
            context.DrawGeometry(null, pen, geometry);
        }

        // Legend: a short line per window, then the start marker.
        var lx = plot.Left;
        var ly = Bounds.Height - LegendHeight / 2;
        foreach (var line in data.Lines)
        {
            context.DrawLine(new Pen(ThemeBrushes.Get(BrushKey(line.Kind)), 2, lineCap: PenLineCap.Round), new Point(lx, ly), new Point(lx + 12, ly));
            var label = Text(line.Label, muted);
            context.DrawText(label, new Point(lx + 16, ly - label.Height / 2));
            lx += 16 + label.Width + 12;
        }
        if (data.Starts.Count > 0)
        {
            context.DrawLine(startPen, new Point(lx + 4.5, ly - 6), new Point(lx + 4.5, ly + 6));
            var label = Text(Loc.Get("usage.legend.start"), muted);
            context.DrawText(label, new Point(lx + 10, ly - label.Height / 2));
        }
    }

    private FormattedText Text(string text, IBrush brush) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(GetValue(Avalonia.Controls.Documents.TextElement.FontFamilyProperty)), LabelSize, brush);

    /// <summary>The distance between time ticks for a range: about four to six ticks.</summary>
    public static TimeSpan TickStep(TimeSpan span) => span.TotalHours switch
    {
        <= 1 => TimeSpan.FromMinutes(15),
        <= 3 => TimeSpan.FromMinutes(30),
        <= 6 => TimeSpan.FromHours(1),
        <= 12 => TimeSpan.FromHours(3),
        <= 24 => TimeSpan.FromHours(6),
        <= 24 * 7 => TimeSpan.FromDays(1),
        _ => TimeSpan.FromDays(2), // the detail view's 14 days (#350)
    };

    /// <summary>The first tick at or after <paramref name="t"/> on the local clock (midnight for day steps).</summary>
    private static DateTimeOffset Ceil(DateTimeOffset t, TimeSpan step)
    {
        var local = t.ToLocalTime();
        var day = new DateTimeOffset(local.Date, local.Offset);
        var n = Math.Ceiling((local - day).TotalSeconds / step.TotalSeconds);
        return day.AddSeconds(n * step.TotalSeconds);
    }

    private static string TickLabel(DateTimeOffset t, TimeSpan step)
    {
        var local = t.ToLocalTime();
        if (step < TimeSpan.FromDays(1)) return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        var day = Loc.Get("time.day." + (int)local.DayOfWeek);
        day = day.Length > 3 ? day[..3] : day;
        // Beyond a week a day name repeats: add the day of the month ("mån 12").
        return step > TimeSpan.FromDays(1) ? day + " " + local.Day.ToString(CultureInfo.InvariantCulture) : day;
    }
}
