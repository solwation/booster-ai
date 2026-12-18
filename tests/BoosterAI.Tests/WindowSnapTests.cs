using System.Text.Json;
using Avalonia;
using BoosterAI;
using Xunit;

/// <summary>#643: the snapped main window's pure placement logic; the Win32 reads and the drag hook only run on Windows.</summary>
public class WindowSnapTests
{
    private static readonly ScreenArea Main = new(0, 0, 1920, 1080, 0, 0, 1920, 1040, 1.0, true);
    private static readonly ScreenArea Second = new(1920, 0, 2560, 1440, 1920, 0, 2560, 1400, 1.5);
    // Taskbar on top: the working area starts 40 px below the monitor.
    private static readonly ScreenArea TopTaskbar = new(0, 0, 1920, 1080, 0, 40, 1920, 1040, 1.0, true);

    // A left half on Main: the visible frame fills x 0..960 and the full working height; the outer frame has 7 px invisible borders.
    private static readonly WindowSnap LeftHalf = new(Main, 0, 0, 960, 1040, -7, 0, 960, 1040);

    [Theory]
    [InlineData(0, 0, 960, 1040, "Left")]
    [InlineData(960, 0, 960, 1040, "Right")]
    [InlineData(0, 0, 960, 520, "TopLeft")]
    [InlineData(960, 0, 960, 520, "TopRight")]
    [InlineData(0, 520, 960, 520, "BottomLeft")]
    [InlineData(960, 520, 960, 520, "BottomRight")]
    [InlineData(640, 0, 640, 1040, "Column")] // a Snap layout's middle third, or vertical maximize
    [InlineData(0, 0, 1920, 520, "Top")]
    [InlineData(0, 0, 1920, 1040, "None")] // fills it all: not a zone
    [InlineData(200, 100, 1200, 700, "None")]
    [InlineData(0, 100, 1200, 700, "None")] // touching one edge only
    [InlineData(1, 1, 959, 1038, "Left")] // within the tolerance
    public void ClassifiesZonesFromTheWorkingArea(int x, int y, int width, int height, string zone) =>
        Assert.Equal(Enum.Parse<SnapZone>(zone), WindowSnap.Classify(new PixelRect(x, y, width, height), Main));

    [Fact]
    public void ZonesFollowTheWorkingAreaNotTheMonitor()
    {
        Assert.Equal(SnapZone.Left, WindowSnap.Classify(new PixelRect(0, 40, 960, 1040), TopTaskbar));
        Assert.Equal(SnapZone.None, WindowSnap.Classify(new PixelRect(0, 0, 960, 1040), TopTaskbar));
    }

    [Fact]
    public void WindowsOwnArrangedAnswerDecidesWhenKnown()
    {
        var visible = new PixelRect(0, 0, 960, 1040);
        var outer = new PixelRect(-7, 0, 974, 1047);
        var restore = new PixelRect(300, 200, 1214, 707);
        Assert.True(WindowSnap.IsSnapped(true, outer, outer, new PixelRect(200, 100, 1200, 700), Main));
        Assert.False(WindowSnap.IsSnapped(false, outer, restore, visible, Main));
        // Without the API: a zone plus a restore rectangle that differs from the window.
        Assert.True(WindowSnap.IsSnapped(null, outer, restore, visible, Main));
        // An ordinary window placed in a corner by hand has its restore rectangle where it is.
        Assert.False(WindowSnap.IsSnapped(null, outer, outer, visible, Main));
        // A moved window with a different restore rectangle that covers no zone is not snapped.
        Assert.False(WindowSnap.IsSnapped(null, new PixelRect(193, 100, 1214, 707), restore, new PixelRect(200, 100, 1200, 700), Main));
    }

    [Fact]
    public void RestoreRectangleConvertsFromWorkspaceCoordinates()
    {
        Assert.Equal(new PixelRect(300, 240, 1214, 707), WindowSnap.FromWorkspace(new PixelRect(300, 200, 1214, 707), TopTaskbar));
        Assert.Equal(new PixelRect(300, 200, 1214, 707), WindowSnap.FromWorkspace(new PixelRect(300, 200, 1214, 707), Main));
    }

    [Fact]
    public void NormalClientSizeComesFromTheRestoreRectangle()
    {
        // 14 px of invisible side borders and 7 px at the bottom on the current window, at 100 %.
        var client = WindowSnap.NormalClient(new PixelRect(300, 200, 1214, 707), new PixelRect(-7, 0, 974, 1047), new Size(960, 1040), 1, 1);
        Assert.Equal(new Size(1200, 700), client);
        // A restore rectangle on a 150 % screen scales the borders too.
        var scaled = WindowSnap.NormalClient(new PixelRect(2000, 100, 1821, 1060), new PixelRect(-7, 0, 974, 1047), new Size(960, 1040), 1, 1.5);
        Assert.Equal(1200, scaled.Width, 3);
        Assert.Equal(700, scaled.Height, 0); // within a physical pixel
    }

    [Fact]
    public void UnchangedScreenGetsTheExactSavedSnap()
    {
        var target = WindowSnap.Decide(LeftHalf, [Main, Second], 900, 380);
        Assert.Equal(new SnapTarget(-7, 0, 960, 1040, new PixelRect(0, 0, 960, 1040)), target);
    }

    [Fact]
    public void MissingScreenDropsTheSnap()
    {
        var onSecond = new WindowSnap(Second, 3200, 0, 1280, 1400, 3190, 0, 853.3, 933.3);
        Assert.Null(WindowSnap.Decide(onSecond, [Main], 900, 380));
        Assert.Null(WindowSnap.Decide(LeftHalf, [], 900, 380));
    }

    [Fact]
    public void ChangedWorkingAreaKeepsTheZoneShare()
    {
        // The taskbar grew from 40 to 80 px: the left half still fills the new working height.
        var taller = Main with { WorkHeight = 1000 };
        var target = WindowSnap.Decide(LeftHalf, [taller], 900, 380)!.Value;
        Assert.Equal(new PixelRect(0, 0, 960, 1000), target.Visible);
        Assert.Equal(SnapZone.Left, WindowSnap.Classify(target.Visible, taller));
        Assert.Equal((-7, 0), (target.X, target.Y));
        Assert.Equal(960, target.Width, 3);
        Assert.Equal(1000, target.Height, 3);
    }

    [Fact]
    public void ChangedScalingScalesBordersAndClientSize()
    {
        var right = new WindowSnap(Main, 960, 0, 960, 1040, 953, 0, 960, 1040);
        var scaled = Main with { Scaling = 1.25 };
        var target = WindowSnap.Decide(right, [scaled], 300, 380)!.Value;
        Assert.Equal(new PixelRect(960, 0, 960, 1040), target.Visible);
        Assert.Equal(960 - 9, target.X); // 7 px border at 125 %
        Assert.Equal(960 / 1.25, target.Width, 3);
        // A minimum size larger than the zone wins, as Windows' own snap would honour it.
        Assert.Equal(900, WindowSnap.Decide(right, [scaled], 900, 380)!.Value.Width);
    }

    [Theory]
    [InlineData(487)] // grabbed in the middle: stays centred under the cursor
    [InlineData(0)]
    [InlineData(974)]
    [InlineData(2000)] // outside the frame: clamped to its edge
    public void DraggingLooseReleasesToTheNormalSizeUnderTheCursor(int grabX)
    {
        // The snapped outer frame was 974 px wide; the cursor is now at (600, 60), grabbed 15 px down the title bar.
        var cursor = new PixelPoint(600, 60);
        var rect = WindowSnap.Release(cursor, new PixelPoint(grabX, 15), 974, 1214, 707);
        Assert.Equal((1214, 707, 45), (rect.Width, rect.Height, rect.Y));
        Assert.InRange(cursor.X - rect.X, 0, 1214);
        Assert.Equal(Math.Round(Math.Min(grabX, 974) / 974.0, 2), Math.Round((cursor.X - rect.X) / 1214.0, 2));
    }

    [Fact]
    public void SnapRoundTripsAndOldFilesHaveNone()
    {
        var old = JsonSerializer.Deserialize("""{"Width":1280,"Height":740,"X":100,"Y":50}""", MainWindowSizeJson.Default.MainWindowSize)!;
        Assert.Null(old.Snap);
        var snapped = new MainWindowSize(1200, 700, false, 300, 200, Main, Snap: LeftHalf);
        var json = JsonSerializer.Serialize(snapped, MainWindowSizeJson.Default.MainWindowSize);
        Assert.DoesNotContain("Zone", json);
        Assert.Equal(snapped, JsonSerializer.Deserialize(json, MainWindowSizeJson.Default.MainWindowSize));
        // The normal placement beside the snap is unchanged by it.
        Assert.Equal(new WindowPlacement(300, 200, 1200, 700, false), WindowPlacement.Decide(snapped, [Main], 900, 380));
    }
}
