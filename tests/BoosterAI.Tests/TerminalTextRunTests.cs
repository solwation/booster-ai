using Avalonia.Media;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// How the terminal view batches a row's cells into text runs (#477): plain text keeps its blanks in one run, while underline,
/// strikethrough and overline stop at the last cell that carries them instead of running over the plain blank after them.
/// </summary>
public sealed class TerminalTextRunTests
{
    private const string E = "\u001b";

    private static readonly TerminalPalette Palette = new(
        Colors.Black, Colors.White, Colors.Orange, Colors.DimGray,
        [.. Enumerable.Range(0, 16).Select(i => Color.FromRgb((byte)(i * 16), (byte)(255 - i * 16), 128))]);

    /// <summary>The runs DrawRow makes of <paramref name="feed"/>'s first line, as (start, end) cell ranges.</summary>
    private static List<(int Start, int End)> Runs(string feed, int cols = 30)
    {
        var t = new TerminalEmulator(cols, 2);
        t.Feed(feed);
        var cells = t.Line(0).Cells;
        var runs = new List<(int, int)>();
        var x = 0;
        while (x < cols)
        {
            var cell = cells[x];
            if (cell.Text is null) { x++; continue; }
            var end = TerminalCanvas.TextRunEnd(Palette, cells, x + 1, cols, Palette.Colors(cell).Fg, cell.Flags & (CellFlags.Bold | CellFlags.Italic | CellFlags.Underline | CellFlags.Strike | CellFlags.Overline));
            runs.Add((x, end));
            x = end;
        }
        return runs;
    }

    [Fact]
    public void PlainTextKeepsItsBlanksInOneRun()
    {
        Assert.Equal([(0, 30)], Runs("one two  three"));
    }

    [Fact]
    public void AnUnderlineStopsAtTheLastUnderlinedCell()
    {
        // The issue's case: an underlined link followed by a plain space and plain text.
        Assert.Equal([(0, 18), (19, 30)], Runs(E + "[4mv2.4 release notes" + E + "[0m - see"));
        // An underlined run ending in an underlined space keeps it; the plain blanks after it are left out.
        Assert.Equal([(0, 4), (6, 30)], Runs(E + "[4mab b" + E + "[0m  cd"));
        Assert.Equal([(0, 3), (4, 30)], Runs(E + "[4mab " + E + "[0m cd"));
        // Underlined text at the end of a row: the erased blanks after it are plain.
        Assert.Equal([(0, 5)], Runs(E + "[4mnotes" + E + "[0m"));
    }

    [Fact]
    public void StrikethroughAndOverlineStopTheSameWay()
    {
        Assert.Equal([(0, 3), (4, 30)], Runs(E + "[9mold" + E + "[0m new"));
        Assert.Equal([(0, 3), (4, 30)], Runs(E + "[53mtop" + E + "[0m new"));
    }

    [Fact]
    public void AnUnderlinedBlankOfAnotherColourEndsTheRun()
    {
        Assert.Equal([(0, 2)], Runs(E + "[4;31mab" + E + "[32m " + E + "[0m"));
    }
}
