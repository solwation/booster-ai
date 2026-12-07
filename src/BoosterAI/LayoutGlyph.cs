using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// Crisp miniature grid thumbnail icon for a <see cref="TerminalLayoutSpec"/> (#399): draws rounded cells matching the layout's
/// columns, rows and spans in the inherited text foreground colour (theme-aware and dimmed automatically when disabled).
/// </summary>
public sealed class LayoutGlyph : Control
{
    public static readonly StyledProperty<string?> LayoutIdProperty =
        AvaloniaProperty.Register<LayoutGlyph, string?>(nameof(LayoutId), TerminalLayout.SingleId);

    static LayoutGlyph()
    {
        AffectsRender<LayoutGlyph>(LayoutIdProperty, TextElement.ForegroundProperty, IsEnabledProperty);
    }

    public LayoutGlyph()
    {
        Width = 20;
        Height = 14;
        IsHitTestVisible = false;
    }

    public string? LayoutId
    {
        get => GetValue(LayoutIdProperty);
        set => SetValue(LayoutIdProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 2 || h <= 2) return;
        var spec = TerminalLayout.Get(LayoutId);
        if (TextElement.GetForeground(this) is not { } fg) return;
        var pen = new Pen(fg, 1.2);
        const double pad = 0.75;
        const double gap = 2.0;
        var innerW = Math.Max(1, w - pad * 2);
        var innerH = Math.Max(1, h - pad * 2);
        var cellW = (innerW - (spec.Columns - 1) * gap) / spec.Columns;
        var cellH = (innerH - (spec.Rows - 1) * gap) / spec.Rows;
        foreach (var slot in spec.Slots)
        {
            var x = pad + slot.Column * (cellW + gap);
            var y = pad + slot.Row * (cellH + gap);
            var rw = Math.Max(1, slot.ColumnSpan * cellW + (slot.ColumnSpan - 1) * gap);
            var rh = Math.Max(1, slot.RowSpan * cellH + (slot.RowSpan - 1) * gap);
            var rect = new RoundedRect(new Rect(x, y, rw, rh), 1.5);
            using (context.PushOpacity(0.16))
                context.DrawRectangle(fg, null, rect);
            context.DrawRectangle(null, pen, rect);
        }
    }
}
