using System.Runtime.CompilerServices;

namespace BoosterAI;

/// <summary>
/// What a row's hover preview draws of a tab's screen (#429): <paramref name="First"/> and <paramref name="Count"/> are the screen rows
/// shown, <paramref name="Cols"/> the columns they use and <paramref name="Scale"/> the font scale; <see cref="Empty"/>: nothing to show.
/// </summary>
public readonly record struct ThumbnailLayout(int First, int Count, int Cols, double Scale)
{
    public static readonly ThumbnailLayout Empty = new(0, 0, 0, 0);
    public bool IsEmpty => Count == 0;
}

/// <summary>
/// The hover preview of a tab row (#429): a scaled-down copy of the tab's latest screen. The rows without anything on them above and
/// below the screen's content are left out, as are the empty columns at the right, so a short screen is not a small drawing in a large
/// empty box; what is left is scaled to fit <see cref="MaxWidth"/> but never below <see cref="MinScale"/>, which keeps it readable (a
/// wider screen is cut at the right), and when it is too tall the latest rows are kept. The models behind the previews are kept per tab
/// (<see cref="ModelFor"/>), so hovering a row again goes on from where the last preview stopped instead of reading the tab again.
/// </summary>
public static class TerminalThumbnail
{
    public const double MaxWidth = 640, MaxHeight = 340, MinScale = 0.62;

    /// <summary>How often an open preview follows the tab's screen.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    /// <summary>Whether the row shows nothing: no visible character and no background colour (a diff line's colour counts).</summary>
    public static bool IsBlank(TermRow row) => UsedCols(row) == 0;

    /// <summary>The columns up to the row's last visible character or coloured cell.</summary>
    public static int UsedCols(TermRow row)
    {
        for (var i = row.Cells.Length - 1; i >= 0; i--)
        {
            var cell = row.Cells[i];
            if (cell.Bg.Kind != TermColorKind.Default) return i + 1;
            if (cell.Width != 0 && (cell.Flags & CellFlags.Hidden) == 0 && !string.IsNullOrWhiteSpace(cell.Text)) return i + Math.Max(1, (int)cell.Width);
        }
        return 0;
    }

    /// <summary>The screen's rows from its first to its last one with content; (0, 0) when the whole screen is blank.</summary>
    public static (int First, int Count) ContentRows(TerminalEmulator t)
    {
        var first = 0;
        while (first < t.Rows && IsBlank(t.Line(first))) first++;
        if (first == t.Rows) return (0, 0);
        var last = t.Rows - 1;
        while (last > first && IsBlank(t.Line(last))) last--;
        return (first, last - first + 1);
    }

    /// <summary>
    /// The rows, columns and scale to draw <paramref name="t"/> with, for cells of <paramref name="cellW"/> x <paramref name="cellH"/>
    /// at full size (<paramref name="scaledCellH"/>: a cell's height at a scale, which rounding may make differ from cellH times it).
    /// </summary>
    public static ThumbnailLayout Layout(TerminalEmulator t, double cellW, double cellH, double maxWidth = MaxWidth, double maxHeight = MaxHeight,
        double minScale = MinScale, Func<double, double>? scaledCellH = null)
    {
        var (first, count) = ContentRows(t);
        if (count == 0 || cellW <= 0 || cellH <= 0) return ThumbnailLayout.Empty;
        var cols = 0;
        for (var i = first; i < first + count; i++) cols = Math.Max(cols, UsedCols(t.Line(i)));
        cols = Math.Clamp(cols, 1, t.Cols);
        var scale = Math.Clamp(maxWidth / (cols * cellW), Math.Min(minScale, 1), 1);
        var rowH = scaledCellH?.Invoke(scale) ?? cellH * scale;
        var fit = Math.Max(1, (int)(maxHeight / rowH));
        // Too tall: the latest rows are what the preview is for.
        if (count > fit) { first += count - fit; count = fit; }
        return new(first, count, cols, scale);
    }

    /// <summary>The text of the rows a layout shows, trailing blanks removed (screen readers and tests).</summary>
    public static string Text(TerminalEmulator t, ThumbnailLayout layout) =>
        string.Join("\n", Enumerable.Range(layout.First, layout.Count).Select(i => t.Line(i).Text()));

    /// <summary>
    /// What the preview shows instead of the screen, or null when it shows the screen: the tab's starting, restarting or
    /// screen-fetching message, that it cannot be shown, or that nothing is on its screen yet.
    /// </summary>
    public static string? Placeholder(TerminalViewModel model, bool hasContent)
    {
        if (model.IsLoading) return model.LoadingText;
        if (model.NoMirror) return Loc.Get("tab.preview.nomirror");
        if (!model.HasMirror) return Loc.Get("terminal.waiting");
        return hasContent ? null : Loc.Get("tab.preview.empty");
    }

    private static readonly ConditionalWeakTable<TabViewModel, TerminalViewModel> Models = new();

    /// <summary>Screenshots replace the tab's model with an invented screen (--fake-thumbnail); nothing is read then.</summary>
    internal static Func<TabViewModel, TerminalViewModel>? SampleModels { get; set; }

    /// <summary>The preview model of <paramref name="tab"/>: the same one each time, so a new hover goes on where the last one stopped.</summary>
    public static TerminalViewModel ModelFor(TabViewModel tab) =>
        SampleModels?.Invoke(tab) ?? Models.GetValue(tab, TerminalViewModel.Preview);
}
