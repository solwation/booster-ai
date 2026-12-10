using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>Token totals for consecutive time buckets. Arrow keys, Home and End inspect the same buckets as the pointer.</summary>
public sealed class TokenHistogram : Control
{
    public static readonly StyledProperty<IReadOnlyList<TokenBar>> BarsProperty =
        AvaloniaProperty.Register<TokenHistogram, IReadOnlyList<TokenBar>>(nameof(Bars), Array.Empty<TokenBar>());
    public static readonly DirectProperty<TokenHistogram, string> SelectionProperty =
        AvaloniaProperty.RegisterDirect<TokenHistogram, string>(nameof(Selection), chart => chart.Selection);

    private int _selected = -1;
    private string _selection = "";
    public IReadOnlyList<TokenBar> Bars { get => GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    public string Selection => _selection;

    static TokenHistogram() => AffectsRender<TokenHistogram>(BarsProperty);

    private Rect Plot => new(64, 10, Math.Max(0, Bounds.Width - 72), Math.Max(0, Bounds.Height - 34));

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BarsProperty) Select(-1);
        if (change.Property == ThemeVariantScope.ActualThemeVariantProperty) InvalidateVisual();
    }

    private void Select(int index)
    {
        _selected = index;
        SetAndRaise(SelectionProperty, ref _selection, index >= 0 && index < Bars.Count ? Bars[index].Summary : Loc.Get("stats.chart.hint"));
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        SelectAt(e.GetPosition(this));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus(NavigationMethod.Pointer);
        SelectAt(e.GetPosition(this));
    }

    private void SelectAt(Point point)
    {
        var plot = Plot;
        if (point.Y < plot.Top || point.Y > plot.Bottom || point.X < plot.Left || point.X >= plot.Right || plot.Width <= 0) return;
        Select((int)((point.X - plot.Left) / plot.Width * Bars.Count));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!IsFocused) Select(-1);
    }

    protected override void OnGotFocus(GotFocusEventArgs e)
    {
        base.OnGotFocus(e);
        if (_selected < 0 && Bars.Count > 0) Select(Bars.Count - 1);
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        if (!IsPointerOver) Select(-1);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || Bars.Count == 0) return;
        var index = e.Key switch
        {
            Key.Left => Math.Max(0, _selected - 1),
            Key.Right => Math.Min(Bars.Count - 1, _selected + 1),
            Key.Home => 0,
            Key.End => Bars.Count - 1,
            _ => -1,
        };
        if (index < 0) return;
        Select(index);
        e.Handled = true;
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
            if (i == _selected)
                context.DrawLine(new Pen(muted, 1, new DashStyle([2, 3], 0)), new Point(center, plot.Top), new Point(center, plot.Bottom));
            if (height > 0)
                context.DrawRectangle(i == _selected ? selectedBrush : barBrush, null, new Rect(center - half, plot.Bottom - height, half * 2, height), 2, 2);
            var label = Text(Bars[i].Label);
            var left = Math.Clamp(center - label.Width / 2, 0, Math.Max(0, Bounds.Width - label.Width));
            if (left < lastLabel + 10) continue;
            context.DrawText(label, new Point(left, plot.Bottom + 6));
            lastLabel = left + label.Width;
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
