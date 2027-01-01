using Avalonia;

namespace BoosterAI;

/// <summary>One cell in a multi-pane terminal layout grid (#399).</summary>
public readonly record struct TerminalPaneSlot(int Column, int Row, int ColumnSpan = 1, int RowSpan = 1);

/// <summary>
/// One layout option for the embedded terminal view (#399): 1 pane (default), 2 side by side, 2 stacked, 3 panes (1 + 2),
/// 4 panes (2×2) or 6 panes (3×2), plus the portrait-screen layouts (#435) 3 stacked, 4 stacked, 2×3 and 2×4. Each multi-pane layout requires every pane to have room for at least
/// <see cref="TerminalLayout.MinCols"/> × <see cref="TerminalLayout.MinRows"/> cells at the base terminal font size plus compact chrome;
/// <c>single</c> always fits.
/// </summary>
public sealed record TerminalLayoutSpec(string Id, string LabelKey, int Columns, int Rows, IReadOnlyList<TerminalPaneSlot> Slots, bool Portrait = false)
{
    public int PaneCount => Slots.Count;
    public bool IsMulti => PaneCount > 1;
    public string Label => Loc.Get(LabelKey);

    /// <summary>Grid orientation: +1 taller than wide (more rows), -1 wider than tall (more columns), 0 square.</summary>
    public int Orientation => Math.Sign(Rows - Columns);
}

/// <summary>
/// Terminal view layout catalogue, minimum-size math and automatic adaptation (#399).
/// Pure logic: takes the available view size (already inside <see cref="ZoomableWindow"/>, so both window size and zoom are
/// accounted for) and cell metrics from <see cref="TerminalCanvas.BaseCellMetrics"/>.
/// </summary>
public static class TerminalLayout
{
    public const string SingleId = "single";
    public const string SplitHId = "split-h";
    public const string SplitVId = "split-v";
    public const string ThreeId = "three";
    public const string Grid2x2Id = "grid-2x2";
    public const string Grid3x2Id = "grid-3x2";
    public const string Stack3Id = "stack-3";
    public const string Stack4Id = "stack-4";
    public const string Grid2x3Id = "grid-2x3";
    public const string Grid2x4Id = "grid-2x4";

    /// <summary>Minimum usable terminal size per pane in characters (~80×18).</summary>
    public const int MinCols = 80, MinRows = 18;

    /// <summary>Spacing between panes in multi-pane mode (px).</summary>
    public const double PaneGap = 8;

    /// <summary>
    /// Frame and compact header chrome per pane (px): 1 px border on each side plus canvas padding horizontally (18 px),
    /// and compact header + divider + border + canvas vertical padding vertically (56 px).
    /// </summary>
    public const double PaneChromeWidth = 20, PaneChromeHeight = 56;

    /// <summary>Vertical chrome outside the pane grid in multi-pane mode: compact top bar + bottom margin (px, #405 removed bottom hint line).</summary>
    public const double OuterVerticalChrome = 42;

    /// <summary>Window edges in DIPs. MainWindow also reserves a stable line above the terminal for status and answer receipts.</summary>
    public const double WindowEdge = 6, WindowHorizontalPadding = 2 * WindowEdge, WindowVerticalPadding = 2 * WindowEdge;
    public const double StatusInset = 16;

    internal static (double Width, double Height) MinPaneSize(double cellWidth, double cellHeight) =>
        (Math.Ceiling(MinCols * cellWidth + PaneChromeWidth), Math.Ceiling(MinRows * cellHeight + PaneChromeHeight));

    public static readonly TerminalLayoutSpec Single = new(SingleId, "terminal.layout.single", 1, 1, [new(0, 0)]);
    public static readonly TerminalLayoutSpec SplitH = new(SplitHId, "terminal.layout.splitH", 2, 1, [new(0, 0), new(1, 0)]);
    public static readonly TerminalLayoutSpec SplitV = new(SplitVId, "terminal.layout.splitV", 1, 2, [new(0, 0), new(0, 1)]);
    public static readonly TerminalLayoutSpec Three = new(ThreeId, "terminal.layout.three", 2, 2, [new(0, 0, 1, 2), new(1, 0), new(1, 1)]);
    public static readonly TerminalLayoutSpec Grid2x2 = new(Grid2x2Id, "terminal.layout.grid2x2", 2, 2, [new(0, 0), new(1, 0), new(0, 1), new(1, 1)]);
    public static readonly TerminalLayoutSpec Grid3x2 = new(Grid3x2Id, "terminal.layout.grid3x2", 3, 2, [new(0, 0), new(1, 0), new(2, 0), new(0, 1), new(1, 1), new(2, 1)]);

    // Portrait-screen layouts (#435): grouped under their own heading at the end of the menu.
    public static readonly TerminalLayoutSpec Stack3 = new(Stack3Id, "terminal.layout.stack3", 1, 3, [new(0, 0), new(0, 1), new(0, 2)], Portrait: true);
    public static readonly TerminalLayoutSpec Stack4 = new(Stack4Id, "terminal.layout.stack4", 1, 4, [new(0, 0), new(0, 1), new(0, 2), new(0, 3)], Portrait: true);
    public static readonly TerminalLayoutSpec Grid2x3 = new(Grid2x3Id, "terminal.layout.grid2x3", 2, 3,
        [new(0, 0), new(1, 0), new(0, 1), new(1, 1), new(0, 2), new(1, 2)], Portrait: true);
    public static readonly TerminalLayoutSpec Grid2x4 = new(Grid2x4Id, "terminal.layout.grid2x4", 2, 4,
        [new(0, 0), new(1, 0), new(0, 1), new(1, 1), new(0, 2), new(1, 2), new(0, 3), new(1, 3)], Portrait: true);

    /// <summary>All layouts in menu order: the general layouts, then the portrait-screen group (#435).</summary>
    public static IReadOnlyList<TerminalLayoutSpec> All { get; } = [Single, SplitH, SplitV, Three, Grid2x2, Grid3x2, Stack3, Stack4, Grid2x3, Grid2x4];

    public static string Normalize(string? id) =>
        All.FirstOrDefault(l => string.Equals(l.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase))?.Id ?? SingleId;

    public static TerminalLayoutSpec Get(string? id) =>
        All.FirstOrDefault(l => string.Equals(l.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Single;

    /// <summary>
    /// Minimum <see cref="TerminalView"/> area (px) required for <paramref name="layout"/> to give every pane at least
    /// <see cref="MinCols"/> × <see cref="MinRows"/> characters. <see cref="Single"/> always returns (0, 0).
    /// </summary>
    public static Size MinViewSize(TerminalLayoutSpec layout, double cellWidth, double cellHeight)
    {
        if (!layout.IsMulti) return default;
        var (paneW, paneH) = MinPaneSize(cellWidth, cellHeight);
        var w = layout.Columns * paneW + (layout.Columns - 1) * PaneGap;
        var h = OuterVerticalChrome + layout.Rows * paneH + (layout.Rows - 1) * PaneGap;
        return new Size(w, h);
    }

    /// <summary>Approximate minimum main-window client size (at 100 % zoom) for the disabled-item explanation.</summary>
    public static Size MinWindowSize(TerminalLayoutSpec layout, double cellWidth, double cellHeight, double statusInset = 0)
    {
        var view = MinViewSize(layout, cellWidth, cellHeight);
        return !layout.IsMulti ? default : new Size(view.Width + WindowHorizontalPadding, view.Height + WindowVerticalPadding + statusInset);
    }

    /// <summary>Whether <paramref name="layout"/> fits inside <paramref name="viewSize"/> (<see cref="Single"/> always fits).</summary>
    public static bool Fits(TerminalLayoutSpec layout, Size viewSize, double cellWidth, double cellHeight)
    {
        if (!layout.IsMulti) return true;
        var min = MinViewSize(layout, cellWidth, cellHeight);
        return viewSize.Width + 0.5 >= min.Width && viewSize.Height + 0.5 >= min.Height;
    }

    /// <summary>
    /// The effective layout for <paramref name="preferredId"/> inside <paramref name="viewSize"/>: returns the preferred layout when
    /// it fits, otherwise the first layout that fits from <see cref="FallbackOrder"/> (e.g. 6 → 4 → 3 → 2 → 1).
    /// </summary>
    public static TerminalLayoutSpec Resolve(string? preferredId, Size viewSize, double cellWidth, double cellHeight)
    {
        var preferred = Get(preferredId);
        if (Fits(preferred, viewSize, cellWidth, cellHeight)) return preferred;
        foreach (var c in FallbackOrder(preferred))
            if (Fits(c, viewSize, cellWidth, cellHeight)) return c;
        return Single;
    }

    /// <summary>
    /// The layouts <paramref name="preferred"/> falls back to when it does not fit, best first: every other layout with at most as
    /// many panes, most panes first (so a layout of the same pane count in the other orientation comes first, e.g. 3×2 → 2×3, 2 side
    /// by side → 2 stacked), then the same orientation as <paramref name="preferred"/>, then square grids, then the other
    /// orientation, then menu order. Ends with <see cref="Single"/>.
    /// </summary>
    public static IReadOnlyList<TerminalLayoutSpec> FallbackOrder(TerminalLayoutSpec preferred)
    {
        int OrientationRank(TerminalLayoutSpec l) =>
            l.Orientation == preferred.Orientation ? 0 : l.Orientation == 0 ? 1 : 2;
        return All
            .Select((l, i) => (Layout: l, Index: i))
            .Where(x => x.Layout.Id != preferred.Id && x.Layout.PaneCount <= preferred.PaneCount)
            .OrderByDescending(x => x.Layout.PaneCount)
            .ThenBy(x => OrientationRank(x.Layout))
            .ThenBy(x => x.Index)
            .Select(x => x.Layout)
            .ToList();
    }

    /// <summary>How many of <paramref name="runningCount"/> running tabs <paramref name="layout"/> shows (at least one pane's worth).</summary>
    public static int ShownTabs(TerminalLayoutSpec layout, int runningCount) => Math.Min(layout.PaneCount, Math.Max(1, runningCount));

    /// <summary>
    /// A view counts as portrait or landscape only when one side is this much longer than the other; in between (near square) the
    /// orientation does not decide, so dragging an edge around the square point does not swap e.g. 3×2 and 2×3 back and forth (#436).
    /// </summary>
    public const double OrientationMargin = 1.1;

    /// <summary>
    /// The layout to show <paramref name="runningCount"/> running tabs in <paramref name="viewSize"/> after a window resize (#436): of
    /// the layouts that fit, the one that shows the most running tabs; on a tie the fewest panes (the largest panes), then the one
    /// matching the view's orientation (portrait: stacked/taller grids first; landscape: side by side/wider grids first; square grids
    /// between), then the current layout <paramref name="currentId"/> (so a resize never swaps between equally good layouts), then the
    /// chosen layout <paramref name="chosenId"/>, then menu order.
    /// </summary>
    public static TerminalLayoutSpec PickForRunning(int runningCount, Size viewSize, double cellWidth, double cellHeight,
        string? currentId = null, string? chosenId = null)
    {
        var view = viewSize.Height > viewSize.Width * OrientationMargin ? 1 : viewSize.Width > viewSize.Height * OrientationMargin ? -1 : 0;
        int OrientationRank(TerminalLayoutSpec l) => view == 0 ? 0 : l.Orientation == view ? 0 : l.Orientation == 0 ? 1 : 2;
        return All
            .Select((l, i) => (Layout: l, Index: i))
            .Where(x => Fits(x.Layout, viewSize, cellWidth, cellHeight))
            .OrderByDescending(x => ShownTabs(x.Layout, runningCount))
            .ThenBy(x => x.Layout.PaneCount)
            .ThenBy(x => OrientationRank(x.Layout))
            .ThenBy(x => x.Layout.Id == currentId ? 0 : 1)
            .ThenBy(x => x.Layout.Id == chosenId ? 0 : 1)
            .ThenBy(x => x.Index)
            .Select(x => x.Layout)
            .First();
    }

    /// <summary>
    /// The automatic layout after a window resize (#436), or null to show the chosen layout <paramref name="chosenId"/> (with the usual
    /// downgrade). Only when the chosen layout has fewer panes than <paramref name="runningCount"/> and another layout that fits shows
    /// more running tabs than the chosen one does in <paramref name="viewSize"/>.
    /// </summary>
    public static TerminalLayoutSpec? AutoLayoutForResize(string? chosenId, int runningCount, Size viewSize, double cellWidth, double cellHeight,
        string? currentId = null)
    {
        var chosen = Get(chosenId);
        if (runningCount <= chosen.PaneCount) return null;
        var viaChosen = Resolve(chosen.Id, viewSize, cellWidth, cellHeight);
        var pick = PickForRunning(runningCount, viewSize, cellWidth, cellHeight, currentId, chosen.Id);
        return ShownTabs(pick, runningCount) > ShownTabs(viaChosen, runningCount) ? pick : null;
    }

    /// <summary>#746: the saved slot of a pane showing Issueflow, in <see cref="AppConfig.TerminalPaneTabs"/> (never a tab ID, which is a GUID).</summary>
    public const string IssueflowSlotId = "::issueflow";
    public const string WebpageSlotId = "::webpage";
    /// <summary>#746: the saved slot of a pane showing Statistik.</summary>
    public const string StatisticsSlotId = "::statistics";

    /// <summary>#746: whether a saved slot entry is a utility pane (Issueflow, Statistik) rather than a tab.</summary>
    public static bool IsUtilitySlotId(string? id) => id is IssueflowSlotId or StatisticsSlotId or WebpageSlotId;

    /// <summary>#746: the slots below <paramref name="paneCount"/> that <paramref name="savedIds"/> keeps for a utility pane.</summary>
    public static HashSet<int> UtilitySlots(IReadOnlyList<string> savedIds, int paneCount)
    {
        var slots = new HashSet<int>();
        for (var i = 0; i < paneCount && i < savedIds.Count; i++)
            if (IsUtilitySlotId(savedIds[i]?.Trim())) slots.Add(i);
        return slots;
    }

    /// <summary>
    /// Normalizes a saved per-pane tab ID list (#409): trims entries, removes duplicate non-empty IDs (keeping the first
    /// occurrence and leaving an empty placeholder so later slots keep their index), and trims trailing empty entries.
    /// </summary>
    public static List<string> NormalizePaneTabs(IEnumerable<string?>? raw)
    {
        if (raw is null) return [];
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in raw)
        {
            var id = entry?.Trim() ?? "";
            result.Add(id.Length > 0 && seen.Add(id) ? id : "");
        }
        while (result.Count > 0 && result[^1].Length == 0) result.RemoveAt(result.Count - 1);
        return result;
    }

    /// <summary>
    /// Computes the updated saved per-pane tab ID list from the currently displayed panes (#409).
    /// Non-empty displayed panes take their exact slots; empty slots keep a previously saved ID if that tab is still configured
    /// (<paramref name="knownTabIds"/>) and not displayed in another slot, so temporarily stopped tabs keep their remembered slot
    /// while deleted tabs are dropped. When called while shrunk below <paramref name="preferredPaneCount"/>, trailing saved slots
    /// up to <paramref name="preferredPaneCount"/> are preserved without duplicates.
    /// </summary>
    public static List<string> MergeSavedPaneTabs(
        IReadOnlyList<string?> currentPaneIds,
        IReadOnlyList<string> previousSavedIds,
        IReadOnlySet<string> knownTabIds,
        int preferredPaneCount)
    {
        var targetCount = Math.Max(currentPaneIds.Count, Math.Min(previousSavedIds.Count, Math.Max(0, preferredPaneCount)));
        if (targetCount == 0) return [];
        var merged = new string[targetCount];
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < currentPaneIds.Count; i++)
        {
            var id = currentPaneIds[i]?.Trim() ?? "";
            merged[i] = id.Length > 0 && used.Add(id) ? id : "";
        }
        for (var i = 0; i < targetCount; i++)
        {
            if (!string.IsNullOrEmpty(merged[i])) continue;
            if (i < previousSavedIds.Count)
            {
                var prev = previousSavedIds[i]?.Trim() ?? "";
                merged[i] = prev.Length > 0 && knownTabIds.Contains(prev) && used.Add(prev) ? prev : "";
            }
            else
            {
                merged[i] = "";
            }
        }
        return NormalizePaneTabs(merged);
    }

    /// <summary>
    /// Plans tab placement across <paramref name="paneCount"/> slots when opening or growing a multi-pane layout (#409).
    /// If <paramref name="focusTab"/> has a saved slot within <paramref name="paneCount"/>, that slot is focused and all other
    /// saved eligible tabs are restored to their remembered positions. Otherwise <paramref name="focusTab"/> goes in slot 0
    /// (focused) and remaining slots restore saved eligible tabs in their positions, then any unplaced saved tabs (e.g. from slot 0
    /// or beyond <paramref name="paneCount"/>), then remaining tabs from <paramref name="fallbackTabs"/>. Never produces duplicates.
    /// #746: <paramref name="reservedSlots"/> (saved utility panes) are left empty for the caller, unless the focus tab has no other
    /// slot to go to.
    /// </summary>
    public static TerminalPanePlan<T> PlanPanes<T>(
        int paneCount,
        T focusTab,
        IReadOnlyList<string> savedIds,
        IReadOnlyList<T> fallbackTabs,
        Func<T, string> getId,
        IReadOnlySet<int>? reservedSlots = null) where T : class
    {
        bool Reserved(int i) => reservedSlots?.Contains(i) == true;
        if (paneCount <= 0) return new TerminalPanePlan<T>([], 0);
        if (paneCount == 1) return new TerminalPanePlan<T>([focusTab], 0);

        var eligibleById = new Dictionary<string, T>(StringComparer.Ordinal);
        var focusId = getId(focusTab)?.Trim() ?? "";
        if (focusId.Length > 0) eligibleById[focusId] = focusTab;
        foreach (var tab in fallbackTabs)
        {
            var id = getId(tab)?.Trim() ?? "";
            if (id.Length > 0) eligibleById.TryAdd(id, tab);
        }

        var slots = new T?[paneCount];
        var placed = new HashSet<T>();

        var savedFocusIdx = -1;
        if (focusId.Length > 0)
        {
            for (var i = 0; i < savedIds.Count; i++)
            {
                if (string.Equals(savedIds[i]?.Trim(), focusId, StringComparison.Ordinal))
                {
                    savedFocusIdx = i;
                    break;
                }
            }
        }

        int focusedPane;
        if (savedFocusIdx >= 0 && savedFocusIdx < paneCount)
        {
            slots[savedFocusIdx] = focusTab;
            placed.Add(focusTab);
            focusedPane = savedFocusIdx;
            for (var i = 0; i < paneCount && i < savedIds.Count; i++)
            {
                if (i == savedFocusIdx) continue;
                var id = savedIds[i]?.Trim() ?? "";
                if (id.Length > 0 && eligibleById.TryGetValue(id, out var tab) && placed.Add(tab))
                    slots[i] = tab;
            }
        }
        else
        {
            // #746: with utility panes kept, the first slot that neither keeps one nor a saved tab, else the first without a utility
            // pane, else slot 0. Without them slot 0, as before.
            bool SavedTab(int i) => i < savedIds.Count && eligibleById.ContainsKey(savedIds[i]?.Trim() ?? "");
            focusedPane = reservedSlots is not { Count: > 0 } ? 0
                : Enumerable.Range(0, paneCount).Where(i => !Reserved(i) && !SavedTab(i))
                    .Concat(Enumerable.Range(0, paneCount).Where(i => !Reserved(i))).DefaultIfEmpty(0).First();
            slots[focusedPane] = focusTab;
            placed.Add(focusTab);
            for (var i = 0; i < paneCount && i < savedIds.Count; i++)
            {
                if (i == focusedPane) continue;
                var id = savedIds[i]?.Trim() ?? "";
                if (id.Length > 0 && eligibleById.TryGetValue(id, out var tab) && placed.Add(tab))
                    slots[i] = tab;
            }
        }

        // Fill remaining open slots first with any unplaced eligible saved tabs (e.g. bumped from slot 0 or beyond paneCount),
        // then with remaining running tabs in fallback order.
        var extras = new Queue<T>();
        foreach (var raw in savedIds)
        {
            var id = raw?.Trim() ?? "";
            if (id.Length > 0 && eligibleById.TryGetValue(id, out var tab) && placed.Add(tab))
                extras.Enqueue(tab);
        }
        foreach (var tab in fallbackTabs)
        {
            if (placed.Add(tab)) extras.Enqueue(tab);
        }

        for (var i = 0; i < paneCount && extras.Count > 0; i++)
        {
            if (slots[i] is null && !Reserved(i)) slots[i] = extras.Dequeue();
        }

        return new TerminalPanePlan<T>(slots, focusedPane);
    }

    /// <summary>
    /// Plans the panes of the open view when its layout changes to <paramref name="paneCount"/> panes (#709), by hand or after a
    /// resize (#436). Each tab has a position: its saved slot in <paramref name="savedIds"/> (the chosen layout's arrangement, kept
    /// while the view is shrunk), else its current pane in <paramref name="currentTabs"/>. The panes fill in this order:
    /// <list type="number">
    /// <item>the focused pane (<paramref name="focusedPane"/>): its tab at its position, else in the first free pane, else in the
    /// pane nearest its old place;</item>
    /// <item><paramref name="pinnedPanes"/> (current panes that are no tab, such as shells) keep their pane;</item>
    /// <item>running tabs (<paramref name="isRunning"/>) keep the pane at their position;</item>
    /// <item>hidden running tabs: first those shown now that lost their pane, then <paramref name="hiddenTabs"/> in order (the most
    /// recently hidden first, then the tab order). They take empty panes first, then panes whose position holds a stopped tab;</item>
    /// <item>stopped tabs keep the pane at their position if it is still free;</item>
    /// <item>the rest stay empty.</item>
    /// </list>
    /// No tab is placed twice, and a hidden tab never replaces a running one.
    /// </summary>
    public static TerminalLayoutChangePlan<T> PlanLayoutChange<T>(
        int paneCount,
        IReadOnlyList<T?> currentTabs,
        IReadOnlySet<int> pinnedPanes,
        int focusedPane,
        IReadOnlyList<string> savedIds,
        IReadOnlyList<T> knownTabs,
        IReadOnlyList<T> hiddenTabs,
        Func<T, string> getId,
        Func<T, bool> isRunning) where T : class
    {
        if (paneCount <= 0) return new TerminalLayoutChangePlan<T>([], [], 0);
        bool Pinned(int i) => i >= 0 && i < currentTabs.Count && pinnedPanes.Contains(i);

        var byId = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var tab in knownTabs.Concat(currentTabs.OfType<T>()))
        {
            var id = getId(tab)?.Trim() ?? "";
            if (id.Length > 0) byId.TryAdd(id, tab);
        }

        // Positions: saved slots first, then the current panes in slots the saved list leaves empty.
        var positions = new T?[Math.Max(paneCount, Math.Max(savedIds.Count, currentTabs.Count))];
        var positioned = new HashSet<T>();
        for (var i = 0; i < savedIds.Count; i++)
        {
            if (Pinned(i)) continue;
            var id = savedIds[i]?.Trim() ?? "";
            if (id.Length > 0 && byId.TryGetValue(id, out var tab) && positioned.Add(tab)) positions[i] = tab;
        }
        for (var i = 0; i < currentTabs.Count; i++)
            if (positions[i] is null && !Pinned(i) && currentTabs[i] is { } tab && positioned.Add(tab)) positions[i] = tab;

        var tabs = new T?[paneCount];
        var kept = Enumerable.Repeat(-1, paneCount).ToArray();
        var placed = new HashSet<T>();
        bool Taken(int i) => tabs[i] is not null || kept[i] >= 0;
        bool RunningAt(int i) => positions[i] is { } t && isRunning(t);
        // Empty panes first, then panes whose position holds a stopped tab; never a running tab's or a pinned pane.
        IEnumerable<int> FreePanes()
        {
            for (var i = 0; i < paneCount; i++)
                if (!Taken(i) && !Pinned(i) && positions[i] is null) yield return i;
            for (var i = 0; i < paneCount; i++)
                if (!Taken(i) && !Pinned(i) && positions[i] is not null && !RunningAt(i)) yield return i;
        }

        // 1. The focused pane.
        var focusPinned = Pinned(focusedPane);
        var focusTab = !focusPinned && focusedPane >= 0 && focusedPane < currentTabs.Count ? currentTabs[focusedPane] : null;
        var nearest = Math.Clamp(focusedPane, 0, paneCount - 1);
        var home = focusPinned ? focusedPane : focusTab is null ? -1 : Array.IndexOf(positions, focusTab);
        int target;
        if (home >= 0 && home < paneCount) target = home;
        else if (focusTab is null && !focusPinned) target = nearest;
        else target = FreePanes().DefaultIfEmpty(nearest).First();
        if (focusTab is not null)
        {
            tabs[target] = focusTab;
            placed.Add(focusTab);
        }
        else if (focusPinned)
        {
            kept[target] = focusedPane;
        }

        // 2. Other pinned panes keep their pane.
        foreach (var p in pinnedPanes.Order())
            if (p != focusedPane && p < paneCount && Pinned(p) && !Taken(p)) kept[p] = p;

        // 3. Running tabs keep the pane at their position.
        for (var i = 0; i < paneCount; i++)
            if (tabs[i] is null && kept[i] < 0 && positions[i] is { } t && isRunning(t) && placed.Add(t)) tabs[i] = t;

        // 4. Hidden running tabs: those that just lost their pane, then the caller's order.
        var queue = new Queue<T>();
        var queued = new HashSet<T>(placed);
        foreach (var t in currentTabs.Where((t, i) => t is not null && !Pinned(i)).OfType<T>().Concat(hiddenTabs))
            if (isRunning(t) && queued.Add(t)) queue.Enqueue(t);
        foreach (var i in FreePanes().ToList())
        {
            if (queue.Count == 0) break;
            var t = queue.Dequeue();
            tabs[i] = t;
            placed.Add(t);
        }

        // 5. Stopped tabs keep the pane at their position while it is free.
        for (var i = 0; i < paneCount; i++)
            if (tabs[i] is null && kept[i] < 0 && !Pinned(i) && positions[i] is { } t && !isRunning(t) && placed.Add(t)) tabs[i] = t;

        return new TerminalLayoutChangePlan<T>(tabs, kept, target);
    }
}

/// <summary>Result of <see cref="TerminalLayout.PlanPanes{T}"/> (#409).</summary>
public readonly record struct TerminalPanePlan<T>(IReadOnlyList<T?> Tabs, int FocusedPane) where T : class;

/// <summary>
/// Result of <see cref="TerminalLayout.PlanLayoutChange{T}"/> (#709): per new pane the tab to show (null: empty, or a kept pane),
/// the current pane whose model it keeps as it is (-1: none) and the focused pane.
/// </summary>
public readonly record struct TerminalLayoutChangePlan<T>(IReadOnlyList<T?> Tabs, IReadOnlyList<int> KeptPanes, int FocusedPane) where T : class;

/// <summary>One item in the terminal view's Layout dropdown (#399).</summary>
public sealed class TerminalLayoutChoice(TerminalLayoutSpec spec, bool fits, bool isEffective, bool isPreferred, Size minWindowSize, string? groupHeader = null)
{
    /// <summary>A caption shown above this item when it starts a group (the portrait-screen layouts, #435).</summary>
    public string? GroupHeader { get; } = groupHeader;
    public bool HasGroupHeader => GroupHeader is not null;
    public TerminalLayoutSpec Spec { get; } = spec;
    public string Id => Spec.Id;
    public string Label => Spec.Label;
    public bool IsEnabled { get; } = fits;
    public bool IsEffective { get; } = isEffective;
    public bool IsSavedBadgeVisible { get; } = isPreferred && !isEffective;
    public string? DisabledReason { get; } = fits ? null
        : Loc.Format("terminal.layout.tooSmall", (int)Math.Ceiling(minWindowSize.Width), (int)Math.Ceiling(minWindowSize.Height));
    public bool HasDisabledReason => DisabledReason is not null;
    public string? Tip => DisabledReason;
    public string AccessibleName => HasDisabledReason ? $"{Label} ({DisabledReason})" : Label;
}
