using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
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
public sealed class UsageChart : TimeHoverChart
{
    public static readonly StyledProperty<UsageChartData?> DataProperty = AvaloniaProperty.Register<UsageChart, UsageChartData?>(nameof(Data));

    public UsageChartData? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    /// <summary>Opt-in (#354): a vertical line follows the pointer with a dot on each curve and a box of each curve's value at that time.</summary>
    public static readonly StyledProperty<bool> ShowHoverProperty = AvaloniaProperty.Register<UsageChart, bool>(nameof(ShowHover));

    public bool ShowHover
    {
        get => GetValue(ShowHoverProperty);
        set => SetValue(ShowHoverProperty, value);
    }

    public static readonly StyledProperty<bool> ShowSeriesLegendProperty =
        AvaloniaProperty.Register<UsageChart, bool>(nameof(ShowSeriesLegend), true);

    public bool ShowSeriesLegend { get => GetValue(ShowSeriesLegendProperty); set => SetValue(ShowSeriesLegendProperty, value); }

    public static readonly DirectProperty<UsageChart, string> HoverTextProperty =
        AvaloniaProperty.RegisterDirect<UsageChart, string>(nameof(HoverText), chart => chart.HoverText);

    private DateTimeOffset? _hover;
    private string _hoverText = "";
    private ChartAutomationPeer? _peer;

    /// <summary>The time the hover line stands at, or null when hidden.</summary>
    public DateTimeOffset? HoverAt => _hover;

    /// <summary>The hover's readout (#479): the time and each curve's value, empty when hidden; automation announces it.</summary>
    public string HoverText => _hoverText;

    static UsageChart()
    {
        AffectsMeasure<UsageChart>(DataProperty, ShowSeriesLegendProperty);
        AffectsRender<UsageChart>(DataProperty, ShowHoverProperty, ShowSeriesLegendProperty);
        FocusableProperty.OverrideDefaultValue<UsageChart>(false);
        AutomationProperties.LiveSettingProperty.OverrideDefaultValue<UsageChart>(AutomationLiveSetting.Polite);
    }

    /// <summary>Puts the hover line at a fraction (0 to 1) of the time range; null hides it. Used by the keyboard, tests and screenshots.</summary>
    public void SetHover(double? fraction) =>
        Hover(fraction is { } f && Data is { } d && ShowHover ? d.From + d.Span * Math.Clamp(f, 0, 1) : null);

    internal override void ClearLocalHover()
    {
        if (_hover is not null) Hover(null);
    }

    private void Hover(DateTimeOffset? at)
    {
        _hover = at;
        SetAndRaise(HoverTextProperty, ref _hoverText, at is { } t && Data is { } d ? Readout(d, t, Plot.Width) : "");
        _peer?.Announce();
        PublishHoverTime(at);
        InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => _peer = new ChartAutomationPeer(this, () => _hoverText);

    private Rect Plot => new(AxisWidth, 7, Math.Max(10, Bounds.Width - AxisWidth - 4),
        Math.Max(10, Bounds.Height - TimeHeight - LegendHeight * (Data is { } data ? LegendRows(data, Bounds.Width) : 1) - 7));

    private static double LegendLine(UsageLine line) => line.Dash % 3 == 0 ? 12 : 18;

    /// <summary>Where each legend entry goes (a null line is the tab start marker): left to right, on a new row when it would not fit.</summary>
    private List<(UsageLine? Line, double X, int Row)> LegendLayout(UsageChartData data, double availableWidth)
    {
        var result = new List<(UsageLine?, double, int)>();
        double x = AxisWidth, right = Math.Max(AxisWidth + 40, availableWidth - 4);
        var row = 0;
        void Place(UsageLine? line, double width)
        {
            if (x > AxisWidth && x + width > right) { row++; x = AxisWidth; }
            result.Add((line, x, row));
            x += width + 12;
        }
        foreach (var line in ShowSeriesLegend ? data.Lines : [])
            Place(line, LegendLine(line) + 4 + Text(line.Label, Brushes.Black).Width);
        if (data.Starts.Count > 0) Place(null, 10 + Text(Loc.Get("usage.legend.start"), Brushes.Black).Width);
        return result;
    }

    private int LegendRows(UsageChartData data, double width) => Math.Max(1, LegendLayout(data, width).Select(e => e.Row + 1).DefaultIfEmpty(1).Max());

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!ShowHover || Data is not { } d || d.Span <= TimeSpan.Zero) return;
        var plot = Plot;
        var x = e.GetPosition(this).X;
        Hover(x < plot.Left || x > plot.Right ? null : d.From + d.Span * ((x - plot.Left) / plot.Width));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hover is not null) Hover(null);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        // In the status popup's hover preview (a tooltip, #479) a click must not pull the keyboard focus into the passing popup.
        if (ShowHover && this.FindAncestorOfType<ToolTip>() is null) Focus();
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        if (!IsPointerOver && _hover is not null) Hover(null);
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

    /// <summary>#725: the dash pattern of a line (<see cref="UsageLine.Dash"/>); null draws it solid.</summary>
    private static DashStyle? DashOf(UsageLine line) => (line.Dash % 3) switch
    {
        1 => new DashStyle([3, 2], 0),
        2 => new DashStyle([0.1, 2.5], 0),
        _ => null,
    };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ThemeVariantScope.ActualThemeVariantProperty) InvalidateVisual();
        if (change.Property == ShowHoverProperty) Focusable = ShowHover;
        if (change.Property == ShowHoverProperty && !ShowHover) ClearLocalHover();
        if (change.Property == DataProperty && _hover is { } at)
            Hover(ShowHover && Data is { } data && data.From <= at && at <= data.To ? at : null);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width;
        var rows = Data is { } data ? LegendRows(data, width) : 1;
        return new Size(width, 96 + TimeHeight + LegendHeight * rows);
    }

    public override void Render(DrawingContext context)
    {
        if (ShowHover) base.Render(context);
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
            var pen = new Pen(ThemeBrushes.Get(BrushKey(line.Kind)), line.Kind == UsageKind.Session ? 2 : 1.5, DashOf(line), lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round);
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(new Point(X(line.Points[0].At), Y(line.Points[0].Used)), false);
                foreach (var p in line.Points.Skip(1)) g.LineTo(new Point(X(p.At), Y(p.Used)));
                g.EndFigure(false);
            }
            context.DrawGeometry(null, pen, geometry);
        }

        // Legend: a short line per window, then the start marker; it wraps onto more rows when the chart is narrow (#725).
        var top = Bounds.Height - LegendHeight * LegendRows(data, Bounds.Width);
        foreach (var (line, lx, row) in LegendLayout(data, Bounds.Width))
        {
            var ly = top + LegendHeight * row + LegendHeight / 2;
            if (line is null)
            {
                context.DrawLine(startPen, new Point(lx + 4.5, ly - 6), new Point(lx + 4.5, ly + 6));
                var start = Text(Loc.Get("usage.legend.start"), muted);
                context.DrawText(start, new Point(lx + 10, ly - start.Height / 2));
                continue;
            }
            var length = LegendLine(line);
            context.DrawLine(new Pen(ThemeBrushes.Get(BrushKey(line.Kind)), 2, DashOf(line), lineCap: PenLineCap.Round), new Point(lx, ly), new Point(lx + length, ly));
            var label = Text(line.Label, muted);
            label.MaxTextWidth = Math.Max(1, Bounds.Width - lx - length - 8);
            label.MaxLineCount = 1;
            label.Trimming = TextTrimming.CharacterEllipsis;
            context.DrawText(label, new Point(lx + length + 4, ly - label.Height / 2));
        }

        if (ShowHover && (_hover ?? LinkedHoverAt) is { } at) DrawHover(context, data, plot, at, X, Y, _hover.HasValue);
    }

    internal DateTimeOffset? LinkedHoverAt => ShowHover && LinkedTime is { } at && Data is { } data
        && data.From <= at && at <= data.To && data.Lines.Any(line => LinkedValueAt(line, at) is not null) ? at : null;

    internal static double? LinkedValueAt(UsageLine line, DateTimeOffset at) =>
        line.Points is { Count: > 0 } points && at <= points[^1].At ? UsageChartModel.ValueAt(points, at) : null;

    /// <summary>
    /// The hover line and its box (#354): the time, each curve's value in force then (a step, see <see cref="UsageChartModel.ValueAt"/>)
    /// in the curve's colour with a dot on the curve (#479), and a note for a window reset or a tab start within a few pixels. The box
    /// flips to the line's other side and moves so it stays inside the chart (<see cref="ChartHover.PlaceBox"/>).
    /// </summary>
    private void DrawHover(DrawingContext context, UsageChartData data, Rect plot, DateTimeOffset at, Func<DateTimeOffset, double> X, Func<double, double> Y, bool source)
    {
        var x = X(at);
        HoverBox.Line(context, x, plot.Top, plot.Bottom);
        foreach (var line in data.Lines.Reverse())
            if ((source ? UsageChartModel.ValueAt(line.Points, at) : LinkedValueAt(line, at)) is { } v) HoverBox.Dot(context, ThemeBrushes.Get(BrushKey(line.Kind)), new Point(Math.Round(x) + 0.5, Y(v)));
        if (!source) return;
        var box = new HoverBox(this, Stamp(at), HoverRows(data, at), HoverNotes(data, at, plot.Width), LabelSize);
        box.Draw(context, ChartHover.PlaceBox(box.Size, x, new Rect(0, plot.Top + 4, Bounds.Width, Math.Max(0, Bounds.Height - plot.Top - 4)), 10));
    }

    private static List<HoverRow> HoverRows(UsageChartData data, DateTimeOffset at) => data.Lines.Select(line => new HoverRow(line.Label,
        UsageChartModel.ValueAt(line.Points, at) is { } v ? ChartHover.Percent(v) : "–", ThemeBrushes.Get(BrushKey(line.Kind)))).ToList();

    private static List<string> HoverNotes(UsageChartData data, DateTimeOffset at, double plotWidth)
    {
        var tolerance = data.Span * (6 / Math.Max(1, plotWidth));
        var notes = new List<string>();
        foreach (var line in data.Lines)
            if (UsageChartModel.Nearest(UsageChartModel.ResetTimes(line.Points), at, tolerance) is { } reset)
                notes.Add(Loc.Format("usage.hover.reset", line.Label, Clock(reset)));
        if (UsageChartModel.Nearest(data.Starts, at, tolerance) is { } start)
            notes.Add(Loc.Format("usage.hover.start", Clock(start)));
        return notes;
    }

    /// <summary>The readout of a time for automation (#479): the time, then each curve's value, then the notes.</summary>
    public static string Readout(UsageChartData data, DateTimeOffset at, double plotWidth = 400) =>
        string.Join(" · ", new[] { ChartHover.Readout(Stamp(at), HoverRows(data, at).Select(r => (r.Label, r.Value))) }.Concat(HoverNotes(data, at, plotWidth)));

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
