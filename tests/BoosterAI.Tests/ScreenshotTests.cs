using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public class ScreenshotTests
{
    [Fact]
    public void ParseReadsTabOption()
    {
        var shot = Screenshot.Parse(["--screenshot", "out.png", "--window", "settings", "--tab", "appearance"]);
        Assert.NotNull(shot);
        Assert.Equal("appearance", shot.Tab);
        Assert.Equal("settings", shot.Window);
    }

    [Fact]
    public void ParseReadsFakeRename()
    {
        Assert.Null(Screenshot.Parse(["--screenshot", "out.png"])!.FakeRename);
        Assert.Equal(0, Screenshot.Parse(["--screenshot", "out.png", "--fake-rename"])!.FakeRename);
        Assert.Equal(2, Screenshot.Parse(["--screenshot", "out.png", "--fake-rename", "2"])!.FakeRename);
    }

    [Fact]
    public void ParseReadsFakeUsageViewAndImpliesTheHistory()
    {
        var plain = Screenshot.Parse(["--screenshot", "out.png"])!;
        Assert.Null(plain.FakeUsageView);
        Assert.False(plain.FakeUsageHistory);
        var shot = Screenshot.Parse(["--screenshot", "out.png", "--fake-usage-view"])!;
        Assert.Equal(0, shot.FakeUsageView);
        Assert.True(shot.FakeUsageHistory); // #350: the view's chart needs the invented history
        Assert.Equal(1, Screenshot.Parse(["--screenshot", "out.png", "--fake-usage-view", "1"])!.FakeUsageView);
        Assert.Null(plain.FakeChartHover);
        Assert.Equal(0.25, Screenshot.Parse(["--screenshot", "out.png", "--fake-usage-view", "--fake-chart-hover", "0.25"])!.FakeChartHover);
    }

    [Fact]
    public void ParseReadsNewSubtabAndRowMenu()
    {
        var plain = Screenshot.Parse(["--screenshot", "out.png"])!;
        Assert.False(plain.FakeNewSubTab);
        Assert.Null(plain.FakeRowMenu);
        var shot = Screenshot.Parse(["--screenshot", "out.png", "--fake-new-subtab", "--fake-row-menu"])!;
        Assert.True(shot.FakeNewSubTab);
        Assert.Equal(-1, shot.FakeRowMenu); // The new subtab's row, or the first row.
        Assert.Equal(2, Screenshot.Parse(["--screenshot", "out.png", "--fake-row-menu", "2"])!.FakeRowMenu);
    }

    [Fact]
    public void ParseDefaultsTabToNull()
    {
        var shot = Screenshot.Parse(["--screenshot", "out.png", "--window", "settings"]);
        Assert.NotNull(shot);
        Assert.Null(shot.Tab);
    }

    [Fact]
    public void WindowNamesMatchDocsAndDocComment()
    {
        var names = string.Join("|", Screenshot.Windows.Keys);
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "docs", "DEVELOPMENT.md"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        Assert.Contains("[--window " + names + "]", File.ReadAllText(Path.Combine(root, "docs", "DEVELOPMENT.md")));
        Assert.Contains("[--window " + names + "]", File.ReadAllText(Path.Combine(root, "src", "BoosterAI", "Screenshot.cs")));
    }

    [Fact]
    public void WindowNamesListEveryNameOnce()
    {
        Assert.EndsWith(" or uninstall", Screenshot.WindowNames);
        foreach (var name in Screenshot.Windows.Keys) Assert.Contains(name, Screenshot.WindowNames);
    }
}
