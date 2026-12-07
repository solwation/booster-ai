using Avalonia;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// Terminal view multi-pane layouts (#399): catalogue, minimum size math (80×18 cells + chrome), automatic shrink/grow
/// fallback without overwriting the saved preference, config persistence and multi-instance config merge.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalLayoutTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termlayout").FullName;
    private readonly string _language = Loc.Language;

    public TerminalLayoutTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    [Fact]
    public void AllSixLayoutsAreDefinedWithValidNonOverlappingSlots()
    {
        Assert.Equal(
            [TerminalLayout.SingleId, TerminalLayout.SplitHId, TerminalLayout.SplitVId, TerminalLayout.ThreeId, TerminalLayout.Grid2x2Id, TerminalLayout.Grid3x2Id],
            TerminalLayout.All.Select(l => l.Id).ToArray());
        Assert.Equal([1, 2, 2, 3, 4, 6], TerminalLayout.All.Select(l => l.PaneCount).ToArray());

        foreach (var layout in TerminalLayout.All)
        {
            var covered = new bool[layout.Columns, layout.Rows];
            foreach (var slot in layout.Slots)
            {
                Assert.True(slot.Column >= 0 && slot.Column + slot.ColumnSpan <= layout.Columns);
                Assert.True(slot.Row >= 0 && slot.Row + slot.RowSpan <= layout.Rows);
                for (var c = slot.Column; c < slot.Column + slot.ColumnSpan; c++)
                    for (var r = slot.Row; r < slot.Row + slot.RowSpan; r++)
                    {
                        Assert.False(covered[c, r], $"{layout.Id} overlaps at ({c},{r})");
                        covered[c, r] = true;
                    }
            }
            for (var c = 0; c < layout.Columns; c++)
                for (var r = 0; r < layout.Rows; r++)
                    Assert.True(covered[c, r], $"{layout.Id} leaves gap at ({c},{r})");
        }

        // Three-pane layout: left pane spans 2 rows, right column has 2 stacked panes.
        Assert.Equal(new TerminalPaneSlot(0, 0, 1, 2), TerminalLayout.Three.Slots[0]);
        Assert.Equal(new TerminalPaneSlot(1, 0, 1, 1), TerminalLayout.Three.Slots[1]);
        Assert.Equal(new TerminalPaneSlot(1, 1, 1, 1), TerminalLayout.Three.Slots[2]);
    }

    [Theory]
    [InlineData(null, "single")]
    [InlineData("", "single")]
    [InlineData("unknown", "single")]
    [InlineData("SINGLE", "single")]
    [InlineData(" split-h ", "split-h")]
    [InlineData("split-v", "split-v")]
    [InlineData("three", "three")]
    [InlineData("grid-2x2", "grid-2x2")]
    [InlineData("grid-3x2", "grid-3x2")]
    public void NormalizeMapsValidIdsAndFallsBackToSingle(string? raw, string expected) =>
        Assert.Equal(expected, TerminalLayout.Normalize(raw));

    [Fact]
    public void SingleAlwaysFitsAndMultiPaneFitsOnlyAboveMinimumCellArea()
    {
        const double cellW = 7.8, cellH = 18.0;
        Assert.True(TerminalLayout.Fits(TerminalLayout.Single, new Size(0, 0), cellW, cellH));
        Assert.True(TerminalLayout.Fits(TerminalLayout.Single, new Size(300, 200), cellW, cellH));

        // Default 1100x560 window -> TerminalView area ~1044x518: only single fits.
        var small = new Size(1044, 518);
        Assert.True(TerminalLayout.Fits(TerminalLayout.Single, small, cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.SplitH, small, cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.SplitV, small, cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.Three, small, cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.Grid2x2, small, cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.Grid3x2, small, cellW, cellH));

        // 1440x820 window -> view ~1384x778: split-h fits, 2-row layouts do not.
        var mediumWide = new Size(1384, 778);
        Assert.True(TerminalLayout.Fits(TerminalLayout.SplitH, mediumWide, cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.Grid2x2, mediumWide, cellW, cellH));

        // 1500x960 window -> view ~1444x918: 1..4 panes fit, 3x2 does not.
        var large = new Size(1444, 918);
        Assert.True(TerminalLayout.Fits(TerminalLayout.SplitH, large, cellW, cellH));
        Assert.True(TerminalLayout.Fits(TerminalLayout.SplitV, large, cellW, cellH));
        Assert.True(TerminalLayout.Fits(TerminalLayout.Three, large, cellW, cellH));
        Assert.True(TerminalLayout.Fits(TerminalLayout.Grid2x2, large, cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.Grid3x2, large, cellW, cellH));

        // 2040x960 window -> view ~1984x918: all 6 layouts fit.
        var ultrawide = new Size(1984, 918);
        Assert.All(TerminalLayout.All, l => Assert.True(TerminalLayout.Fits(l, ultrawide, cellW, cellH), l.Id));
    }

    [Fact]
    public void ResolveFallsBackToLargestFittingLayoutAndRestoresWhenWindowGrows()
    {
        const double cellW = 7.8, cellH = 18.0;
        // Preferred 6 panes -> shrinks 6 -> 4 -> 2 (wide) -> 1, then grows back to 6.
        Assert.Equal(TerminalLayout.Grid3x2Id, TerminalLayout.Resolve(TerminalLayout.Grid3x2Id, new Size(2000, 920), cellW, cellH).Id);
        Assert.Equal(TerminalLayout.Grid2x2Id, TerminalLayout.Resolve(TerminalLayout.Grid3x2Id, new Size(1440, 920), cellW, cellH).Id);
        Assert.Equal(TerminalLayout.SplitHId, TerminalLayout.Resolve(TerminalLayout.Grid3x2Id, new Size(1400, 600), cellW, cellH).Id);
        Assert.Equal(TerminalLayout.SplitVId, TerminalLayout.Resolve(TerminalLayout.Grid3x2Id, new Size(900, 920), cellW, cellH).Id);
        Assert.Equal(TerminalLayout.SingleId, TerminalLayout.Resolve(TerminalLayout.Grid3x2Id, new Size(900, 500), cellW, cellH).Id);
        // Growing back restores the saved 3x2 preference.
        Assert.Equal(TerminalLayout.Grid3x2Id, TerminalLayout.Resolve(TerminalLayout.Grid3x2Id, new Size(2000, 920), cellW, cellH).Id);

        // Zooming out on a 1520x960 window to 75% yields ~1970x1238 logical area (fits 3x2); zooming in to 125% shrinks it to single.
        var zoomedOut = new Size(MainZoom.LayoutLength(1520, 0.75, 900) - TerminalLayout.WindowHorizontalPadding,
            MainZoom.LayoutLength(960, 0.75, 380) - TerminalLayout.WindowVerticalPadding);
        Assert.Equal(TerminalLayout.Grid3x2Id, TerminalLayout.Resolve(TerminalLayout.Grid3x2Id, zoomedOut, cellW, cellH).Id);
        var zoomedIn = new Size(MainZoom.LayoutLength(1520, 1.25, 900) - TerminalLayout.WindowHorizontalPadding,
            MainZoom.LayoutLength(960, 1.25, 380) - TerminalLayout.WindowVerticalPadding);
        Assert.Equal(TerminalLayout.SingleId, TerminalLayout.Resolve(TerminalLayout.Grid2x2Id, zoomedIn, cellW, cellH).Id);
    }

    [Fact]
    public void ConfigPersistsAndNormalizesTerminalLayoutAndMergesAcrossInstances()
    {
        var vm = new MainViewModel(new AppConfig());
        Assert.Equal(TerminalLayout.SingleId, vm.TerminalLayout);

        vm.TerminalLayout = "grid-2x2";
        Assert.Equal("grid-2x2", vm.TerminalLayout);
        Assert.Equal("grid-2x2", ConfigStore.Load().TerminalLayout);

        // Unknown values in a hand-edited file normalize cleanly to single.
        var parsed = ConfigStore.Parse("""{"TerminalLayout":"bogus"}""")!;
        Assert.Equal(TerminalLayout.SingleId, parsed.TerminalLayout);

        // Multi-instance merge takes another instance's change without clobbering.
        var baseline = new AppConfig { TerminalLayout = "single" };
        var mine = ConfigStore.Copy(baseline);
        var disk = new AppConfig { TerminalLayout = "split-h" };
        Assert.True(ConfigMerge.TakeOthers(mine, baseline, disk));
        Assert.Equal("split-h", mine.TerminalLayout);
    }

    [Fact]
    public void LayoutChoiceExplainsDisabledLayoutsAndMarksSavedPreferenceWhenAdapted()
    {
        Loc.Use("sv");
        var disabled = new TerminalLayoutChoice(TerminalLayout.Grid2x2, fits: false, isEffective: false, isPreferred: true, new Size(1352, 840));
        Assert.False(disabled.IsEnabled);
        Assert.True(disabled.IsSavedBadgeVisible);
        Assert.True(disabled.HasDisabledReason);
        Assert.Contains("1352", disabled.DisabledReason);
        Assert.Contains("840", disabled.DisabledReason);

        var active = new TerminalLayoutChoice(TerminalLayout.Single, fits: true, isEffective: true, isPreferred: false, default);
        Assert.True(active.IsEnabled);
        Assert.True(active.IsEffective);
        Assert.False(active.IsSavedBadgeVisible);
        Assert.False(active.HasDisabledReason);
    }
}
