using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// A width change leaves the scrollback's lines as long as they are (#503): a narrower terminal blanks what it cuts off in place and
/// a wider one pads when a line is read. Copying, links and drawing read such lines as the lines of the terminal's width they stand for.
/// </summary>
public sealed class TerminalMixedWidthTests
{
    private const string E = "\u001b";
    private const string Url = "https://example.com/abcdefghijklmnop";

    /// <summary>Five lines printed 30 columns wide (the second wraps), all pushed into the scrollback of a four-row screen.</summary>
    private static TerminalEmulator Printed(TerminalEmulator t)
    {
        t.Feed($"{E}[32mgreen line one{E}[0m\r\nsee {Url} ok\r\n0123456789012345678日本語\r\n{E}[44mblue background here   {E}[0m\r\n{E}[4munder{E}[0m plain"
            + "\r\n\r\n\r\n\r\n\r\n\r\n");
        return t;
    }

    private static int LineOf(TerminalEmulator t, string start) =>
        Enumerable.Range(-t.ScrollbackCount, t.ScrollbackCount).First(i => t.Line(i).Text().StartsWith(start, StringComparison.Ordinal));

    [Fact]
    public void ANarrowerTerminalCutsScrollbackLinesAndAWiderOnePadsThem()
    {
        var t = Printed(new TerminalEmulator(30, 4));
        var see = LineOf(t, "see");
        Assert.Equal(Url, TerminalLink.At(t, see, 10));
        Assert.Equal(Url, TerminalLink.At(t, see + 1, 3));

        // Narrower: every line keeps its cells, the ones from column 20 on blank; a wide character cut in half is gone.
        t.Resize(20, 4);
        Assert.Equal(30, t.Line(see).Cells.Length);
        Assert.Equal("see https://example.", t.Line(see).Text());
        Assert.True(t.Line(see).Wrapped);
        Assert.Equal("0123456789012345678", t.Line(see + 2).Text());
        Assert.Equal((1, null), (t.Line(see + 2).Cells[19].Width, t.Line(see + 2).Cells[19].Text));
        Assert.Equal("blue background here", t.Line(see + 3).Text());
        Assert.Equal(TermColor.Index(4), t.Line(see + 3).Cell(19).Bg);
        Assert.Equal(TermColor.Default, t.Line(see + 3).Cell(20).Bg);
        // The wrapped line now ends at column 20, where its next line goes on: the text reads on across them.
        Assert.Equal("https://example.ghijklmnop", TerminalLink.At(t, see, 10));
        Assert.Equal("https://example.ghijklmnop", TerminalLink.At(t, see + 1, 3));
        Assert.Equal([(see, 4, 20), (see + 1, 0, 10)], TerminalLink.Visible(t, -t.ScrollbackCount, t.ScrollbackCount + t.Rows).Select(l => (l.Line, l.From, l.To)));

        // Wider again: what was cut stays cut, and the new columns are blank: the wrapped line no longer reaches its next line.
        t.Resize(40, 4);
        Assert.Equal(30, t.Line(see).Cells.Length);
        Assert.Equal("see https://example.", t.Line(see).Text());
        Assert.Equal((null, 1, TermColor.Default), (t.Line(see).Cell(35).Text, t.Line(see).Cell(35).Width, t.Line(see).Cell(35).Bg));
        Assert.Equal("https://example", TerminalLink.At(t, see, 10));
        Assert.Null(TerminalLink.At(t, see, 35));
        Assert.Null(TerminalLink.At(t, see + 1, 3));
        Assert.Equal([(see, 4, 19, "https://example")], TerminalLink.Visible(t, -t.ScrollbackCount, t.ScrollbackCount + t.Rows).Select(l => (l.Line, l.From, l.To, l.Url)));
        Assert.Equal("blue background here", t.Line(see + 3).Text());

        // New output is as wide as the terminal; the old lines stay as they are.
        t.Feed(new string('x', 40) + "\r\n\r\n\r\n\r\n\r\n");
        Assert.Equal(40, t.Line(LineOf(t, "xxx")).Cells.Length);
        Assert.Equal("see https://example.", t.Line(LineOf(t, "see")).Text());
    }

    [Fact]
    public void AWidthStepWithAFullScrollbackCopiesNothing()
    {
        var t = new TerminalEmulator(120, 40);
        var line = System.Text.Encoding.UTF8.GetBytes($"{E}[38;5;244m000000{E}[0m {new string('a', 112)}\r\n");
        for (var i = 0; i < TerminalEmulator.DefaultScrollback + 60; i++) t.Feed(line);
        Assert.Equal(TerminalEmulator.DefaultScrollback, t.ScrollbackCount);
        // Dragging a window edge: narrower column by column, then wider. Before #503 each step copied every line (23 MiB at this size).
        foreach (var cols in new[] { 119, 118, 117, 100, 101, 119, 120, 121, 140 })
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            t.Resize(cols, 40);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(bytes < 100 * 1024, $"{bytes / 1024.0:F0} KiB for {cols} columns");
        }
        // Fewer rows move lines into the scrollback as they are.
        foreach (var rows in new[] { 30, 20 })
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            t.Resize(140, rows);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(bytes < 100 * 1024, $"{bytes / 1024.0:F0} KiB for {rows} rows");
        }
        t.Resize(140, 40);
        // Cut at 100 columns, the narrowest: 7 characters of the number and its blank, then 93 of the 112 letters.
        Assert.Equal("000000 " + new string('a', 93), t.Line(-3000).Text());
        Assert.Equal(120, t.Line(-3000).Cells.Length);
        // A line of the screen gets its new columns when it is written to; until then they read as blanks.
        Assert.Equal("000000 " + new string('a', 93), t.Line(5).Text());
        Assert.Equal((120, null), (t.Line(5).Cells.Length, t.Line(5).Cell(139).Text));
        t.Feed($"{E}[6;140Hz");
        Assert.Equal((140, "z"), (t.Line(5).Cells.Length, t.Line(5).Cells[139].Text));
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
    public void SelectionCopyAndDrawingReadLinesOfMixedWidthAsLinesOfTheTerminalsWidth()
    {
        UiSession.Run(() =>
        {
            // The lines printed at 30 columns, cut at 20 and shown at 40; and the same visible lines printed at 40 columns.
            using var mixed = new TerminalViewModel(null, () => null);
            mixed.Emulator.Resize(30, 4);
            Printed(mixed.Emulator);
            mixed.Emulator.Resize(20, 4);
            mixed.Emulator.Resize(40, 4);
            using var plain = new TerminalViewModel(null, () => null);
            plain.Emulator.Resize(40, 4);
            plain.Emulator.Feed($"{E}[32mgreen line one{E}[0m\r\nsee https://example.\r\nghijklmnop ok\r\n0123456789012345678\r\n{E}[44mblue background here{E}[0m\r\n{E}[4munder{E}[0m plain"
                + "\r\n\r\n\r\n\r\n\r\n\r\n");
            Assert.Equal(plain.Emulator.ScrollbackCount, mixed.Emulator.ScrollbackCount);
            Assert.Contains(Enumerable.Range(-mixed.Emulator.ScrollbackCount, mixed.Emulator.ScrollbackCount), i => mixed.Emulator.Line(i).Cells.Length != 40);

            var (w, h) = TerminalCanvas.BaseCellMetrics();
            var size = new Size(Math.Ceiling(40 * w), 4 * h);
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)size.Width, (int)size.Height));
            var canvases = new[] { mixed, plain }.Select(model =>
            {
                var canvas = new TerminalCanvas { Model = model };
                canvas.Measure(size);
                canvas.Arrange(new Rect(size));
                return canvas;
            }).ToArray();
            var green = LineOf(mixed.Emulator, "green");
            Assert.Equal(green, LineOf(plain.Emulator, "green"));
            foreach (var back in new[] { -green, -green - 2, 1, 0 })
            {
                // From the middle of the first line shown to the middle of the third: the selection of a whole line is as wide as the terminal.
                var top = -Math.Min(back, mixed.Emulator.ScrollbackCount);
                foreach (var canvas in canvases)
                {
                    canvas.ScrollBy(back - 100000);
                    canvas.ScrollBy(back);
                    canvas.Select((top, 6), (top + 2, 8));
                }
                var (a, b) = (Pixels(canvases[0], bitmap), Pixels(canvases[1], bitmap));
                Assert.True(a.AsSpan().SequenceEqual(b), $"scrolled back {back} lines");
                if (back == -green) Assert.Contains(a, x => x != a[0]);
            }
            // Copy: the wrapped line joins its next line (the printed one has a line break there instead), blanks at the end dropped.
            canvases[0].Select((green, 6), (green + 4, 8));
            Assert.Equal("line one\nsee https://example.ghijklmnop ok\n0123456789012345678\nblue back", canvases[0].SelectedText());
            canvases[1].Select((green, 6), (green + 4, 8));
            Assert.Equal("line one\nsee https://example.\nghijklmnop ok\n0123456789012345678\nblue back", canvases[1].SelectedText());
        });
    }
}
