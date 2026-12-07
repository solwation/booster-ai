using Avalonia;

namespace BoosterAI;

/// <summary>One cell in a multi-pane terminal layout grid (#399).</summary>
public readonly record struct TerminalPaneSlot(int Column, int Row, int ColumnSpan = 1, int RowSpan = 1);

/// <summary>
/// One layout option for the embedded terminal view (#399): 1 pane (default), 2 side by side, 2 stacked, 3 panes (1 + 2),
/// 4 panes (2×2) or 6 panes (3×2). Each multi-pane layout requires every pane to have room for at least
/// <see cref="TerminalLayout.MinCols"/> × <see cref="TerminalLayout.MinRows"/> cells at the base terminal font size plus compact chrome;
/// <c>single</c> always fits.
/// </summary>
public sealed record TerminalLayoutSpec(string Id, string LabelKey, int Columns, int Rows, IReadOnlyList<TerminalPaneSlot> Slots)
{
    public int PaneCount => Slots.Count;
    public bool IsMulti => PaneCount > 1;
    public string Label => Loc.Get(LabelKey);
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

    /// <summary>Outer padding around TerminalView inside MainWindow (Border Padding="28,22,28,20"), used to express minimum window sizes.</summary>
    public const double WindowHorizontalPadding = 56, WindowVerticalPadding = 42;

    public static readonly TerminalLayoutSpec Single = new(SingleId, "terminal.layout.single", 1, 1, [new(0, 0)]);
    public static readonly TerminalLayoutSpec SplitH = new(SplitHId, "terminal.layout.splitH", 2, 1, [new(0, 0), new(1, 0)]);
    public static readonly TerminalLayoutSpec SplitV = new(SplitVId, "terminal.layout.splitV", 1, 2, [new(0, 0), new(0, 1)]);
    public static readonly TerminalLayoutSpec Three = new(ThreeId, "terminal.layout.three", 2, 2, [new(0, 0, 1, 2), new(1, 0), new(1, 1)]);
    public static readonly TerminalLayoutSpec Grid2x2 = new(Grid2x2Id, "terminal.layout.grid2x2", 2, 2, [new(0, 0), new(1, 0), new(0, 1), new(1, 1)]);
    public static readonly TerminalLayoutSpec Grid3x2 = new(Grid3x2Id, "terminal.layout.grid3x2", 3, 2, [new(0, 0), new(1, 0), new(2, 0), new(0, 1), new(1, 1), new(2, 1)]);

    /// <summary>All layouts in menu order.</summary>
    public static IReadOnlyList<TerminalLayoutSpec> All { get; } = [Single, SplitH, SplitV, Three, Grid2x2, Grid3x2];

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
        var paneW = Math.Ceiling(MinCols * cellWidth + PaneChromeWidth);
        var paneH = Math.Ceiling(MinRows * cellHeight + PaneChromeHeight);
        var w = layout.Columns * paneW + (layout.Columns - 1) * PaneGap;
        var h = OuterVerticalChrome + layout.Rows * paneH + (layout.Rows - 1) * PaneGap;
        return new Size(w, h);
    }

    /// <summary>Approximate minimum main-window client size (at 100 % zoom) for the disabled-item explanation.</summary>
    public static Size MinWindowSize(TerminalLayoutSpec layout, double cellWidth, double cellHeight)
    {
        var view = MinViewSize(layout, cellWidth, cellHeight);
        return !layout.IsMulti ? default : new Size(view.Width + WindowHorizontalPadding, view.Height + WindowVerticalPadding);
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
    /// it fits, otherwise the largest layout that fits (6 → 4 → 3 → 2 → 1, preferring the saved orientation for 2 panes).
    /// </summary>
    public static TerminalLayoutSpec Resolve(string? preferredId, Size viewSize, double cellWidth, double cellHeight)
    {
        var preferred = Get(preferredId);
        if (Fits(preferred, viewSize, cellWidth, cellHeight)) return preferred;
        TerminalLayoutSpec[] candidates = preferred.Id switch
        {
            Grid3x2Id => [Grid2x2, Three, SplitH, SplitV, Single],
            Grid2x2Id => [Three, SplitH, SplitV, Single],
            ThreeId => [SplitH, SplitV, Single],
            SplitVId => [SplitH, Single],
            SplitHId => [SplitV, Single],
            _ => [Single],
        };
        foreach (var c in candidates)
            if (Fits(c, viewSize, cellWidth, cellHeight)) return c;
        return Single;
    }
}

/// <summary>One item in the terminal view's Layout dropdown (#399).</summary>
public sealed class TerminalLayoutChoice(TerminalLayoutSpec spec, bool fits, bool isEffective, bool isPreferred, Size minWindowSize)
{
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
