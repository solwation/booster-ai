using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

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

    /// <summary>Opt-in (#354): a vertical line follows the pointer with a box of each curve's value at that time. Off in the popup.</summary>
    public static readonly StyledProperty<bool> ShowHoverProperty = AvaloniaProperty.Register<UsageChart, bool>(nameof(ShowHover));

    public bool ShowHover
    {
        get => GetValue(ShowHoverProperty);
        set => SetValue(ShowHoverProperty, value);
    }

    private DateTimeOffset? _hover;

    /// <summary>The time the hover line stands at, or null when hidden.</summary>
    public DateTimeOffset? HoverAt => _hover;

    static UsageChart()
    {
        AffectsRender<UsageChart>(DataProperty, ShowHoverProperty);
        FocusableProperty.OverrideDefaultValue<UsageChart>(false);
    }

    /// <summary>Puts the hover line at a fraction (0 to 1) of the time range; null hides it. Used by the keyboard, tests and screenshots.</summary>
    public void SetHover(double? fraction)
    {
        _hover = fraction is { } f && Data is { } d && ShowHover ? d.From + d.Span * Math.Clamp(f, 0, 1) : null;
        InvalidateVisual();
    }

    private Rect Plot => new(AxisWidth, 7, Math.Max(10, Bounds.Width - AxisWidth - 4), Math.Max(10, Bounds.Height - TimeHeight - LegendHeight - 7));

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!ShowHover || Data is not { } d || d.Span <= TimeSpan.Zero) return;
        var plot = Plot;
        var x = e.GetPosition(this).X;
        _hover = x < plot.Left || x > plot.Right ? null : d.From + d.Span * ((x - plot.Left) / plot.Width);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = null;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (ShowHover) Focus();
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        if (!IsPointerOver) { _hover = null; InvalidateVisual(); }
    }

    /// <summary>Left and Right move the line by 1 % of the range (10 % with Shift), Home and End to the edges, Escape hides it (#354).</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!ShowHover || Data is not { } d || d.Span <= TimeSpan.Zero) return;
        var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.1 : 0.01;
        var current = _hover is { } h ? (h - d.From) / d.Span : 1.0;
        switch (e.Key)
        {
            case Key.Left: SetHover(current - step); break;
            case Key.Right: SetHover(current + step); break;
            case Key.Home: SetHover(0); break;
            case Key.End: SetHover(1); break;
            case Key.Escape: SetHover(null); break;
            default: return;
        }
        e.Handled = true;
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
        if (change.Property == ShowHoverProperty) Focusable = ShowHover;
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width, 96 + TimeHeight + LegendHeight);

    public override void Render(DrawingContext context)
    {
        if (Data is not { } data || data.Span <= TimeSpan.Zero) return;
        var muted = ThemeBrushes.Get("MutedBrush");
        var grid = new Pen(ThemeBrushes.Get("BorderBrush"), 1);
        var plot = Plot;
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

        if (ShowHover && _hover is { } at) DrawHover(context, data, plot, at, X);
    }

    /// <summary>
    /// The hover line and its box (#354): the time, each curve's value in force then (a step, see <see cref="UsageChartModel.ValueAt"/>)
    /// in the curve's colour, and a note for a window reset or a tab start within a few pixels. The box flips to the line's other
    /// side and moves up or down so it stays inside the chart.
    /// </summary>
    private void DrawHover(DrawingContext context, UsageChartData data, Rect plot, DateTimeOffset at, Func<DateTimeOffset, double> X)
    {
        var x = Math.Round(X(at)) + 0.5;
        context.DrawLine(new Pen(ThemeBrushes.Get("TextBrush"), 1), new Point(x, plot.Top), new Point(x, plot.Bottom));
        var fg = ThemeBrushes.Get("TextBrush");
        var muted = ThemeBrushes.Get("MutedBrush");
        var tolerance = data.Span * (6 / plot.Width);
        var rows = new List<(IBrush Brush, FormattedText Label, FormattedText Value)>();
        var notes = new List<FormattedText>();
        foreach (var line in data.Lines)
        {
            var brush = ThemeBrushes.Get(BrushKey(line.Kind));
            var value = UsageChartModel.ValueAt(line.Points, at);
            rows.Add((brush, Text(line.Label, fg), Text(value is { } v ? Loc.Format("account.limit.chip", Loc.Number(v, "0.#")) : "–", brush)));
            if (UsageChartModel.Nearest(UsageChartModel.ResetTimes(line.Points), at, tolerance) is { } reset)
                notes.Add(Text(Loc.Format("usage.hover.reset", line.Label, Clock(reset)), muted));
        }
        if (UsageChartModel.Nearest(data.Starts, at, tolerance) is { } start)
            notes.Add(Text(Loc.Format("usage.hover.start", Clock(start)), muted));
        var title = Text(Stamp(at), fg);

        const double pad = 6, gap = 10, swatch = 12;
        var labelWidth = rows.Count == 0 ? 0 : rows.Max(r => r.Label.Width);
        var valueWidth = rows.Count == 0 ? 0 : rows.Max(r => r.Value.Width);
        var width = Math.Max(Math.Max(title.Width, notes.Count == 0 ? 0 : notes.Max(n => n.Width)), swatch + 4 + labelWidth + gap + valueWidth) + 2 * pad;
        var rowHeight = title.Height + 2;
        var height = 2 * pad + rowHeight * (1 + rows.Count + notes.Count);
        width = Math.Min(width, Bounds.Width);
        var left = x + 10 + width <= Bounds.Width ? x + 10 : x - 10 - width;
        left = Math.Clamp(left, 0, Math.Max(0, Bounds.Width - width));
        var top = Math.Clamp(plot.Top + 4, 0, Math.Max(0, Bounds.Height - height));
        var box = new Rect(left, top, width, height);
        context.DrawRectangle(ThemeBrushes.Get("SurfaceStrongBrush"), new Pen(ThemeBrushes.Get("BorderBrush"), 1), box, 4, 4);
        var y = box.Top + pad;
        context.DrawText(title, new Point(box.Left + pad, y));
        y += rowHeight;
        foreach (var (brush, label, value) in rows)
        {
            context.DrawLine(new Pen(brush, 2, lineCap: PenLineCap.Round), new Point(box.Left + pad, y + label.Height / 2), new Point(box.Left + pad + swatch, y + label.Height / 2));
            context.DrawText(label, new Point(box.Left + pad + swatch + 4, y));
            context.DrawText(value, new Point(box.Right - pad - value.Width, y));
            y += rowHeight;
        }
        foreach (var note in notes)
        {
            context.DrawText(note, new Point(box.Left + pad, y));
            y += rowHeight;
        }
    }

    private static string Clock(DateTimeOffset t) => t.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"mån 30 · 14:05": the day with its date and the clock, local time.</summary>
    public static string Stamp(DateTimeOffset t)
    {
        var local = t.ToLocalTime();
        var day = Loc.Get("time.day." + (int)local.DayOfWeek);
        day = day.Length > 3 ? day[..3] : day;
        return day + " " + local.Day.ToString(CultureInfo.InvariantCulture) + " · " + Clock(t);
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
