using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The terminal view keeps what each row draws between frames (#500): a frame after one changed cell shapes only that row again,
/// a kept row is never out of date (the emulator stamps every change of a row's cells), and a view that kept its rows draws
/// exactly what a new view draws.
/// </summary>
public sealed class TerminalRenderCacheTests
{
    private const string E = "\u001b";

    [Fact]
    public void HorizontalFramesUseOneItemPerVisibleRunOfTheSameColourAndWeight()
    {
        UiSession.Run(() =>
        {
            const int cols = 200, rows = 5;
            using var model = new TerminalViewModel(null, () => null);
            var t = model.Emulator;
            t.Resize(cols, rows);
            t.Feed($"{new string('─', cols)}\r\n{new string('━', cols)}\r\n{new string('═', cols)}\r\n"
                + $"──{E}[31m──━━══{E}[8m═{E}[28m══\r\n╭────╮");
            var (canvas, bitmap) = View(model, GridSize(cols, rows));
            using var _ = bitmap;
            bitmap.Render(canvas);
            for (var i = 0; i < 3; i++) Assert.Equal(1, canvas.CachedItemCount(t.Line(i)));
            Assert.Equal(5, canvas.CachedItemCount(t.Line(3)));
            Assert.Equal(3, canvas.CachedItemCount(t.Line(4)));
        });
    }

    [Fact]
    public void RoundedCornersReuseTheirPathsAtTheSameSizeAndScale()
    {
        UiSession.Run(() =>
        {
            var paint = new TerminalPaint();
            var size = new Size(7.8, 17);
            foreach (var corner in "╭╮╰╯")
            {
                var path = paint.PathFor(corner, size, 1);
                Assert.Same(path, paint.PathFor(corner, size, 1));
                Assert.NotSame(path, paint.PathFor(corner, size * 0.7, 0.7));
            }
        });
    }

    /// <summary>A framed screen full of short words, each in its own colour: what an agent CLI's busy screen costs to draw.</summary>
    private static string ColouredScreen(int cols, int rows)
    {
        var s = new StringBuilder($"{E}[H╭").Append('─', cols - 2).Append('╮');
        for (var r = 1; r < rows - 1; r++)
        {
            s.Append($"{E}[{r + 1};1H│ ");
            for (var (c, k) = (2, 0); c < cols - 12; c += 6, k++) s.Append($"{E}[38;5;{(k * 7 + r) % 200 + 20}mword{k % 10} ");
            s.Append($"{E}[0m{E}[{r + 1};{cols}H│");
        }
        return s.Append($"{E}[{rows};1H╰").Append('─', cols - 2).Append('╯').ToString();
    }

    private static (TerminalCanvas Canvas, RenderTargetBitmap Bitmap) View(TerminalViewModel model, Size size)
    {
        var canvas = new TerminalCanvas { Model = model };
        canvas.Measure(size);
        canvas.Arrange(new Rect(size));
        return (canvas, new RenderTargetBitmap(new PixelSize((int)size.Width, (int)size.Height)));
    }

    private static Size GridSize(int cols, int rows)
    {
        var (w, h) = TerminalCanvas.BaseCellMetrics();
        return new Size(Math.Ceiling(cols * w), rows * h);
    }

    [Fact]
    public void OneChangedCellOnAColouredScreenDrawsWithoutShapingTheScreenAgain()
    {
        var (bytes, ms) = UiSession.Run(() =>
        {
            const int cols = 160, rows = 50, frames = 40, perRound = 5;
            using var model = new TerminalViewModel(null, () => null);
            model.Emulator.Resize(cols, rows);
            model.Emulator.Feed(ColouredScreen(cols, rows));
            var (canvas, bitmap) = View(model, GridSize(cols, rows));
            using var _ = bitmap;
            void Frame(int i)
            {
                // A spinner: one cell changes between frames.
                model.Emulator.Feed($"{E}[{rows / 2};5H{i % 10}");
                bitmap.Render(canvas);
            }
            for (var i = 0; i < 5; i++) Frame(i);
            var before = GC.GetAllocatedBytesForCurrentThread();
            // The fastest of several rounds (#626): a loaded machine, a GC or a page-in stalls some rounds, a hang stalls them all.
            var best = double.MaxValue;
            for (var round = 0; round < frames / perRound; round++)
            {
                var watch = Stopwatch.StartNew();
                for (var i = 0; i < perRound; i++) Frame(round * perRound + i);
                best = Math.Min(best, watch.Elapsed.TotalMilliseconds / perRound);
            }
            return ((GC.GetAllocatedBytesForCurrentThread() - before) / frames, best);
        });
        // Before #500 a frame allocated 8 MiB and took 18 ms. The time is only a ceiling against a hang, so it takes the best round.
        Assert.True(bytes < 300 * 1024, $"{bytes / 1024.0:F0} KiB per frame");
        Assert.True(ms < 250, $"{ms:F1} ms per frame");
    }

    private static byte[] Pixels(TerminalCanvas canvas, RenderTargetBitmap bitmap)
    {
        bitmap.Render(canvas);
        var stride = bitmap.PixelSize.Width * 4;
        var pixels = new byte[stride * bitmap.PixelSize.Height];
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { bitmap.CopyPixels(new PixelRect(bitmap.PixelSize), pinned.AddrOfPinnedObject(), pixels.Length, stride); }
        finally { pinned.Free(); }
        return pixels;
    }

    [Fact]
    public void AViewThatKeptItsRowsDrawsWhatANewViewDraws()
    {
        UiSession.Run(() =>
        {
            const int cols = 60, rows = 12;
            using var model = new TerminalViewModel(null, () => null);
            var t = model.Emulator;
            t.Resize(cols, rows);
            t.Feed(ColouredScreen(cols, rows));
            t.Feed($"{E}[2;3H{E}[1mbold{E}[0m {E}[3mitalic{E}[0m {E}[4munderlined{E}[0m {E}[9mstruck{E}[0m {E}[53mover{E}[0m {E}[7minverse{E}[0m {E}[41m red {E}[0m"
                + $"{E}[3;3H┌─┬─┐ ┏━┳━┓ ╔═╦═╗ ╭─╮ ▀▄█▌▐░▒▓{E}[4;3H└─┴─┘ ┗━┻━┛ ╚═╩═╝ ╰─╯ https://example.com/path");
            var size = GridSize(cols, rows);
            var (kept, bitmap) = View(model, size);
            using var _ = bitmap;
            ((int, int) From, (int, int) To)? selection = null;
            void Same(string step, Size? at = null)
            {
                var (fresh, other) = View(model, at ?? size);
                using var __ = other;
                if (selection is { } s) fresh.Select(s.From, s.To);
                if (at is { } bounds) { kept.Measure(bounds); kept.Arrange(new Rect(bounds)); }
                var (a, b) = at is null ? (Pixels(kept, bitmap), Pixels(fresh, bitmap)) : (Pixels(kept, other), Pixels(fresh, other));
                Assert.True(a.AsSpan().SequenceEqual(b), step);
                // And the frame is not empty: the words are there.
                Assert.Contains(a, x => x != a[0]);
            }
            Same("the first frame");
            t.Feed($"{E}[6;5H7");
            Same("one cell changed");
            t.Feed($"{E}[2;3HPLAIN{E}[5;1H{E}[2K{E}[7;10H{E}[5P{E}[8;10H{E}[5@{E}[9;4H{E}[4X{E}[10;8Hé");
            Same("characters written, erased, deleted and inserted, a line erased, a combining mark added");
            selection = ((1, 4), (3, 20));
            kept.Select((1, 4), (3, 20));
            Same("a selection");
            selection = null;
            kept.Select((0, 0), (0, 0));
            Same("the selection gone");
            t.Feed($"{E}[{rows};1H\r\n{E}[32mnew line{E}[0m\r\nanother ┃ one");
            Same("lines scrolled into the scrollback");
            t.Feed($"{E}[3;8r{E}[3;1H{E}[2L{E}[5;1H{E}[M{E}[r{E}[2;1H{E}M{E}M{E}M");
            Same("lines inserted and deleted in a scroll region, and scrolled down");
            // A full scrollback gives its oldest row to the new line (#501): the row is new to the view all the same.
            for (var i = 0; i < TerminalEmulator.DefaultScrollback + 2 * rows; i++) t.Feed($"\r\n{E}[3{i % 7 + 1}mline {i}{E}[0m │");
            Assert.Equal(TerminalEmulator.DefaultScrollback, t.ScrollbackCount);
            Same("a full scrollback");
            t.Feed($"\r\none more\r\n{E}[4mand another{E}[0m");
            Same("rows taken from a full scrollback");
            t.Feed($"{E}[2;1H{E}[J");
            Same("the screen erased below");
            t.Feed($"{E}[?1049h{E}[2;2Halternate{E}[36m screen");
            Same("the alternate screen");
            t.Feed($"{E}[?1049l");
            Same("the main screen again");
            // A view smaller than the CLI's grid scales the font down; then the size comes back.
            Same("scaled down", new Size(Math.Ceiling(size.Width * 0.7), Math.Ceiling(size.Height * 0.7)));
            kept.Measure(size);
            kept.Arrange(new Rect(size));
            Same("the full size again");
            t.Resize(cols - 14, rows - 2);
            Same("fewer columns and rows");
            t.Resize(cols, rows);
            Same("the columns and rows back");
            t.Feed($"{E}#8");
            Same("the alignment pattern");
            var app = Application.Current!;
            var before = app.RequestedThemeVariant;
            try
            {
                foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                {
                    app.RequestedThemeVariant = variant;
                    kept.RefreshPalette();
                    t.Feed($"{E}[3;3H{E}[35mthemed {variant}{E}[0m");
                    Same($"the {variant} theme");
                }
            }
            finally { app.RequestedThemeVariant = before; }
        });
    }

    [Fact]
    public void EveryChangeOfARowsCellsStampsTheRow()
    {
        // Whatever the CLI sends, a row whose cells changed has a new version: a view may keep what it made of an unchanged row.
        string[] pieces =
        [
            "plain text ", "wide 日本語 ", "é", "\r\n", "\n", "\r", "\b", "\t", $"{E}[31m", $"{E}[0m", $"{E}[4;44m", $"{E}[7m",
            $"{E}[K", $"{E}[1K", $"{E}[2K", $"{E}[J", $"{E}[1J", $"{E}[2J", $"{E}[3X", $"{E}[2P", $"{E}[2@", $"{E}[L", $"{E}[2M", $"{E}[S", $"{E}[2T",
            $"{E}M", $"{E}D", $"{E}E", $"{E}#8", $"{E}[4h", $"{E}[4l", $"{E}[?1049h", $"{E}[?1049l", $"{E}[2;5r", $"{E}[r", $"{E}[?7l", $"{E}[?7h",
            $"{E}[3b", $"{E}(0qqx{E}(B", $"{E}]8;;https://example.com{E}\\link{E}]8;;{E}\\", $"{E}7", $"{E}8", $"{E}c",
        ];
        var random = new Random(500);
        var t = new TerminalEmulator(12, 6, scrollback: 8);
        for (var step = 0; step < 4000; step++)
        {
            var before = Enumerable.Range(-t.ScrollbackCount, t.ScrollbackCount + t.Rows).Select(t.Line)
                .Select(row => (Row: row, row.Version, Cells: (TermCell[])row.Cells.Clone())).ToList();
            var feed = random.Next(12) switch
            {
                0 => $"{E}[{random.Next(1, 8)};{random.Next(1, 14)}H",
                1 => $"{E}[{random.Next(1, 4)}{"ABCD"[random.Next(4)]}",
                _ => pieces[random.Next(pieces.Length)],
            };
            if (random.Next(60) == 0) t.Resize(random.Next(6, 16), random.Next(3, 8));
            else t.Feed(feed);
            foreach (var (row, version, cells) in before)
            {
                var same = cells.Length == row.Cells.Length && cells.AsSpan().SequenceEqual(row.Cells, CellComparer.Instance);
                Assert.True(same || row.Version != version, $"step {step}: {feed.Replace(E, "ESC")} changed a row without stamping it");
            }
        }
    }

    private sealed class CellComparer : IEqualityComparer<TermCell>
    {
        public static readonly CellComparer Instance = new();
        public bool Equals(TermCell a, TermCell b) =>
            a.Text == b.Text && a.Link == b.Link && a.Width == b.Width && a.Fg == b.Fg && a.Bg == b.Bg && a.Flags == b.Flags;
        public int GetHashCode(TermCell cell) => HashCode.Combine(cell.Text, cell.Width);
    }
}
