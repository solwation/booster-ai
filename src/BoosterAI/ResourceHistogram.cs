using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>One bar per time interval with a measured peak; an empty interval leaves a gap.</summary>
public sealed class ResourceHistogram : Control
{
    public static readonly StyledProperty<ResourceHistogramData?> DataProperty =
        AvaloniaProperty.Register<ResourceHistogram, ResourceHistogramData?>(nameof(Data));

    public ResourceHistogramData? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }

    static ResourceHistogram() => AffectsRender<ResourceHistogram>(DataProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ThemeVariantScope.ActualThemeVariantProperty) InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Data is not { } data || Bounds.Width < 100 || Bounds.Height < 40) return;
        var muted = ThemeBrushes.Get("MutedBrush");
        var grid = new Pen(ThemeBrushes.Get("BorderBrush"), 1);
        var bar = ThemeBrushes.Get(data.BrushKey);
        var font = new Typeface(GetValue(Avalonia.Controls.Documents.TextElement.FontFamilyProperty));
        FormattedText Text(string text) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, font, 11, muted);
        var top = Text(Loc.Number(data.Scale, "0.#") + " " + data.Unit);
        var left = Math.Max(60, top.Width + 10);
        var plot = new Rect(left, 8, Math.Max(1, Bounds.Width - left - 4), Bounds.Height - 29);
        for (var i = 0; i <= 2; i++)
        {
            var y = plot.Top + plot.Height * i / 2;
            context.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = i == 0 ? top : Text(Loc.Number(data.Scale * (2 - i) / 2, "0.#"));
            context.DrawText(label, new Point(plot.Left - label.Width - 6, y - label.Height / 2));
        }

        var width = plot.Width / data.Peaks.Count;
        for (var i = 0; i < data.Peaks.Count; i++)
        {
            if (data.Peaks[i] is not { } peak) continue;
            // A measured zero leaves a baseline mark, while a missing interval has no mark.
            var height = Math.Max(2, plot.Height * peak / data.Scale);
            context.FillRectangle(bar, new Rect(plot.Left + width * i, plot.Bottom - height, width * 0.9, height));
        }

        var span = data.End - data.Start;
        var format = span.TotalMinutes <= 1 ? "HH:mm:ss" : "HH:mm";
        for (var i = 0; i <= 2; i++)
        {
            var time = data.Start + span * (i / 2.0);
            var label = Text(time.ToLocalTime().ToString(format, CultureInfo.InvariantCulture));
            var x = i == 0 ? plot.Left : i == 2 ? plot.Right - label.Width : plot.Center.X - label.Width / 2;
            if (i != 1 || plot.Width >= label.Width * 4)
                context.DrawText(label, new Point(x, plot.Bottom + 4));
        }
        if (!data.HasReadings)
        {
            var empty = Text(Loc.Get("resource.history.empty"));
            context.DrawText(empty, new Point(Math.Max(plot.Left, plot.Center.X - empty.Width / 2), plot.Center.Y - empty.Height / 2));
        }
    }
}
