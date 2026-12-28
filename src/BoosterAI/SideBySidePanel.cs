using Avalonia;
using Avalonia.Controls;

namespace BoosterAI;

/// <summary>Two cards of equal width and height beside each other, or under each other when either would be narrower than <see cref="MinItemWidth"/> (#786).</summary>
public sealed class SideBySidePanel : Panel
{
    public const double MinItemWidth = 340;
    /// <summary>The room between the two.</summary>
    public double Gap { get; set; } = 14;

    internal static bool Beside(int count, double width, double gap = 14) => count == 2 && width >= 2 * MinItemWidth + gap;

    protected override Size MeasureOverride(Size availableSize)
    {
        var cards = Children.Where(c => c.IsVisible).ToList();
        var beside = Beside(cards.Count, availableSize.Width, Gap);
        var width = beside ? (availableSize.Width - Gap) / 2 : availableSize.Width;
        foreach (var card in cards) card.Measure(new Size(width, double.PositiveInfinity));
        if (cards.Count == 0) return default;
        return new Size(double.IsInfinity(availableSize.Width) ? cards.Max(c => c.DesiredSize.Width) : availableSize.Width,
            beside ? cards.Max(c => c.DesiredSize.Height) : cards.Sum(c => c.DesiredSize.Height) + Gap * (cards.Count - 1));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var cards = Children.Where(c => c.IsVisible).ToList();
        if (Beside(cards.Count, finalSize.Width, Gap))
        {
            var width = (finalSize.Width - Gap) / 2;
            cards[0].Arrange(new Rect(0, 0, width, finalSize.Height));
            cards[1].Arrange(new Rect(width + Gap, 0, width, finalSize.Height));
            return finalSize;
        }
        double y = 0;
        foreach (var card in cards)
        {
            card.Arrange(new Rect(0, y, finalSize.Width, card.DesiredSize.Height));
            y += card.DesiredSize.Height + Gap;
        }
        return finalSize;
    }
}
