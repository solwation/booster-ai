using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#484: clicks reach the CLI as mouse reports while it has turned mouse reporting on; Shift still selects.</summary>
public sealed class TerminalMouseTests
{
    private const string E = "\u001b";

    private static TerminalEmulator Emulator(string setup, int cols = 80, int rows = 24)
    {
        var t = new TerminalEmulator(cols, rows);
        t.Feed(setup);
        return t;
    }

    [Fact]
    public void SgrReportsPressReleaseAndMotionWithOneBasedCells()
    {
        var t = Emulator(E + "[?1002h" + E + "[?1006h");
        Assert.Equal(E + "[<0;5;3M", TerminalMouse.Report(t, TerminalMouse.Left, 2, 4));
        Assert.Equal(E + "[<0;5;3m", TerminalMouse.Report(t, TerminalMouse.Left, 2, 4, release: true));
        Assert.Equal(E + "[<1;1;1M", TerminalMouse.Report(t, TerminalMouse.Middle, 0, 0));
        Assert.Equal(E + "[<32;7;3M", TerminalMouse.Report(t, TerminalMouse.Left, 2, 6, motion: true));
        Assert.Equal(E + "[<35;7;3M", TerminalMouse.Report(t, TerminalMouse.NoButton, 2, 6, motion: true));
        // SGR has no X10 limit on coordinates.
        Assert.Equal(E + "[<0;301;251M", TerminalMouse.Report(t, TerminalMouse.Left, 250, 300));
    }

    [Theory]
    [InlineData(KeyModifiers.Shift, 4)]
    [InlineData(KeyModifiers.Alt, 8)]
    [InlineData(KeyModifiers.Control, 16)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift, 28)]
    [InlineData(KeyModifiers.Meta, 0)]
    public void ModifiersAreInTheButtonCode(KeyModifiers mods, int bits)
    {
        Assert.Equal(bits, TerminalMouse.ModifierBits(mods));
        var t = Emulator(E + "[?1000h" + E + "[?1006h");
        Assert.Equal($"{E}[<{1 + bits};2;1m", TerminalMouse.Report(t, TerminalMouse.Middle, 0, 1, mods, release: true));
        var x10 = Emulator(E + "[?1000h");
        Assert.Equal(E + "[M" + (char)(32 + bits) + (char)34 + (char)33, TerminalMouse.Report(x10, TerminalMouse.Left, 0, 1, mods));
    }

    [Fact]
    public void X10ReportsReleaseAsButtonThreeAndCellsUpTo222()
    {
        var t = Emulator(E + "[?1000h");
        Assert.Equal(E + "[M" + (char)32 + (char)38 + (char)36, TerminalMouse.Report(t, TerminalMouse.Left, 3, 5));
        Assert.Equal(E + "[M" + (char)35 + (char)38 + (char)36, TerminalMouse.Report(t, TerminalMouse.Middle, 3, 5, release: true));
        Assert.Equal(E + "[M" + (char)(32 + 16 + 3) + (char)33 + (char)33, TerminalMouse.Report(t, TerminalMouse.Left, 0, 0, KeyModifiers.Control, release: true));
        Assert.Equal(E + "[M" + (char)64 + (char)255 + (char)255, TerminalMouse.Report(t, TerminalMouse.Left, 222, 222, motion: true));
        Assert.Null(TerminalMouse.Report(t, TerminalMouse.Left, 0, 223));
        Assert.Null(TerminalMouse.Report(t, TerminalMouse.Left, 223, 0));
    }

    [Fact]
    public void NothingIsReportedWithoutMouseReportingOrForNegativeCells()
    {
        Assert.Null(TerminalMouse.Report(Emulator(""), TerminalMouse.Left, 0, 0));
        Assert.Null(TerminalMouse.Report(Emulator(E + "[?1006h"), TerminalMouse.Left, 0, 0));
        Assert.Null(TerminalMouse.Report(Emulator(E + "[?1000h" + E + "[?1000l"), TerminalMouse.Left, 0, 0));
        Assert.Null(TerminalMouse.Report(Emulator(E + "[?1000h" + E + "[?1006h"), TerminalMouse.Left, -1, 0));
        Assert.Null(TerminalMouse.Report(Emulator(E + "[?1000h"), TerminalMouse.Left, 0, -1));
    }

    [Theory]
    [InlineData(1000, false, false)]
    [InlineData(1000, true, false)]
    [InlineData(1002, false, false)]
    [InlineData(1002, true, true)]
    [InlineData(1003, false, true)]
    [InlineData(1003, true, true)]
    public void MotionIsReportedAt1002WithAButtonAndAt1003Always(int mode, bool held, bool reported) =>
        Assert.Equal(reported, TerminalMouse.ReportsMotion(Emulator($"{E}[?{mode}h"), held));

    // ---- The canvas ----

    private static void WithCanvas(string setup, Action<Window, TerminalCanvas, List<string>, (double W, double H)> work) => UiSession.Run(() =>
    {
        using var model = new TerminalViewModel(null, () => null);
        model.Emulator.Feed(setup);
        var sent = new List<string>();
        var canvas = new TerminalCanvas { Model = model, SendInput = sent.Add };
        var window = new Window { Width = 900, Height = 500, Content = canvas };
        window.Show();
        try
        {
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            work(window, canvas, sent, TerminalCanvas.BaseCellMetrics());
        }
        finally { window.Close(); }
    });

    private static Point Cell(int row, int col, (double W, double H) cell) => new((col + 0.5) * cell.W, (row + 0.5) * cell.H);

    [Fact]
    public void ClicksAndDragsGoToTheCliAndShiftStillSelects() => WithCanvas(E + "[?1002h" + E + "[?1006h" + "hello world",
        (window, canvas, sent, cell) =>
        {
            window.MouseDown(Cell(0, 2, cell), MouseButton.Left);
            window.MouseUp(Cell(0, 2, cell), MouseButton.Left);
            Assert.Equal(new[] { E + "[<0;3;1M", E + "[<0;3;1m" }, sent);
            Assert.True(canvas.IsFocused);
            Assert.Null(canvas.SelectedText());

            sent.Clear();
            window.MouseDown(Cell(0, 0, cell), MouseButton.Left, RawInputModifiers.Control);
            window.MouseMove(Cell(0, 0, cell) + new Vector(1, 0), RawInputModifiers.Control);
            window.MouseMove(Cell(1, 4, cell), RawInputModifiers.Control);
            window.MouseUp(Cell(1, 4, cell), MouseButton.Left, RawInputModifiers.Control);
            // Ctrl in the button code; a move within the same cell is not reported again.
            Assert.Equal(new[] { E + "[<16;1;1M", E + "[<48;5;2M", E + "[<16;5;2m" }, sent);
            Assert.Null(canvas.SelectedText());

            sent.Clear();
            window.MouseDown(Cell(3, 3, cell), MouseButton.Middle);
            window.MouseUp(Cell(3, 3, cell), MouseButton.Middle);
            Assert.Equal(new[] { E + "[<1;4;4M", E + "[<1;4;4m" }, sent);

            // 1002 reports no motion without a button.
            sent.Clear();
            window.MouseMove(Cell(5, 5, cell));
            Assert.Empty(sent);

            window.MouseDown(Cell(0, 0, cell), MouseButton.Left, RawInputModifiers.Shift);
            window.MouseMove(Cell(0, 4, cell), RawInputModifiers.Shift);
            window.MouseUp(Cell(0, 4, cell), MouseButton.Left, RawInputModifiers.Shift);
            Assert.Equal("hello", canvas.SelectedText());
            Assert.Empty(sent);
        });

    [Fact]
    public void Mode1003ReportsMovesWithoutAButtonAndX10WithoutSgr() => WithCanvas(E + "[?1003h",
        (window, canvas, sent, cell) =>
        {
            window.MouseMove(Cell(1, 1, cell));
            window.MouseMove(Cell(1, 1, cell) + new Vector(1, 1));
            window.MouseDown(Cell(1, 1, cell), MouseButton.Left);
            window.MouseUp(Cell(1, 1, cell), MouseButton.Left);
            Assert.Equal(new[]
            {
                E + "[M" + (char)(32 + 35) + (char)34 + (char)34,
                E + "[M" + (char)32 + (char)34 + (char)34,
                E + "[M" + (char)35 + (char)34 + (char)34,
            }, sent);
        });

    [Fact]
    public void ClicksOutsideTheGridOrInTheScrollbackAreNotReported() => WithCanvas(
        string.Concat(Enumerable.Range(0, 60).Select(i => $"line {i}\r\n")) + E + "[?1000h" + E + "[?1006h",
        (window, canvas, sent, cell) =>
        {
            var model = canvas.Model!;
            Assert.True(model.Emulator.Cols * cell.W < 899, "the grid leaves blank canvas space");
            window.MouseDown(new Point(899, cell.H / 2), MouseButton.Left);
            window.MouseUp(new Point(899, cell.H / 2), MouseButton.Left);
            Assert.Empty(sent);

            window.KeyPressQwerty(PhysicalKey.PageUp, RawInputModifiers.Shift);
            window.MouseDown(Cell(0, 0, cell), MouseButton.Left);
            window.MouseMove(Cell(0, 3, cell));
            window.MouseUp(Cell(0, 3, cell), MouseButton.Left);
            Assert.Empty(sent);
            // Scrolled back the view selects as without mouse reporting.
            Assert.Equal("line", canvas.SelectedText());
        });

    [Fact]
    public void WithoutMouseReportingDraggingSelectsAndClicksSendNothing() => WithCanvas("hello world",
        (window, canvas, sent, cell) =>
        {
            window.MouseDown(Cell(0, 6, cell), MouseButton.Left);
            window.MouseMove(Cell(0, 10, cell));
            window.MouseUp(Cell(0, 10, cell), MouseButton.Left);
            Assert.Equal("world", canvas.SelectedText());
            window.MouseDown(Cell(0, 1, cell), MouseButton.Middle);
            window.MouseUp(Cell(0, 1, cell), MouseButton.Middle);
            Assert.Empty(sent);
            Assert.Equal("world", canvas.SelectedText());
        });
}
