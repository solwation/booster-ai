using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// Crisp miniature grid thumbnail icon for a <see cref="TerminalLayoutSpec"/> (#399): draws rounded cells matching the layout's
/// columns, rows and spans (portrait-screen layouts in an upright frame, #435) in the inherited text foreground colour (theme-aware and dimmed automatically when disabled).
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
        const double pad = 0.75;
        // Dense grids (3+ rows or columns, #435) use a tighter gap and a thinner outline so every cell stays visible.
        var gap = Math.Max(spec.Columns, spec.Rows) >= 3 ? 1.5 : 2.0;
        // Portrait-screen layouts draw in a narrower, upright frame centred in the glyph so they read as portrait.
        var frameW = spec.Portrait ? Math.Min(w, Math.Round(h * 1.05)) : w;
        var left = (w - frameW) / 2 + pad;
        var innerW = Math.Max(1, frameW - pad * 2);
        var innerH = Math.Max(1, h - pad * 2);
        var cellW = (innerW - (spec.Columns - 1) * gap) / spec.Columns;
        var cellH = (innerH - (spec.Rows - 1) * gap) / spec.Rows;
        var pen = new Pen(fg, Math.Clamp(Math.Min(cellW, cellH) / 2.5, 0.8, 1.2));
        foreach (var slot in spec.Slots)
        {
            var x = left + slot.Column * (cellW + gap);
            var y = pad + slot.Row * (cellH + gap);
            var rw = Math.Max(1, slot.ColumnSpan * cellW + (slot.ColumnSpan - 1) * gap);
            var rh = Math.Max(1, slot.RowSpan * cellH + (slot.RowSpan - 1) * gap);
            var rect = new RoundedRect(new Rect(x, y, rw, rh), Math.Min(1.5, Math.Min(rw, rh) / 3));
            using (context.PushOpacity(0.16))
                context.DrawRectangle(fg, null, rect);
            context.DrawRectangle(null, pen, rect);
        }
    }
}
