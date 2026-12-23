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
    public void AllLayoutsAreDefinedWithValidNonOverlappingSlots()
    {
        Assert.Equal(
            [TerminalLayout.SingleId, TerminalLayout.SplitHId, TerminalLayout.SplitVId, TerminalLayout.ThreeId, TerminalLayout.Grid2x2Id, TerminalLayout.Grid3x2Id,
             TerminalLayout.Stack3Id, TerminalLayout.Stack4Id, TerminalLayout.Grid2x3Id, TerminalLayout.Grid2x4Id],
            TerminalLayout.All.Select(l => l.Id).ToArray());
        Assert.Equal([1, 2, 2, 3, 4, 6, 3, 4, 6, 8], TerminalLayout.All.Select(l => l.PaneCount).ToArray());
        // The portrait-screen group (#435) comes last, together, in the menu.
        Assert.Equal([TerminalLayout.Stack3Id, TerminalLayout.Stack4Id, TerminalLayout.Grid2x3Id, TerminalLayout.Grid2x4Id],
            TerminalLayout.All.SkipWhile(l => !l.Portrait).Select(l => l.Id).ToArray());
        Assert.All(TerminalLayout.All.SkipWhile(l => !l.Portrait), l => Assert.True(l.Portrait));
        Assert.Equal((1, 3), (TerminalLayout.Stack3.Columns, TerminalLayout.Stack3.Rows));
        Assert.Equal((1, 4), (TerminalLayout.Stack4.Columns, TerminalLayout.Stack4.Rows));
        Assert.Equal((2, 3), (TerminalLayout.Grid2x3.Columns, TerminalLayout.Grid2x3.Rows));
        Assert.Equal((2, 4), (TerminalLayout.Grid2x4.Columns, TerminalLayout.Grid2x4.Rows));
        // Every layout has a Swedish and an English label of its own.
        foreach (var lang in new[] { "sv", "en" })
        {
            Loc.Use(lang);
            var labels = TerminalLayout.All.Select(l => l.Label).ToList();
            Assert.All(labels, l => Assert.DoesNotContain("terminal.layout", l));
            Assert.Equal(labels.Count, labels.Distinct().Count());
        }
        Loc.Use("sv");
        Assert.Equal("4 ovanför varandra", TerminalLayout.Stack4.Label);
        Assert.Equal("8 rutor (2×4)", TerminalLayout.Grid2x4.Label);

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
    [InlineData("stack-3", "stack-3")]
    [InlineData("Stack-4", "stack-4")]
    [InlineData("grid-2x3", "grid-2x3")]
    [InlineData("grid-2x4", "grid-2x4")]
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

        // 2040x960 window -> view ~1984x918: all 6 general layouts fit (the portrait ones are too tall, #435).
        var ultrawide = new Size(1984, 918);
        Assert.All(TerminalLayout.All.Where(l => !l.Portrait), l => Assert.True(TerminalLayout.Fits(l, ultrawide, cellW, cellH), l.Id));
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
    public void PortraitLayoutsNeedTheSameMinimumPerPaneAndFitOnlyTallWindows()
    {
        const double cellW = 7.8, cellH = 18.0;
        // Per pane: ceil(80 * 7.8 + 20) = 644 px wide, ceil(18 * 18 + 56) = 380 px tall; 8 px between panes, 42 px outer chrome.
        Assert.Equal(new Size(644, 42 + 3 * 380 + 2 * 8), TerminalLayout.MinViewSize(TerminalLayout.Stack3, cellW, cellH));
        Assert.Equal(new Size(644, 42 + 4 * 380 + 3 * 8), TerminalLayout.MinViewSize(TerminalLayout.Stack4, cellW, cellH));
        Assert.Equal(new Size(2 * 644 + 8, 42 + 3 * 380 + 2 * 8), TerminalLayout.MinViewSize(TerminalLayout.Grid2x3, cellW, cellH));
        Assert.Equal(new Size(2 * 644 + 8, 42 + 4 * 380 + 3 * 8), TerminalLayout.MinViewSize(TerminalLayout.Grid2x4, cellW, cellH));
        Assert.Equal(new Size(2 * 644 + 8 + TerminalLayout.WindowHorizontalPadding, 42 + 4 * 380 + 3 * 8 + TerminalLayout.WindowVerticalPadding),
            TerminalLayout.MinWindowSize(TerminalLayout.Grid2x4, cellW, cellH));

        // A landscape 1984x918 view fits all general layouts but no portrait layout.
        var wide = new Size(1984, 918);
        Assert.All(TerminalLayout.All.Where(l => l.Portrait), l => Assert.False(TerminalLayout.Fits(l, wide, cellW, cellH), l.Id));

        // A portrait 1024x1880 view (a 1080x1920 screen on its side): 3 and 4 stacked fit, the two-column ones do not.
        var portrait = new Size(1024, 1880);
        Assert.True(TerminalLayout.Fits(TerminalLayout.Stack3, portrait, cellW, cellH));
        Assert.True(TerminalLayout.Fits(TerminalLayout.Stack4, portrait, cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.Grid2x3, portrait, cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.Grid2x4, portrait, cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.SplitH, portrait, cellW, cellH));

        // A portrait 1384x2480 view (a 1440x2560 screen on its side): every portrait layout fits; one pixel short of 2x4 does not.
        var tall = new Size(1384, 2480);
        Assert.All(TerminalLayout.All.Where(l => l.Portrait), l => Assert.True(TerminalLayout.Fits(l, tall, cellW, cellH), l.Id));
        var min = TerminalLayout.MinViewSize(TerminalLayout.Grid2x4, cellW, cellH);
        Assert.False(TerminalLayout.Fits(TerminalLayout.Grid2x4, new Size(min.Width, min.Height - 1), cellW, cellH));
        Assert.False(TerminalLayout.Fits(TerminalLayout.Grid2x4, new Size(min.Width - 1, min.Height), cellW, cellH));
    }

    [Fact]
    public void FallbackOrderPrefersSamePaneCountThenOrientationAndKeepsTheOriginalChains()
    {
        string[] Order(TerminalLayoutSpec l) => TerminalLayout.FallbackOrder(l).Select(x => x.Id).ToArray();
        // The original chains (#399) are kept, with the portrait layouts slotted in by pane count.
        Assert.Equal(["grid-2x3", "grid-2x2", "stack-4", "three", "stack-3", "split-h", "split-v", "single"], Order(TerminalLayout.Grid3x2));
        Assert.Equal(["stack-4", "three", "stack-3", "split-h", "split-v", "single"], Order(TerminalLayout.Grid2x2));
        Assert.Equal(["stack-3", "split-h", "split-v", "single"], Order(TerminalLayout.Three));
        Assert.Equal(["split-h", "single"], Order(TerminalLayout.SplitV));
        Assert.Equal(["split-v", "single"], Order(TerminalLayout.SplitH));
        Assert.Empty(Order(TerminalLayout.Single));
        // Portrait layouts fall back within the portrait family first (#435).
        Assert.Equal(["grid-2x3", "grid-3x2", "stack-4", "grid-2x2", "stack-3", "three", "split-v", "split-h", "single"], Order(TerminalLayout.Grid2x4));
        Assert.Equal(["grid-3x2", "stack-4", "grid-2x2", "stack-3", "three", "split-v", "split-h", "single"], Order(TerminalLayout.Grid2x3));
        Assert.Equal(["grid-2x2", "stack-3", "three", "split-v", "split-h", "single"], Order(TerminalLayout.Stack4));
        Assert.Equal(["three", "split-v", "split-h", "single"], Order(TerminalLayout.Stack3));
    }

    [Fact]
    public void ResolvePortraitLayoutsShrinkAndRestoreLikeTheOthers()
    {
        const double cellW = 7.8, cellH = 18.0;
        // 2x4 on a tall view fits; shorter it becomes 2x3, then (narrower) 4 stacked, 3 stacked, 2 stacked and 1 pane.
        Assert.Equal(TerminalLayout.Grid2x4Id, TerminalLayout.Resolve(TerminalLayout.Grid2x4Id, new Size(1384, 2480), cellW, cellH).Id);
        Assert.Equal(TerminalLayout.Grid2x3Id, TerminalLayout.Resolve(TerminalLayout.Grid2x4Id, new Size(1384, 1500), cellW, cellH).Id);
        Assert.Equal(TerminalLayout.Stack4Id, TerminalLayout.Resolve(TerminalLayout.Grid2x4Id, new Size(1024, 1880), cellW, cellH).Id);
        Assert.Equal(TerminalLayout.Stack3Id, TerminalLayout.Resolve(TerminalLayout.Grid2x4Id, new Size(1024, 1300), cellW, cellH).Id);
        Assert.Equal(TerminalLayout.SplitVId, TerminalLayout.Resolve(TerminalLayout.Grid2x4Id, new Size(1024, 900), cellW, cellH).Id);
        Assert.Equal(TerminalLayout.SingleId, TerminalLayout.Resolve(TerminalLayout.Stack3Id, new Size(1024, 600), cellW, cellH).Id);
        // A landscape window too short for 4 stacked shows the 4 tabs as 2x2 instead.
        Assert.Equal(TerminalLayout.Grid2x2Id, TerminalLayout.Resolve(TerminalLayout.Stack4Id, new Size(1444, 918), cellW, cellH).Id);
        // Growing back restores the saved portrait layout.
        Assert.Equal(TerminalLayout.Stack4Id, TerminalLayout.Resolve(TerminalLayout.Stack4Id, new Size(1024, 1880), cellW, cellH).Id);
    }

    [Fact]
    public void PickForRunningShowsTheMostRunningTabsByWindowShapeWithLargestPanesAndKeepsTheCurrentOnATie()
    {
        const double cellW = 7.8, cellH = 18.0;
        var wide = new Size(1984, 918);     // a maximized landscape window: every general layout fits
        var tall = new Size(1384, 2480);    // a portrait 1440x2560 screen: everything but 3x2 fits
        var square = new Size(2100, 2100);  // near square: every layout fits, orientation does not decide
        string Pick(int running, Size size, string? current = null, string? chosen = null) =>
            TerminalLayout.PickForRunning(running, size, cellW, cellH, current, chosen).Id;

        // Landscape: the fewest panes that show them all, side by side first.
        Assert.Equal(TerminalLayout.SplitHId, Pick(2, wide));
        Assert.Equal(TerminalLayout.ThreeId, Pick(3, wide));
        Assert.Equal(TerminalLayout.Grid2x2Id, Pick(4, wide));
        Assert.Equal(TerminalLayout.Grid3x2Id, Pick(5, wide));
        // More running tabs than any layout that fits holds: the most panes that fit.
        Assert.Equal(TerminalLayout.Grid3x2Id, Pick(9, wide));
        // Portrait: stacked first.
        Assert.Equal(TerminalLayout.SplitVId, Pick(2, tall));
        Assert.Equal(TerminalLayout.Stack3Id, Pick(3, tall));
        Assert.Equal(TerminalLayout.Stack4Id, Pick(4, tall));
        Assert.Equal(TerminalLayout.Grid2x3Id, Pick(6, tall));
        Assert.Equal(TerminalLayout.Grid2x4Id, Pick(7, tall));
        // Between equally many panes in a near-square window the current layout stays (no flapping).
        // Orientation comes first: a clearly landscape window leaves 4 stacked for 2x2 even when 4 stacked is current.
        Assert.Equal(TerminalLayout.Grid2x2Id, Pick(4, new Size(1984, 1600), current: TerminalLayout.Stack4Id));
        Assert.Equal(TerminalLayout.Grid3x2Id, Pick(6, square, current: TerminalLayout.Grid3x2Id));
        Assert.Equal(TerminalLayout.Grid2x3Id, Pick(6, square, current: TerminalLayout.Grid2x3Id));
        // Near square without a current layout: the fewest panes, then the chosen layout, then menu order.
        Assert.Equal(TerminalLayout.Grid2x2Id, Pick(4, square));
        Assert.Equal(TerminalLayout.Stack4Id, Pick(4, square, chosen: TerminalLayout.Stack4Id));
        // Within the margin a slightly taller window still counts as square.
        Assert.Equal(TerminalLayout.Grid3x2Id, Pick(6, new Size(2100, 2200), current: TerminalLayout.Grid3x2Id));
        Assert.Equal(TerminalLayout.Grid2x3Id, Pick(6, new Size(2100, 2400), current: TerminalLayout.Grid3x2Id));
    }

    [Fact]
    public void AutoLayoutForResizeOnlyActsWhenTheChosenLayoutCannotHoldAllRunningTabsAndAnotherShowsMore()
    {
        const double cellW = 7.8, cellH = 18.0;
        var wide = new Size(1984, 918);
        var small = new Size(1384, 650);   // 2 side by side fits, nothing taller
        // The chosen layout holds all running tabs: no automatic layout.
        Assert.Null(TerminalLayout.AutoLayoutForResize(TerminalLayout.Grid2x2Id, 4, wide, cellW, cellH));
        Assert.Null(TerminalLayout.AutoLayoutForResize(TerminalLayout.SplitHId, 2, wide, cellW, cellH));
        Assert.Null(TerminalLayout.AutoLayoutForResize(TerminalLayout.SingleId, 1, wide, cellW, cellH));
        // More running than panes and room for more: grows.
        Assert.Equal(TerminalLayout.Grid2x2Id, TerminalLayout.AutoLayoutForResize(TerminalLayout.SplitHId, 4, wide, cellW, cellH)?.Id);
        Assert.Equal(TerminalLayout.Grid3x2Id, TerminalLayout.AutoLayoutForResize(TerminalLayout.SingleId, 6, wide, cellW, cellH)?.Id);
        // No room for more than the chosen layout (or its downgrade) shows: the chosen layout stays.
        Assert.Null(TerminalLayout.AutoLayoutForResize(TerminalLayout.SplitHId, 4, small, cellW, cellH));
        Assert.Null(TerminalLayout.AutoLayoutForResize(TerminalLayout.Grid3x2Id, 8, small, cellW, cellH));
        Assert.Null(TerminalLayout.AutoLayoutForResize(TerminalLayout.Grid3x2Id, 8, wide, cellW, cellH));
    }

    [Fact]
    public void PortraitLayoutChoicePersistsAcrossRestart()
    {
        var vm = new MainViewModel(new AppConfig());
        foreach (var id in new[] { TerminalLayout.Stack3Id, TerminalLayout.Stack4Id, TerminalLayout.Grid2x3Id, TerminalLayout.Grid2x4Id })
        {
            vm.TerminalLayout = id;
            Assert.Equal(id, ConfigStore.Load().TerminalLayout);
            Assert.Equal(id, new MainViewModel(ConfigStore.Load()).TerminalLayout);
        }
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

    [Fact]
    public void NormalizePaneTabsTrimsDeduplicatesAndDropsTrailingEmpties()
    {
        Assert.Empty(TerminalLayout.NormalizePaneTabs(null));
        Assert.Empty(TerminalLayout.NormalizePaneTabs([]));
        Assert.Empty(TerminalLayout.NormalizePaneTabs(["", "   ", null]));
        Assert.Equal(["a", "b"], TerminalLayout.NormalizePaneTabs([" a ", "b", "", " "]));
        // Internal empty slot is preserved so later slots keep their index; duplicate later entry becomes empty.
        Assert.Equal(["a", "", "c"], TerminalLayout.NormalizePaneTabs(["a", "a", "c", "a", ""]));
    }

    [Fact]
    public void MergeSavedPaneTabsPreservesConfiguredEmptySlotsDropsDeletedAndPreservesTrailingWhenShrunk()
    {
        var known = new HashSet<string>(["a", "b", "c", "d"], StringComparer.Ordinal);

        // Empty slot keeps configured non-running tab "b" when not shown elsewhere.
        Assert.Equal(["a", "b", "c", "d"],
            TerminalLayout.MergeSavedPaneTabs(["a", null, "c", "d"], ["a", "b", "c", "d"], known, preferredPaneCount: 4));

        // Deleted tab "b" (not in known) is dropped while keeping "c" and "d" in their slots.
        var withoutB = new HashSet<string>(["a", "c", "d"], StringComparer.Ordinal);
        Assert.Equal(["a", "", "c", "d"],
            TerminalLayout.MergeSavedPaneTabs(["a", null, "c", "d"], ["a", "b", "c", "d"], withoutB, preferredPaneCount: 4));

        // Moving "c" into empty slot 1 does not duplicate "c" in slot 2.
        Assert.Equal(["a", "c", "", "d"],
            TerminalLayout.MergeSavedPaneTabs(["a", "c", null, "d"], ["a", "b", "c", "d"], known, preferredPaneCount: 4));

        // Explicit change to 2-pane layout trims to 2 slots.
        Assert.Equal(["b", "a"],
            TerminalLayout.MergeSavedPaneTabs(["b", "a"], ["a", "b", "c", "d"], known, preferredPaneCount: 2));

        // Explicit switch/swap while shrunk (2 visible panes, 4 preferred) preserves trailing saved slots without duplicates.
        Assert.Equal(["b", "a", "c", "d"],
            TerminalLayout.MergeSavedPaneTabs(["b", "a"], ["a", "b", "c", "d"], known, preferredPaneCount: 4));
        Assert.Equal(["c", "b", "", "d"],
            TerminalLayout.MergeSavedPaneTabs(["c", "b"], ["a", "b", "c", "d"], known, preferredPaneCount: 4));
    }

    private sealed record FakeTab(string Id, string Name);

    [Fact]
    public void PlanPanesLeavesSavedUtilitySlotsToTheCaller()
    {
        // #746: Issueflow and Statistik keep their saved panes; the clicked tab without a slot takes the first free one.
        var a = new FakeTab("id-a", "Atlas");
        var b = new FakeTab("id-b", "Boreal");
        var c = new FakeTab("id-c", "Cirrus");
        string[] saved = [TerminalLayout.IssueflowSlotId, "id-b", TerminalLayout.StatisticsSlotId];
        var reserved = TerminalLayout.UtilitySlots(saved, 4);
        Assert.Equal([0, 2], reserved.Order());
        var plan = TerminalLayout.PlanPanes(4, a, saved, [a, b, c], t => t.Id, reserved);
        Assert.Equal([null, b, null, a], plan.Tabs);
        Assert.Equal(3, plan.FocusedPane);
        var clickedSaved = TerminalLayout.PlanPanes(4, b, saved, [a, b, c], t => t.Id, reserved);
        Assert.Equal([null, b, null, a], clickedSaved.Tabs);
        Assert.Equal(1, clickedSaved.FocusedPane);
        // Every pane kept: the clicked tab still shows, in the first pane.
        var full = TerminalLayout.PlanPanes(2, c, [TerminalLayout.IssueflowSlotId, TerminalLayout.StatisticsSlotId], [c], t => t.Id,
            TerminalLayout.UtilitySlots([TerminalLayout.IssueflowSlotId, TerminalLayout.StatisticsSlotId], 2));
        Assert.Equal([c, null], full.Tabs);
        Assert.Equal(0, full.FocusedPane);
        // Saved slots keep a utility entry while it is still wanted and survive normalization.
        Assert.Equal(saved, TerminalLayout.NormalizePaneTabs(saved));
        Assert.Equal(saved, TerminalLayout.MergeSavedPaneTabs([null, "id-b", null], saved,
            new HashSet<string> { "id-b", TerminalLayout.IssueflowSlotId, TerminalLayout.StatisticsSlotId }, 3));
    }

    [Fact]
    public void PlanPanesRestoresSavedPositionsFocusesClickedSavedTabAndHandlesUnsavedOrMissing()
    {
        var a = new FakeTab("id-a", "Atlas");
        var aSub = new FakeTab("id-a-sub", "Atlas · 2");
        var b = new FakeTab("id-b", "Boreal");
        var c = new FakeTab("id-c", "Cirrus");
        var d = new FakeTab("id-d", "Delta");
        var e = new FakeTab("id-e", "Echo");

        // Clicked tab already has a saved slot -> focuses its slot and restores all other saved tabs (projects + subtabs).
        var savedHit = TerminalLayout.PlanPanes(4, aSub, ["id-d", "id-c", "id-a-sub", "id-a"], [a, aSub, b, c, d], t => t.Id);
        Assert.Equal(2, savedHit.FocusedPane);
        Assert.Equal([d, c, aSub, a], savedHit.Tabs);

        // Clicked tab is NOT in saved -> goes in slot 0 (focused), slots 1..3 keep saved tabs in their remembered slots.
        var unsaved = TerminalLayout.PlanPanes(4, e, ["id-d", "id-c", "id-b", "id-a"], [a, b, c, d, e], t => t.Id);
        Assert.Equal(0, unsaved.FocusedPane);
        Assert.Equal([e, c, b, a], unsaved.Tabs);

        // Unsaved clicked tab when slot 1's saved tab is not running -> bumped saved slot 0 ("d") fills slot 1 without duplicates.
        var unsavedWithMissing = TerminalLayout.PlanPanes(2, e, ["id-d", "id-c"], [d, e, a], t => t.Id);
        Assert.Equal(0, unsavedWithMissing.FocusedPane);
        Assert.Equal([e, d], unsavedWithMissing.Tabs);

        // Missing/non-running saved tabs are skipped cleanly; remaining saved tabs keep their slots, and unfilled slots stay null when no other tabs run.
        var partial = TerminalLayout.PlanPanes(4, c, ["id-a", "id-missing", "id-c", "id-d"], [a, c, d], t => t.Id);
        Assert.Equal(2, partial.FocusedPane);
        Assert.Equal([a, null, c, d], partial.Tabs);

        // Duplicate or invalid IDs in saved list never produce duplicate panes.
        var dupes = TerminalLayout.PlanPanes(3, a, ["id-a", "id-a", "deleted", "id-b"], [a, b], t => t.Id);
        Assert.Equal(0, dupes.FocusedPane);
        Assert.Equal([a, b, null], dupes.Tabs);

        // Empty saved list falls back to clicked tab in slot 0 + running tabs in list order.
        var empty = TerminalLayout.PlanPanes(3, b, [], [a, b, c, d], t => t.Id);
        Assert.Equal(0, empty.FocusedPane);
        Assert.Equal([b, a, c], empty.Tabs);

        // Saved 4 slots opened in a 2-pane layout by clicking saved slot 2 -> clicked goes to slot 0, slot 1 keeps saved[1].
        var smaller = TerminalLayout.PlanPanes(2, c, ["id-a", "id-b", "id-c", "id-d"], [a, b, c, d], t => t.Id);
        Assert.Equal(0, smaller.FocusedPane);
        Assert.Equal([c, b], smaller.Tabs);
    }

    /// <summary>#709: one layout change of <paramref name="current"/> to <paramref name="paneCount"/> panes, by tab name.</summary>
    private static (string?[] Tabs, int[] Kept, int Focused) Change(int paneCount, FakeTab?[] current, int focused, string[] saved,
        FakeTab[] all, FakeTab[] hidden, IReadOnlySet<string> running, params int[] pinned)
    {
        var plan = TerminalLayout.PlanLayoutChange(paneCount, current, new HashSet<int>(pinned), focused, saved, all,
            hidden.Concat(all).ToList(), t => t.Id, t => running.Contains(t.Name));
        return (plan.Tabs.Select(t => t?.Name).ToArray(), plan.KeptPanes.ToArray(), plan.FocusedPane);
    }

    [Fact]
    public void ALayoutChangeFillsEmptyAndStoppedPanesWithHiddenRunningTabsFirst()
    {
        var a = new FakeTab("a", "A");
        var b = new FakeTab("b", "B");
        var c = new FakeTab("c", "C");
        var d = new FakeTab("d", "D");
        var e = new FakeTab("e", "E");
        var f = new FakeTab("f", "F");
        FakeTab[] all = [a, b, c, d, e, f];
        var abce = new HashSet<string>(["A", "B", "C", "E"]);

        // The issue's example: 2x2 with A, B, C and D; D stops while E runs hidden. Another 4-pane layout shows A, B, C and E.
        var stopped = Change(4, [a, b, c, d], 0, ["a", "b", "c", "d"], all, [e], abce);
        Assert.Equal(new string?[] { "A", "B", "C", "E" }, stopped.Tabs);
        Assert.Equal(0, stopped.Focused);
        // D shows only when a pane is left over: 3x2 gives E an empty pane and D keeps its own.
        Assert.Equal(new string?[] { "A", "B", "C", "D", "E", null }, Change(6, [a, b, c, d], 0, ["a", "b", "c", "d"], all, [e], abce).Tabs);

        // A remembered stopped tab without a pane (saved only) gives way the same way.
        Assert.Equal(new string?[] { "A", "B", "C", "E" }, Change(4, [a, b, c, null], 1, ["a", "b", "c", "d"], all, [e], abce).Tabs);

        // A cleared pane ("") gets the hidden running tab; running tabs keep their panes.
        var running = new HashSet<string>(["A", "B", "C", "D", "E"]);
        var cleared = Change(4, [a, null, c, d], 2, ["a", "", "c", "d"], all, [e], running);
        Assert.Equal(new string?[] { "A", "E", "C", "D" }, cleared.Tabs);
        Assert.Equal(2, cleared.Focused);

        // No hidden running tab: the stopped tab keeps its pane, the cleared pane stays empty.
        var ac = new HashSet<string>(["A", "C"]);
        Assert.Equal(new string?[] { "A", null, "C", "D" }, Change(4, [a, null, c, d], 0, ["a", "", "c", "d"], all, [], ac).Tabs);
    }

    [Fact]
    public void ALayoutChangeOrdersHiddenTabsByMostRecentlyHiddenAndNeverDisplacesARunningTab()
    {
        var a = new FakeTab("a", "A");
        var b = new FakeTab("b", "B");
        var c = new FakeTab("c", "C");
        var d = new FakeTab("d", "D");
        var e = new FakeTab("e", "E");
        var f = new FakeTab("f", "F");
        FakeTab[] all = [a, b, c, d, e, f];
        var allRunning = new HashSet<string>(["A", "B", "C", "D", "E", "F"]);

        // More hidden running tabs than free panes: the most recently hidden (F, then D) first, then the tab order; the rest stay hidden.
        var more = Change(4, [a, b], 0, ["a", "b"], all, [f, d], allRunning);
        Assert.Equal(new string?[] { "A", "B", "F", "D" }, more.Tabs);
        Assert.Equal(new string?[] { "A", "B", "C", "D" }, Change(4, [a, b], 0, ["a", "b"], all, [], allRunning).Tabs);

        // All panes show running tabs: a hidden tab does not come forward and nothing moves.
        Assert.Equal(new string?[] { "A", "B", "C", "D" }, Change(4, [a, b, c, d], 3, ["a", "b", "c", "d"], all, [e, f], allRunning).Tabs);

        // No tab twice, even with duplicate or unknown saved ids and a hidden list that repeats shown tabs.
        var dupes = Change(4, [a, b], 0, ["a", "a", "gone", "b"], all, [a, b, e, e], allRunning).Tabs;
        Assert.Equal(dupes.OfType<string>().Distinct().Count(), dupes.OfType<string>().Count());
        Assert.Equal(new string?[] { "A", "E", "C", "B" }, dupes);
    }

    [Fact]
    public void ALayoutChangeKeepsTheFocusedPaneVisibleAndPinnedShellsInPlace()
    {
        var a = new FakeTab("a", "A");
        var b = new FakeTab("b", "B");
        var c = new FakeTab("c", "C");
        var d = new FakeTab("d", "D");
        var e = new FakeTab("e", "E");
        FakeTab[] all = [a, b, c, d, e];
        var running = new HashSet<string>(["A", "B", "C", "D", "E"]);

        // Shrinking with the focus beyond the new panes: into a free pane if there is one (here B's stopped pane) ...
        var bStopped = new HashSet<string>(["A", "C", "D"]);
        var free = Change(2, [a, b, c, d], 3, ["a", "b", "c", "d"], all, [], bStopped);
        Assert.Equal(new string?[] { "A", "D" }, free.Tabs);
        Assert.Equal(1, free.Focused);
        // ... else into the last pane; the displaced tab is hidden.
        var full = Change(2, [a, b, c, d], 2, ["a", "b", "c", "d"], all, [], running);
        Assert.Equal(new string?[] { "A", "C" }, full.Tabs);
        Assert.Equal(1, full.Focused);
        // Growing from one pane puts the focused tab back in its saved slot and restores the others.
        var grown = Change(4, [c], 0, ["a", "b", "c", "d"], all, [], running);
        Assert.Equal(new string?[] { "A", "B", "C", "D" }, grown.Tabs);
        Assert.Equal(2, grown.Focused);
        // An unsaved focused tab keeps its pane when it can; the saved tab there is hidden instead of a running one moving.
        Assert.Equal(new string?[] { "E", "B", "C", "D" }, Change(4, [e], 0, ["a", "b", "c", "d"], all, [], running).Tabs);

        // A shell pane (pinned) keeps its place and is never filled; a focused shell stays visible when shrinking.
        var shell = Change(4, [a, null, c], 0, ["a", "", "c"], all, [e], running, 1);
        Assert.Equal(new string?[] { "A", null, "C", "E" }, shell.Tabs);
        Assert.Equal(new[] { -1, 1, -1, -1 }, shell.Kept);
        var focusedShell = Change(2, [a, b, null], 2, ["a", "b", ""], all, [], running, 2);
        Assert.Equal(new string?[] { "A", null }, focusedShell.Tabs);
        Assert.Equal(new[] { -1, 2 }, focusedShell.Kept);
        Assert.Equal(1, focusedShell.Focused);
    }

    [Fact]
    public void SwitchingLayoutsBackAndForthGivesTheSamePlacementAndSavesIt()
    {
        var a = new FakeTab("a", "A");
        var b = new FakeTab("b", "B");
        var c = new FakeTab("c", "C");
        var d = new FakeTab("d", "D");
        var e = new FakeTab("e", "E");
        var f = new FakeTab("f", "F");
        FakeTab[] all = [a, b, c, d, e, f];
        var known = new HashSet<string>(all.Select(t => t.Id), StringComparer.Ordinal);
        var running = new HashSet<string>(["A", "B", "C", "E", "F"]); // D stopped

        // Starts as 2x2 showing A, B, C and stopped D, with E and F hidden (E most recently).
        FakeTab?[] panes = [a, b, c, d];
        List<string> saved = ["a", "b", "c", "d"];
        var hidden = new List<FakeTab> { e, f };
        var focused = 0;
        var seen = new List<string>();
        foreach (var count in new[] { 6, 4, 6, 4, 6, 4 })
        {
            var plan = TerminalLayout.PlanLayoutChange(count, panes, new HashSet<int>(), focused, saved, all,
                hidden.Concat(all).ToList(), t => t.Id, t => running.Contains(t.Name));
            var shown = plan.Tabs.OfType<FakeTab>().ToHashSet();
            var displaced = panes.OfType<FakeTab>().Where(t => !shown.Contains(t)).ToList();
            hidden.RemoveAll(t => shown.Contains(t) || displaced.Contains(t));
            hidden.InsertRange(0, displaced);
            panes = plan.Tabs.ToArray();
            focused = plan.FocusedPane;
            // The chosen layout saves its placement (#709).
            saved = TerminalLayout.MergeSavedPaneTabs(panes.Select(t => t?.Id).ToList(), saved, known, count);
            seen.Add(string.Join(",", panes.Select(t => t?.Name ?? "-")));
        }

        // The first change gives E the empty pane, so D stays shown; going back to 4 panes, E takes D's pane. From then on the
        // placements repeat and match what is saved.
        Assert.Equal("A,B,C,D,E,F", seen[0]);
        Assert.Equal("A,B,C,E", seen[1]);
        Assert.Equal(seen[2], seen[4]);
        Assert.Equal(seen[1], seen[3]);
        Assert.Equal(seen[1], seen[5]);
        Assert.Equal("A,B,C,E,F,-", seen[2]);
        Assert.Equal(["a", "b", "c", "e"], saved);
    }

    [Fact]
    public void ConfigPersistsNormalizesAndMergesTerminalPaneTabs()
    {
        var vm = new MainViewModel(new AppConfig());
        Assert.Empty(vm.TerminalPaneTabs);

        vm.SetTerminalPaneTabs(["tab-2", "tab-1"]);
        Assert.Equal(["tab-2", "tab-1"], vm.TerminalPaneTabs);
        Assert.Equal(["tab-2", "tab-1"], ConfigStore.Load().TerminalPaneTabs);

        // Hand-edited config with duplicates, whitespace and trailing empties normalizes cleanly on load.
        var parsed = ConfigStore.Parse("""{"TerminalPaneTabs":[" a ", "a", "b", ""]}""")!;
        Assert.Equal(["a", "", "b"], parsed.TerminalPaneTabs);

        // Multi-instance merge takes another instance's pane tabs without clobbering.
        var baseline = new AppConfig { TerminalPaneTabs = ["a", "b"] };
        var mine = ConfigStore.Copy(baseline);
        var disk = new AppConfig { TerminalPaneTabs = ["b", "c"] };
        Assert.True(ConfigMerge.TakeOthers(mine, baseline, disk));
        Assert.Equal(["b", "c"], mine.TerminalPaneTabs);
    }
}
