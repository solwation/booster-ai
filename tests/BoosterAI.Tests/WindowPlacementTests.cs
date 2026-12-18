using System.Text.Json;
using BoosterAI;
using Xunit;

public class WindowPlacementTests
{
    private static readonly ScreenArea Main = new(0, 0, 1920, 1080, 0, 0, 1920, 1040, 1.0, true);
    private static readonly ScreenArea Second = new(1920, 0, 2560, 1440, 1920, 0, 2560, 1400, 1.5);

    private static WindowPlacement Decide(MainWindowSize s, params ScreenArea[] screens) =>
        WindowPlacement.Decide(s, screens, 900, 380);

    [Fact]
    public void SameScreenKeepsPositionAndSize()
    {
        var p = Decide(new(1200, 700, false, 2100, 200, Second), Main, Second);
        Assert.Equal(new WindowPlacement(2100, 200, 1200, 700, false), p);
    }

    [Fact]
    public void SnappedRectangleIsKeptEvenWithInvisibleBorders()
    {
        // A left-snapped frame starts 7 px left of the screen and extends 7 px below the work area.
        var p = Decide(new(960, 1030, false, -7, 0, Main), Main);
        Assert.Equal(-7, p.X);
        Assert.Equal(0, p.Y);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingScreenFallsBackToCenteredOnPrimary(bool fullScreen)
    {
        var p = Decide(new(1200, 700, true, 2100, 200, Second, FullScreen: fullScreen), Main);
        Assert.Equal(new WindowPlacement(360, 170, 1200, 700, true), p);
    }

    [Fact]
    public void PartlyOffScreenIsPulledIn()
    {
        var p = Decide(new(1200, 700, false, 1500, -300, Main), Main);
        Assert.Equal(1920 - 1200, p.X);
        Assert.Equal(0, p.Y);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangedScalingScalesOffsetAndFitsSize(bool fullScreen)
    {
        var was = Second with { Scaling = 1.0 };
        var p = Decide(new(1200, 700, false, 2020, 100, was, FullScreen: fullScreen), Main, Second);
        Assert.Equal(1920 + 150, p.X);
        Assert.Equal(150, p.Y);
        // 3000 DIP at 1.5x would not fit the 2560 px work area.
        Assert.Equal(2560 / 1.5, Decide(new(3000, 700, false, 1920, 0, Second), Main, Second).Width, 3);
    }

    [Fact]
    public void OldStateWithoutPositionKeepsOsPositionAndClampsSize()
    {
        var p = Decide(new(5000, 700), Main);
        Assert.Null(p.X);
        Assert.Null(p.Y);
        Assert.Equal(1920, p.Width);
    }

    [Fact]
    public void OldFileLoadsAndMinimizedAtCloseKeepsLastPlacement()
    {
        var old = JsonSerializer.Deserialize("{\"Width\":1280,\"Height\":740,\"Maximized\":true}", MainWindowSizeJson.Default.MainWindowSize)!;
        Assert.Null(old.Screen);
        Assert.True(old.Maximized);
        var placed = old.AtPosition(100, 50, Main);
        Assert.Equal(placed, placed.Observe(160, 160, normal: false, maximized: false)); // minimized
        Assert.Equal(placed, placed.AtPosition(-32000, -32000, null));
        var json = JsonSerializer.Serialize(placed, MainWindowSizeJson.Default.MainWindowSize);
        Assert.Equal(placed, JsonSerializer.Deserialize(json, MainWindowSizeJson.Default.MainWindowSize));
    }
}
