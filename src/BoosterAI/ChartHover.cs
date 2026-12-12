using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// The hover logic every graph of the usage and performance views shares (#479): which data point a pointer position or a key
/// press means, where the value box goes so it stays inside the graph, and how the values read with their units in sv and en.
/// Pure functions, so tests check them without a window.
/// </summary>
public static class ChartHover
{
    /// <summary>
    /// The bar under <paramref name="x"/> when <paramref name="count"/> equal bars fill <paramref name="left"/> to
    /// <paramref name="left"/> + <paramref name="width"/>; the right edge belongs to the last bar, outside is null.
    /// </summary>
    public static int? BucketAt(double x, double left, double width, int count)
    {
        if (count <= 0 || width <= 0 || double.IsNaN(x) || x < left || x > left + width) return null;
        return Math.Min(count - 1, (int)((x - left) / width * count));
    }

    /// <summary>The position inside the selected time bucket; keyboard navigation uses its midpoint.</summary>
    internal static double BucketFraction(Point? pointer, Rect plot, int index, int count) =>
        pointer is { } p && plot.Width > 0 ? Math.Clamp((p.X - plot.Left) / (plot.Width / count) - index, 0, 1) : 0.5;

    /// <summary>
    /// The reading nearest <paramref name="x"/> on a line whose <paramref name="count"/> readings end at <paramref name="right"/>
    /// with <paramref name="step"/> between them (the sparkline, newest at the right). Right of the newest is the newest; more than
    /// half a step left of the oldest is null, since nothing was measured there.
    /// </summary>
    public static int? NearestAt(double x, double right, double step, int count)
    {
        if (count <= 0 || step <= 0 || double.IsNaN(x)) return null;
        var back = Math.Max(0, (int)Math.Round((right - x) / step, MidpointRounding.AwayFromZero));
        return back > count - 1 ? null : count - 1 - back;
    }

    /// <summary>The point at <paramref name="fraction"/> (0 to 1) of <paramref name="count"/> points: keyboard-free screenshots and tests.</summary>
    public static int? IndexOfFraction(double fraction, int count) =>
        count <= 0 || double.IsNaN(fraction) ? null : (int)Math.Round(Math.Clamp(fraction, 0, 1) * (count - 1));

    /// <summary>
    /// The keyboard of every graph, as <see cref="UsageChart"/> has it (#354): Left and Right one point (Shift: a tenth of the
    /// points), Home and End the edges, Escape hides. From nothing shown, an arrow starts at the newest point. Returns whether the key
    /// is a hover key; <paramref name="next"/> is then the new point, null to hide.
    /// </summary>
    public static bool KeyStep(Key key, KeyModifiers modifiers, int? current, int count, out int? next)
    {
        next = current;
        if (count <= 0)
        {
            next = null;
            return key == Key.Escape && current is not null;
        }
        var step = modifiers.HasFlag(KeyModifiers.Shift) ? Math.Max(1, count / 10) : 1;
        switch (key)
        {
            case Key.Left: next = current is { } l ? Math.Max(0, l - step) : count - 1; return true;
            case Key.Right: next = current is { } r ? Math.Min(count - 1, r + step) : count - 1; return true;
            case Key.Home: next = 0; return true;
            case Key.End: next = count - 1; return true;
            case Key.Escape: next = null; return current is not null;
            default: return false;
        }
    }

    /// <summary>
    /// Where a value box of <paramref name="size"/> goes beside a marker at <paramref name="x"/>: right of it when it fits, else left,
    /// then moved so it stays inside <paramref name="area"/> (at its top), also at the edges and when the area is narrower.
    /// </summary>
    public static Rect PlaceBox(Size size, double x, Rect area, double gap = 8)
    {
        var left = x + gap + size.Width <= area.Right ? x + gap : x - gap - size.Width;
        left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - size.Width));
        var top = Math.Clamp(area.Top, area.Top, Math.Max(area.Top, area.Bottom - size.Height));
        return new Rect(left, top, Math.Min(size.Width, area.Width), size.Height);
    }

    /// <summary>A percentage in the UI language: "37 %" in Swedish, "37%" in English.</summary>
    public static string Percent(double percent, string format = "0.#") => Loc.Format("chart.value.percent", Loc.Number(percent, format));

    /// <summary>A measured value with its unit; "%" reads as <see cref="Percent"/>, other units (GiB) after a space.</summary>
    public static string Measure(double value, string unit) => unit == "%"
        ? Percent(value, value >= 10 ? "0" : "0.#")
        : Loc.Format("chart.value.unit", Loc.Number(value, value >= 10 ? "0.#" : "0.0#"), unit);

    /// <summary>A token count with its unit and thousands separators: "12 345 tokens".</summary>
    public static string Tokens(long tokens) => Loc.Format("chart.value.tokens", AccountStatisticsViewModel.FormatTokens(tokens));

    /// <summary>What an empty point shows: no reading there, never 0.</summary>
    public static string NoReading => Loc.Get("chart.value.none");

    /// <summary>A local clock time with seconds, for the live readings.</summary>
    public static string Clock(DateTime utc) => utc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>An interval of local clock times, "14:05:10–14:05:20" (minutes only when both are on whole minutes).</summary>
    public static string Interval(DateTime startUtc, DateTime endUtc)
    {
        var whole = startUtc.Second == 0 && endUtc.Second == 0;
        string F(DateTime t) => t.ToLocalTime().ToString(whole ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture);
        return Loc.Format("chart.interval", F(startUtc), F(endUtc));
    }

    /// <summary>The text a screen reader gets: the title, then each label with its value.</summary>
    public static string Readout(string title, IEnumerable<(string Label, string Value)> rows) =>
        string.Join(" · ", new[] { title }.Concat(rows.Select(r => r.Label.Length == 0 ? r.Value : r.Label + " " + r.Value)).Where(s => s.Length > 0));
}

/// <summary>One row of a value box: a swatch in the series' colour (null: none), its label and the value.</summary>
public sealed record HoverRow(string Label, string Value, IBrush? Swatch = null);

/// <summary>
/// The value box beside a graph's marker (#354, #479), in the theme's tokens: a title (the time or interval), one row per series with
/// its colour, and notes. Each graph measures it, places it with <see cref="ChartHover.PlaceBox"/> and draws it.
/// </summary>
public sealed class HoverBox
{
    private const double Pad = 6, Gap = 10, Swatch = 12;
    private readonly FormattedText _title;
    private readonly List<(IBrush? Brush, FormattedText Label, FormattedText Value)> _rows = [];
    private readonly List<FormattedText> _notes = [];
    private readonly double _pad;

    public HoverBox(Control owner, string title, IEnumerable<HoverRow> rows, IEnumerable<string>? notes = null, double fontSize = 12, bool compact = false)
    {
        var font = new Typeface(owner.GetValue(Avalonia.Controls.Documents.TextElement.FontFamilyProperty));
        FormattedText Text(string text, IBrush brush) => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, font, fontSize, brush);
        var fg = ThemeBrushes.Get("TextBrush");
        _pad = compact ? 3 : Pad;
        _title = Text(title, fg);
        foreach (var row in rows) _rows.Add((row.Swatch, Text(row.Label, fg), Text(row.Value, row.Swatch ?? fg)));
        foreach (var note in notes ?? []) _notes.Add(Text(note, ThemeBrushes.Get("MutedBrush")));
    }

    private double RowHeight => _title.Height + 2;

    public Size Size
    {
        get
        {
            var labels = _rows.Count == 0 ? 0 : _rows.Max(r => (r.Brush is null ? 0 : Swatch + 4) + r.Label.Width);
            var values = _rows.Count == 0 ? 0 : _rows.Max(r => r.Value.Width);
            var width = Math.Max(Math.Max(_title.Width, _notes.Count == 0 ? 0 : _notes.Max(n => n.Width)),
                labels + (labels > 0 ? Gap : 0) + values) + 2 * _pad;
            return new Size(width, 2 * _pad + RowHeight * (1 + _rows.Count + _notes.Count) - 2);
        }
    }

    public void Draw(DrawingContext context, Rect box)
    {
        context.DrawRectangle(ThemeBrushes.Get("SurfaceStrongBrush"), new Pen(ThemeBrushes.Get("BorderBrush"), 1), box, 4, 4);
        using var clip = context.PushClip(box);
        var y = box.Top + _pad;
        context.DrawText(_title, new Point(box.Left + _pad, y));
        y += RowHeight;
        foreach (var (brush, label, value) in _rows)
        {
            var x = box.Left + _pad;
            if (brush is not null)
            {
                context.DrawLine(new Pen(brush, 2, lineCap: PenLineCap.Round), new Point(x, y + label.Height / 2), new Point(x + Swatch, y + label.Height / 2));
                x += Swatch + 4;
            }
            context.DrawText(label, new Point(x, y));
            context.DrawText(value, new Point(box.Right - _pad - value.Width, y));
            y += RowHeight;
        }
        foreach (var note in _notes)
        {
            context.DrawText(note, new Point(box.Left + _pad, y));
            y += RowHeight;
        }
    }

    /// <summary>The marker's dot on a curve: filled in the series' colour with a ring in the surface colour so it reads on the line.</summary>
    public static void Dot(DrawingContext context, IBrush brush, Point at, double radius = 3.5) =>
        context.DrawEllipse(brush, new Pen(ThemeBrushes.Get("SurfaceBrush"), 1.5), at, radius, radius);

    /// <summary>The marker's vertical line through the hovered position.</summary>
    public static void Line(DrawingContext context, double x, double top, double bottom) =>
        context.DrawLine(new Pen(ThemeBrushes.Get("TextBrush"), 1), new Point(Math.Round(x) + 0.5, top), new Point(Math.Round(x) + 0.5, bottom));
}

/// <summary>
/// A graph's automation peer (#479): while a position is shown, its name carries the readout ("CPU: 14:05:32 · 37 %") and a change is
/// raised as a name change, which a polite live region (the graphs' default <see cref="AutomationProperties.LiveSettingProperty"/>)
/// announces; the help text says how to use the graph.
/// </summary>
internal sealed class ChartAutomationPeer(Control owner, Func<string> readout) : ControlAutomationPeer(owner)
{
    private string? _last;

    protected override string? GetNameCore()
    {
        var name = base.GetNameCore();
        var text = readout();
        return text.Length == 0 ? name : string.IsNullOrEmpty(name) ? text : Loc.Format("chart.hover.readout", name, text);
    }

    protected override string? GetHelpTextCore() => base.GetHelpTextCore() is { Length: > 0 } help ? help : Loc.Get("chart.hover.help");

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

    protected override bool IsContentElementCore() => true;

    public void Announce()
    {
        var name = GetNameCore();
        if (name == _last) return;
        RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, _last, name);
        _last = name;
    }
}

/// <summary>
/// A graph of discrete points (bars or readings) with the shared hover (#479): the pointer, a click or the keyboard picks a point,
/// <see cref="HoverIndex"/> holds it, the subclass draws the marker and value box, and <see cref="HoverText"/> is the readout for
/// automation. The marker goes when the pointer leaves, unless the graph has the keyboard focus and the pointer was not over it.
/// </summary>
public abstract class IndexedHoverChart : TimeHoverChart
{
    public static readonly DirectProperty<IndexedHoverChart, string> HoverTextProperty =
        AvaloniaProperty.RegisterDirect<IndexedHoverChart, string>(nameof(HoverText), chart => chart.HoverText);

    private int? _hover;
    private string _hoverText = "";
    private Point? _pointer;
    private ChartAutomationPeer? _peer;

    static IndexedHoverChart()
    {
        FocusableProperty.OverrideDefaultValue<IndexedHoverChart>(true);
        AutomationProperties.LiveSettingProperty.OverrideDefaultValue<IndexedHoverChart>(AutomationLiveSetting.Polite);
    }

    /// <summary>The point shown, or null.</summary>
    public int? HoverIndex => _hover;

    /// <summary>The shown point's readout (time and values with units), empty when nothing is shown.</summary>
    public string HoverText => _hoverText;

    /// <summary>How many points the graph has.</summary>
    protected abstract int PointCount { get; }

    /// <summary>The point under a position in the control, null outside the data.</summary>
    protected abstract int? IndexAt(Point position);

    /// <summary>The readout of a point, for <see cref="HoverText"/>.</summary>
    protected abstract string Readout(int index);

    /// <summary>Shows the point at <paramref name="fraction"/> (0 to 1) of the points; null hides. For tests and screenshots.</summary>
    public void SetHover(double? fraction) => Hover(fraction is { } f ? ChartHover.IndexOfFraction(f, PointCount) : null);

    protected virtual DateTimeOffset? TimeAt(int index, Point? pointer) => null;

    internal override void ClearLocalHover()
    {
        _pointer = null;
        if (_hover is not null) Hover(null);
    }

    protected void Hover(int? index, Point? pointer = null)
    {
        if (index is { } i && (i < 0 || i >= PointCount)) index = null;
        _hover = index;
        SetAndRaise(HoverTextProperty, ref _hoverText, index is { } j ? Readout(j) : "");
        OnHoverChanged();
        _peer?.Announce();
        PublishHoverTime(index is { } timeIndex ? TimeAt(timeIndex, pointer) : null);
        InvalidateVisual();
    }

    protected virtual void OnHoverChanged() { }

    /// <summary>After new data: under the pointer, the point now there; otherwise the same point, if it still exists.</summary>
    protected void RefreshHover()
    {
        if (_pointer is { } p && IsPointerOver) Hover(IndexAt(p), p);
        else Hover(_hover is { } i && i < PointCount ? i : null);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointer = e.GetPosition(this);
        var index = IndexAt(_pointer.Value);
        if (index != _hover) Hover(index, _pointer);
        else if (index is { } i) PublishHoverTime(TimeAt(i, _pointer));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointer = null;
        Hover(null);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus(NavigationMethod.Pointer);
        _pointer = e.GetPosition(this);
        Hover(IndexAt(_pointer.Value), _pointer);
    }

    protected override void OnGotFocus(GotFocusEventArgs e)
    {
        base.OnGotFocus(e);
        // A keyboard user lands on the newest point, so the graph says something at once.
        if (e.NavigationMethod != NavigationMethod.Pointer && _hover is null && PointCount > 0) Hover(PointCount - 1);
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        if (!IsPointerOver) Hover(null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !ChartHover.KeyStep(e.Key, e.KeyModifiers, _hover, PointCount, out var next)) return;
        Hover(next);
        e.Handled = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ThemeVariantScope.ActualThemeVariantProperty) InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => _peer = new ChartAutomationPeer(this, () => _hoverText);
}
