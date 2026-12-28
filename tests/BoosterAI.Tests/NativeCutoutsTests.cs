using Avalonia;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#783: which part of a native page's window a notice or card over it leaves out.</summary>
public sealed class NativeCutoutsTests
{
    private static readonly Rect Page = new(100, 50, 400, 300);

    [Theory]
    // Inside, over the right and bottom edges, over the corner above, and covering everything.
    [InlineData(300, 250, 100, 50, 1.0, 200, 200, 100, 50)]
    [InlineData(450, 300, 200, 200, 1.0, 350, 250, 50, 50)]
    [InlineData(0, 0, 150, 60, 1.0, 0, 0, 50, 10)]
    [InlineData(0, 0, 900, 900, 1.0, 0, 0, 400, 300)]
    // Screen scaling, rounded outwards: no line of the page is left over the card's edge.
    [InlineData(300, 250, 100, 50, 1.5, 300, 300, 150, 75)]
    [InlineData(300.3, 250.3, 100.2, 50.2, 1.25, 250, 250, 126, 64)]
    public void AHoleIsTheCoveredPartInTheWindowsOwnPixels(double x, double y, double width, double height, double scaling, int left, int top, int w, int h) =>
        Assert.Equal([new PixelRect(left, top, w, h)], NativeCutouts.Holes(Page, [new Rect(x, y, width, height)], scaling));

    [Fact]
    public void OnlyWhatOverlapsGetsAHole()
    {
        Assert.Empty(NativeCutouts.Holes(Page, [], 1));
        Assert.Empty(NativeCutouts.Holes(Page, [new Rect(100, 0, 400, 50), new Rect(500, 50, 10, 10), new Rect(200, 100, 0, 0)], 1.5));
        Assert.Equal(2, NativeCutouts.Holes(Page, [new Rect(100, 0, 400, 60), new Rect(0, 0, 10, 10), new Rect(450, 300, 90, 90)], 1).Count);
    }
}
