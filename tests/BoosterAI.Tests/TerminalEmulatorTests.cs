using Avalonia.Input;
using Avalonia.Media;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The embedded terminal view's emulator (#367): the VT/xterm sequences the agent CLIs use (cursor, erase, scroll regions, colours,
/// alternate screen, wide characters, synchronized output, scrollback), a recording of Claude Code, the key encoding and the
/// theme colours with their contrast rule.
/// </summary>
public sealed class TerminalEmulatorTests
{
    private const string E = "\u001b";

    private static TerminalEmulator Term(string feed, int cols = 20, int rows = 5)
    {
        var t = new TerminalEmulator(cols, rows);
        t.Feed(feed);
        return t;
    }

    [Fact]
    public void TextWrapsAndTheCursorMovesAsXtermDoes()
    {
        var t = Term("hello\r\nworld");
        Assert.Equal("hello\nworld\n\n\n", t.ScreenText());
        Assert.Equal((5, 1), (t.CursorX, t.CursorY));
        // CUP is 1-based, CUU/CUD/CUF/CUB stop at the edges, CHA and VPA set one axis.
        t.Feed(E + "[3;4HX" + E + "[10AY" + E + "[2BZ" + E + "[100C!" + E + "[1G<" + E + "[5d_");
        Assert.Equal("hellY", t.Line(0).Text());
        Assert.Equal("<  X Z", t.Line(2).Text(0, 6));
        Assert.Equal("!", t.Line(2).Text(19));
        Assert.Equal(" _", t.Line(4).Text());
        // Autowrap: the 21st character goes to the next line, which is marked as a continuation.
        var w = Term(new string('a', 20) + "b");
        Assert.Equal(new string('a', 20), w.Line(0).Text());
        Assert.True(w.Line(0).Wrapped);
        Assert.Equal("b", w.Line(1).Text());
        // Save and restore (ESC 7 / ESC 8 and CSI s / CSI u), backspace and tab stops.
        var s = Term("ab" + E + "7" + E + "[4;1Hzz" + E + "8c\bd\tx");
        Assert.Equal("abd     x", s.Line(0).Text());
    }

    [Fact]
    public void EraseInsertAndDeleteWorkOnCharactersAndLines()
    {
        var t = Term("0123456789\r\nabcdefghij\r\nABCDEFGHIJ", cols: 10, rows: 4);
        t.Feed(E + "[1;5H" + E + "[K"); // to the end of the line
        Assert.Equal("0123", t.Line(0).Text());
        t.Feed(E + "[2;5H" + E + "[1K"); // to the start, the cursor's cell included
        Assert.Equal("     fghij", t.Line(1).Text());
        t.Feed(E + "[3;3H" + E + "[2P" + E + "[1@" + E + "[2X"); // delete 2, insert 1 blank, erase 2
        Assert.Equal("AB  FGHIJ", t.Line(2).Text());
        t.Feed(E + "[2;1H" + E + "[L"); // insert a line: the last one falls off
        Assert.Equal("0123\n\n     fghij\nAB  FGHIJ", t.ScreenText());
        t.Feed(E + "[1;1H" + E + "[2M"); // delete two lines
        Assert.Equal("     fghij\nAB  FGHIJ\n\n", t.ScreenText());
        t.Feed(E + "[2;3H" + E + "[J"); // below, from the cursor
        Assert.Equal("     fghij\nAB\n\n", t.ScreenText());
        t.Feed(E + "[2J");
        Assert.Equal("\n\n\n", t.ScreenText());
        // An erase takes the current background (BCE).
        t.Feed(E + "[44m" + E + "[2K");
        Assert.Equal(TermColor.Index(4), t.Line(1).Cells[0].Bg);
    }

    [Fact]
    public void AScrollRegionScrollsOnlyItsLinesAndTheTopOfTheScreenGoesToTheScrollback()
    {
        var t = Term("1\r\n2\r\n3\r\n4\r\n5", cols: 5, rows: 5);
        t.Feed(E + "[2;4r" + E + "[4;1H\nX");
        Assert.Equal("1\n3\n4\nX\n5", t.ScreenText());
        Assert.Equal(0, t.ScrollbackCount);
        t.Feed(E + "[2;1H" + E + "MY"); // reverse index at the region's top scrolls it down
        Assert.Equal("1\nY\n3\n4\n5", t.ScreenText());
        t.Feed(E + "[r" + E + "[5;1H\n\n");
        Assert.Equal(2, t.ScrollbackCount);
        Assert.Equal("1", t.Line(-2).Text());
        Assert.Equal("Y", t.Line(-1).Text());
        // ED 3 clears the scrollback (Claude Code clears with ESC [2J ESC [3J).
        t.Feed(E + "[3J");
        Assert.Equal(0, t.ScrollbackCount);
    }

    [Fact]
    public void SgrSetsSixteen256AndTrueColoursAndTheAttributes()
    {
        var t = Term(E + "[1;3;4;31;42mA" + E + "[22;23;24;39;49;7mB" + E + "[0;38;5;208;48;5;17mC" + E + "[38;2;10;20;30;48:2::40:50:60mD"
            + E + "[38:5:99m" + E + "[93;104mE" + E + "[2;9mF" + E + "[mG");
        var c = t.Line(0).Cells;
        Assert.Equal((TermColor.Index(1), TermColor.Index(2), CellFlags.Bold | CellFlags.Italic | CellFlags.Underline), (c[0].Fg, c[0].Bg, c[0].Flags));
        Assert.Equal((TermColor.Default, TermColor.Default, CellFlags.Inverse), (c[1].Fg, c[1].Bg, c[1].Flags));
        Assert.Equal((TermColor.Index(208), TermColor.Index(17)), (c[2].Fg, c[2].Bg));
        Assert.Equal((TermColor.Rgb(10, 20, 30), TermColor.Rgb(40, 50, 60)), (c[3].Fg, c[3].Bg));
        Assert.Equal((TermColor.Index(11), TermColor.Index(12)), (c[4].Fg, c[4].Bg));
        Assert.Equal(CellFlags.Dim | CellFlags.Strike, c[5].Flags);
        Assert.Equal((TermColor.Default, CellFlags.None), (c[6].Fg, c[6].Flags));
        // CSI > 4;2 m (modifyOtherKeys) is no SGR.
        var k = Term(E + "[31m" + E + "[>4;2mx");
        Assert.Equal(TermColor.Index(1), k.Line(0).Cells[0].Fg);
    }

    [Fact]
    public void TheAlternateScreenKeepsTheMainScreenAndItsCursor()
    {
        var t = Term("main\r\nline", cols: 10, rows: 3);
        t.Feed(E + "[?1049h");
        Assert.True(t.AltScreen);
        Assert.Equal("\n\n", t.ScreenText());
        t.Feed(E + "[2;2Hfull screen");
        t.Feed(E + "[?1049l");
        Assert.False(t.AltScreen);
        Assert.Equal("main\nline\n", t.ScreenText());
        Assert.Equal((4, 1), (t.CursorX, t.CursorY));
        // Scrolling on the alternate screen never fills the scrollback.
        t.Feed(E + "[?1049h\n\n\n\n\n" + E + "[?1049l");
        Assert.Equal(0, t.ScrollbackCount);
        // 47 switches without clearing; 1047 clears.
        t.Feed(E + "[?47hX" + E + "[?47l" + E + "[?47h");
        Assert.Contains("X", t.ScreenText());
        t.Feed(E + "[?1047l" + E + "[?1047h");
        Assert.DoesNotContain("X", t.ScreenText());
    }

    [Fact]
    public void WideAndCombiningCharactersTakeTheirCells()
    {
        var t = Term("a漢b😀c", cols: 10, rows: 2);
        var c = t.Line(0).Cells;
        Assert.Equal(("a", 1), (c[0].Text, c[0].Width));
        Assert.Equal(("漢", 2), (c[1].Text, c[1].Width));
        Assert.Equal(0, c[2].Width);
        Assert.Equal("b", c[3].Text);
        Assert.Equal(("😀", 2), (c[4].Text, c[4].Width));
        Assert.Equal("c", c[6].Text);
        Assert.Equal(7, t.CursorX);
        Assert.Equal("a漢b😀c", t.Line(0).Text());
        // A combining accent joins the letter before it; Claude Code's ⏺ and box drawing are one cell.
        var m = Term("éx⏺─", cols: 10, rows: 1);
        Assert.Equal("é", m.Line(0).Cells[0].Text);
        Assert.Equal("x", m.Line(0).Cells[1].Text);
        Assert.Equal(4, m.CursorX);
        // A wide character that does not fit at the end of the line goes to the next; overwriting half of one clears it.
        var w = Term("123456789漢", cols: 10, rows: 2);
        Assert.Equal("123456789", w.Line(0).Text());
        Assert.Equal("漢", w.Line(1).Text());
        w.Feed(E + "[2;2Hx");
        Assert.Equal(" x", w.Line(1).Text());
        // UTF-8 split across two feeds, and an invalid byte.
        var u = new TerminalEmulator(10, 1);
        u.Feed([0xE6, 0xBC]);
        u.Feed([0xA2, 0xFF, (byte)'!']);
        Assert.Equal("漢�!", u.Line(0).Text());
    }

    [Fact]
    public void ModesTheViewNeedsAreTracked()
    {
        var t = Term(E + "[?1h" + E + "[?2004h" + E + "[?2026h" + E + "[?25l" + E + "[?1002h" + E + "[?1006h" + E + "=" + E + "]0;Atlas" + "\u0007");
        Assert.True(t.AppCursorKeys && t.BracketedPaste && t.SyncOutput && t.AppKeypad && t.SgrMouse);
        Assert.False(t.CursorVisible);
        Assert.Equal(1002, t.MouseMode);
        Assert.Equal("Atlas", t.Title);
        t.Feed(E + "[?1l" + E + "[?2004l" + E + "[?2026l" + E + "[?25h" + E + "[?1002l" + E + ">" + E + "]2;Boreal" + E + "\\");
        Assert.False(t.AppCursorKeys || t.BracketedPaste || t.SyncOutput || t.AppKeypad);
        Assert.True(t.CursorVisible);
        Assert.Equal(0, t.MouseMode);
        Assert.Equal("Boreal", t.Title);
        // DCS and APC strings, and the kitty keyboard push (CSI > 5 u), leave nothing on the screen.
        var s = Term(E + "P1$r0m" + E + "\\" + E + "_Gignored" + E + "\\" + E + "[>5u" + E + "[<u" + "ok");
        Assert.Equal("ok", s.Line(0).Text());
        // DEC special graphics: ESC ( 0 draws lines, ESC ( B goes back.
        var g = Term(E + "(0lqk" + E + "(Bq");
        Assert.Equal("┌─┐q", g.Line(0).Text());
    }

    [Fact]
    public void ASmallerScreenKeepsTheCursorLineAndMovesTheTopIntoTheScrollback()
    {
        var t = Term("1\r\n2\r\n3\r\n4\r\n5", cols: 10, rows: 5);
        t.Resize(8, 3);
        Assert.Equal("3\n4\n5", t.ScreenText());
        Assert.Equal(2, t.ScrollbackCount);
        Assert.Equal((1, 2), (t.CursorX, t.CursorY));
        t.Resize(12, 4);
        Assert.Equal("3\n4\n5\n", t.ScreenText());
        // A line keeps its cells until it is written to (#503); the new columns read as blanks.
        Assert.Equal((10, null), (t.Line(0).Cells.Length, t.Line(0).Cell(11).Text));
        t.Feed(E + "[1;12Hx");
        Assert.Equal((12, "x"), (t.Line(0).Cells.Length, t.Line(0).Cells[11].Text));
        Assert.Equal("3          x", t.Line(0).Text());
    }

    /// <summary>Claude Code 2.1.336's start screen (its folder trust dialog), recorded by a real bs_pty at 100 x 30.</summary>
    [Fact]
    public void ClaudeCodesRecordedStartScreenPlaysBack()
    {
        var t = new TerminalEmulator(100, 30);
        t.Feed(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-trust.ansi")));
        var screen = t.ScreenText();
        Assert.Contains("Accessing workspace:", screen);
        Assert.Contains("/srv/atlas", screen);
        Assert.Contains("Quick safety check: Is this a project you created or one you trust?", screen);
        Assert.Contains(" ❯ No, exit\n   Yes, I trust this folder", screen);
        // The recording ends with two Ctrl+C: the dialog's last frame and the message claude printed after it.
        Assert.Contains("Claude Code didn't start because this folder isn't trusted.", screen);
        // It turned bracketed paste and synchronized output off again as it exited.
        Assert.False(t.BracketedPaste);
        Assert.False(t.SyncOutput);
        // The rule line is drawn in colour 220 across the width.
        var rule = Enumerable.Range(0, 30).Select(t.Line).First(r => r.Text().StartsWith('─'));
        Assert.Equal(TermColor.Index(220), rule.Cells[0].Fg);
    }

    [Theory]
    [InlineData(Key.Enter, KeyModifiers.None, false, "\r")]
    [InlineData(Key.Enter, KeyModifiers.Shift, false, "\u001b\r")]
    [InlineData(Key.Enter, KeyModifiers.Control, false, "\n")]
    [InlineData(Key.Escape, KeyModifiers.None, false, "\u001b")]
    [InlineData(Key.Tab, KeyModifiers.None, false, "\t")]
    [InlineData(Key.Tab, KeyModifiers.Shift, false, "\u001b[Z")]
    [InlineData(Key.Back, KeyModifiers.None, false, "\u007f")]
    [InlineData(Key.Back, KeyModifiers.Control, false, "\b")]
    [InlineData(Key.Up, KeyModifiers.None, false, "\u001b[A")]
    [InlineData(Key.Up, KeyModifiers.None, true, "\u001bOA")]
    [InlineData(Key.Left, KeyModifiers.Control, true, "\u001b[1;5D")]
    [InlineData(Key.Right, KeyModifiers.Shift | KeyModifiers.Alt, false, "\u001b[1;4C")]
    [InlineData(Key.Left, KeyModifiers.Alt, false, "\u001b[1;3D")]
    [InlineData(Key.Home, KeyModifiers.None, false, "\u001b[H")]
    [InlineData(Key.End, KeyModifiers.None, true, "\u001bOF")]
    [InlineData(Key.Delete, KeyModifiers.None, false, "\u001b[3~")]
    [InlineData(Key.PageUp, KeyModifiers.Control, false, "\u001b[5;5~")]
    [InlineData(Key.F1, KeyModifiers.None, false, "\u001bOP")]
    [InlineData(Key.F5, KeyModifiers.None, false, "\u001b[15~")]
    [InlineData(Key.F12, KeyModifiers.Shift, false, "\u001b[24;2~")]
    [InlineData(Key.C, KeyModifiers.Control, false, "\u0003")]
    [InlineData(Key.A, KeyModifiers.Control | KeyModifiers.Shift, false, "\u0001")]
    [InlineData(Key.Space, KeyModifiers.Control, false, "\0")]
    [InlineData(Key.OemCloseBrackets, KeyModifiers.Control, false, "\u001d")]
    [InlineData(Key.B, KeyModifiers.Alt, false, "\u001bb")]
    [InlineData(Key.B, KeyModifiers.Alt | KeyModifiers.Shift, false, "\u001bB")]
    [InlineData(Key.D2, KeyModifiers.Control | KeyModifiers.Alt, false, null)] // AltGr+2 types @ on a Swedish keyboard
    [InlineData(Key.A, KeyModifiers.None, false, null)]
    [InlineData(Key.A, KeyModifiers.Shift, false, null)]
    public void KeysAreEncodedAsXtermSendsThem(Key key, KeyModifiers modifiers, bool appCursor, string? expected) =>
        Assert.Equal(expected, TerminalInput.Encode(key, modifiers, appCursor));

    /// <summary>#528: with extended keys on, only Ctrl+Enter changes; every other key keeps what it sent before.</summary>
    [Theory]
    [InlineData(Key.Enter, KeyModifiers.Control, "\u001b[13;5u")]
    [InlineData(Key.Enter, KeyModifiers.Control | KeyModifiers.Shift, "\u001b[13;6u")]
    [InlineData(Key.Enter, KeyModifiers.None, "\r")]
    [InlineData(Key.Enter, KeyModifiers.Shift, "\u001b\r")]
    [InlineData(Key.Enter, KeyModifiers.Alt, "\u001b\r")]
    [InlineData(Key.J, KeyModifiers.Control, "\n")]
    [InlineData(Key.Escape, KeyModifiers.None, "\u001b")]
    public void ExtendedKeysTellCtrlEnterFromCtrlJ(Key key, KeyModifiers modifiers, string expected) =>
        Assert.Equal(expected, TerminalInput.Encode(key, modifiers, extendedKeys: true));

    [Fact]
    public void TheCliTurnsExtendedKeysOnAndOff()
    {
        var t = new TerminalEmulator(20, 5);
        var replies = new List<string>();
        t.Reply += replies.Add;
        bool After(string output) { t.Feed(output); return t.ExtendedKeys; }
        Assert.False(After("\u001b[?u"));
        // As Claude Code starts and exits.
        Assert.True(After("\u001b[<u\u001b[>5u\u001b[>4;2m\u001b[?u"));
        Assert.False(After("\u001b[>4m\u001b[<u"));
        Assert.Equal(["\u001b[?0u", "\u001b[?1u"], replies);
        // Nested programs: each takes back its own; a pop too many is harmless.
        Assert.True(After("\u001b[>1u\u001b[>0u\u001b[<u"));
        Assert.False(After("\u001b[<9u"));
        // Set, add and remove flags.
        Assert.True(After("\u001b[=1u"));
        Assert.True(After("\u001b[=4;2u"));
        Assert.False(After("\u001b[=1;3u"));
        // The alternate screen has its own, and a reset clears both.
        Assert.True(After("\u001b[=1u"));
        Assert.False(After("\u001b[?1049h"));
        Assert.True(After("\u001b[?1049l"));
        Assert.False(After("\u001bc"));
        // The cursor position restore, the same letter without a prefix, is untouched.
        t.Feed("\u001b[2;3H\u001b[s\u001b[H\u001b[u");
        Assert.Equal((2, 1), (t.CursorX, t.CursorY));
    }

    [Theory]
    [InlineData(Key.PageUp, KeyModifiers.Control, -1)]
    [InlineData(Key.PageDown, KeyModifiers.Control, 1)]
    [InlineData(Key.PageDown, KeyModifiers.Control | KeyModifiers.Meta, 1)]
    [InlineData(Key.Tab, KeyModifiers.Control, 1)]
    [InlineData(Key.Tab, KeyModifiers.Control | KeyModifiers.Shift, -1)]
    // Everything else still reaches the agent: Alt+arrows move a word in Claude Code, Codex, Gemini CLI and bash (#380).
    [InlineData(Key.Left, KeyModifiers.Alt, 0)]
    [InlineData(Key.Right, KeyModifiers.Alt, 0)]
    [InlineData(Key.Up, KeyModifiers.Alt, 0)]
    [InlineData(Key.PageUp, KeyModifiers.None, 0)]
    [InlineData(Key.PageUp, KeyModifiers.Shift, 0)]
    [InlineData(Key.PageDown, KeyModifiers.Control | KeyModifiers.Shift, 0)]
    [InlineData(Key.PageDown, KeyModifiers.Control | KeyModifiers.Alt, 0)]
    [InlineData(Key.PageUp, KeyModifiers.Control | KeyModifiers.Alt, 0)] // #644: the pane step's keys
    [InlineData(Key.Tab, KeyModifiers.None, 0)]
    [InlineData(Key.Tab, KeyModifiers.Shift, 0)]
    [InlineData(Key.F4, KeyModifiers.Alt, 0)]
    [InlineData(Key.W, KeyModifiers.Control | KeyModifiers.Shift, 0)]
    public void TheTabShortcutIsCtrlPageUpDownOrCtrlTab(Key key, KeyModifiers modifiers, int step) =>
        Assert.Equal(step, TerminalInput.TabStep(key, modifiers));

    [Theory]
    // The cycle (#387): main page (null), a, c, e; b and d have no terminal.
    [InlineData(null, 1, "a")]  // the main page opens the first tab with a terminal
    [InlineData(null, -1, "e")] // or the last
    [InlineData("a", 1, "c")]
    [InlineData("c", 1, "e")]
    [InlineData("e", 1, null)]  // from the last back to the main page
    [InlineData("a", -1, null)] // and from the first
    [InlineData("e", -1, "c")]
    [InlineData("c", -1, "a")]
    [InlineData("b", 1, "c")]  // from a tab that has none (it lost its terminal while shown)
    [InlineData("b", -1, "a")]
    [InlineData("d", 1, "e")]
    [InlineData("x", 1, "a")]  // a tab no longer listed counts as the main page
    [InlineData("x", -1, "e")]
    public void TheTabStepWalksTheMainPageAndTheTabsWithATerminal(string? current, int step, string? expected)
    {
        string[] tabs = ["a", "b", "c", "d", "e"];
        Assert.Equal(expected, TerminalInput.StepTab(tabs, current, step, t => t is not ("b" or "d")));
    }

    [Fact]
    public void TheTabStepWalksTheWholeCycleBothWays()
    {
        string[] tabs = ["a", "b", "c"];
        string? at = null;
        var forward = new List<string?>();
        for (var i = 0; i < 6; i++) forward.Add(at = TerminalInput.StepTab(tabs, at, 1, _ => true));
        Assert.Equal(["a", "b", "c", null, "a", "b"], forward);
        at = null;
        var back = new List<string?>();
        for (var i = 0; i < 6; i++) back.Add(at = TerminalInput.StepTab(tabs, at, -1, _ => true));
        Assert.Equal(["c", "b", "a", null, "c", "b"], back);
    }

    [Fact]
    public void TheTabStepWithoutAnotherTerminalGoesToTheMainPage()
    {
        string[] tabs = ["a", "b"];
        // The only tab with a terminal: both ways lead to the main page.
        Assert.Null(TerminalInput.StepTab(tabs, "a", 1, t => t == "a"));
        Assert.Null(TerminalInput.StepTab(tabs, "a", -1, t => t == "a"));
        // The main page without a tab with a terminal stays (the shortcut does nothing there).
        Assert.Null(TerminalInput.StepTab(tabs, null, 1, _ => false));
        Assert.Null(TerminalInput.StepTab(tabs, null, -1, _ => false));
        Assert.Null(TerminalInput.StepTab(Array.Empty<string>(), null, 1, _ => true));
        Assert.Null(TerminalInput.StepTab(Array.Empty<string>(), "a", 1, _ => true));
        Assert.Equal("b", TerminalInput.StepTab(tabs, "a", 1, _ => true));
        Assert.Null(TerminalInput.StepTab(tabs, "a", -1, _ => true));
    }

    [Fact]
    public void TextInputCarriesOnlyPrintableText()
    {
        Assert.Equal("å@{", TerminalInput.Text("å@{"));
        Assert.Null(TerminalInput.Text("\u0003"));
        Assert.Null(TerminalInput.Text(""));
    }

    private static TerminalPalette Palette(string bg, string fg) =>
        new(Color.Parse(bg), Color.Parse(fg), Color.Parse("#5B5FF2"), Color.Parse("#333366"),
            Enumerable.Range(0, 16).Select(i => Color.FromRgb((byte)(i * 15), (byte)(i * 10), (byte)(255 - i * 15))).ToArray());

    [Fact]
    public void ColoursResolveAndTextStaysReadableOnItsBackground()
    {
        var dark = Palette("#14151B", "#F2F3F7");
        Assert.Equal(Color.Parse("#14151B"), dark.Resolve(TermColor.Default, foreground: false));
        Assert.Equal(Color.Parse("#F2F3F7"), dark.Resolve(TermColor.Default, foreground: true));
        Assert.Equal(dark.Ansi[3], dark.Resolve(TermColor.Index(3), true));
        Assert.Equal(Color.FromRgb(255, 135, 0), dark.Resolve(TermColor.Index(208), true));
        Assert.Equal(Color.FromRgb(8, 8, 8), dark.Resolve(TermColor.Index(232), true));
        Assert.Equal(Color.FromRgb(1, 2, 3), dark.Resolve(TermColor.Rgb(1, 2, 3), true));

        // Dark text on the dark theme (Claude Code's colours for a light terminal) is lightened just enough; a readable colour stays.
        var (fg, bg) = dark.Colors(new TermCell { Fg = TermColor.Rgb(30, 30, 40), Bg = TermColor.Default });
        Assert.Equal(Color.Parse("#14151B"), bg);
        Assert.InRange(TerminalPalette.Contrast(fg, bg), TerminalPalette.MinContrast, TerminalPalette.MinContrast + 0.5);
        Assert.Equal(Color.FromRgb(255, 175, 0), dark.Colors(new TermCell { Fg = TermColor.Index(214), Bg = TermColor.Default }).Fg);
        // White text on the light theme is darkened; the CLI's own background counts, and inverse swaps first.
        var light = Palette("#FFFFFF", "#1B1D26");
        var white = light.Colors(new TermCell { Fg = TermColor.Rgb(255, 255, 255), Bg = TermColor.Default }).Fg;
        Assert.True(TerminalPalette.Contrast(white, Colors.White) >= TerminalPalette.MinContrast);
        var onDarkRed = light.Colors(new TermCell { Fg = TermColor.Default, Bg = TermColor.Rgb(80, 0, 0) });
        Assert.True(TerminalPalette.Contrast(onDarkRed.Fg, onDarkRed.Bg) >= TerminalPalette.MinContrast);
        var inverse = light.Colors(new TermCell { Fg = TermColor.Default, Bg = TermColor.Default, Flags = CellFlags.Inverse });
        Assert.Equal((Color.Parse("#FFFFFF"), Color.Parse("#1B1D26")), inverse);
        // Dim text needs 3:1 only.
        var dim = dark.Colors(new TermCell { Fg = TermColor.Default, Bg = TermColor.Default, Flags = CellFlags.Dim });
        Assert.True(TerminalPalette.Contrast(dim.Fg, dim.Bg) >= TerminalPalette.MinDimContrast);
        Assert.True(TerminalPalette.Contrast(dim.Fg, dim.Bg) < TerminalPalette.Contrast(dark.Foreground, dark.Background));
    }

    /// <summary>The theme's palette in both themes: black is dark and white light, and every ANSI colour reads on the background.</summary>
    [Fact]
    public void ThePaletteComesFromTheThemeTokensInBothThemes() => UiSession.Run(() =>
    {
        var app = Avalonia.Application.Current!;
        var before = app.RequestedThemeVariant;
        try
        {
            foreach (var (variant, background) in new[] { (Avalonia.Styling.ThemeVariant.Dark, "#14151B"), (Avalonia.Styling.ThemeVariant.Light, "#FFFFFF") })
            {
                app.RequestedThemeVariant = variant;
                var p = TerminalPalette.FromTheme();
                Assert.Equal(Color.Parse(background), p.Background);
                Assert.Equal(((ISolidColorBrush)ThemeBrushes.Get("TextBrush")).Color, p.Foreground);
                Assert.Equal(((ISolidColorBrush)ThemeBrushes.Get("DangerBrush")).Color, p.Ansi[1]);
                Assert.True(TerminalPalette.Luminance(p.Ansi[0]) < TerminalPalette.Luminance(p.Ansi[7]));
                Assert.True(TerminalPalette.Luminance(p.Ansi[8]) < TerminalPalette.Luminance(p.Ansi[15]) || variant == Avalonia.Styling.ThemeVariant.Light);
                for (var i = 1; i < 16; i++)
                {
                    var (fg, bg) = p.Colors(new TermCell { Fg = TermColor.Index(i), Bg = TermColor.Default });
                    Assert.True(TerminalPalette.Contrast(fg, bg) >= TerminalPalette.MinContrast, $"{variant} ANSI {i}");
                }
            }
        }
        finally { app.RequestedThemeVariant = before; }
        return 0;
    });

    /// <summary>
    /// Streaming output costs no garbage (#501): a character's text is a shared string, a sequence's parameters are read into
    /// buffers the emulator keeps, and a scrolled line takes the row that left a full scrollback. Before, a byte cost 43 to 98.
    /// </summary>
    [Fact]
    public void ColouredLogLinesAllocateAlmostNothingOnceTheScrollbackIsFull()
    {
        static byte[] Lines(int from, int count)
        {
            var s = new System.Text.StringBuilder();
            var random = new Random(from);
            for (var i = from; i < from + count; i++)
            {
                s.Append($"{E}[38;5;244m{i:D6}{E}[0m {E}[1;32m+{E}[0m {E}[38;2;200;180;90m");
                for (var k = 0; k < 60; k++) s.Append((char)('a' + random.Next(26)));
                s.Append($"{E}[0m {E}[38:2::90:180:200;4:3mé─⠋{E}[m\r\n");
            }
            return System.Text.Encoding.UTF8.GetBytes(s.ToString());
        }
        const int scrollback = 300;
        var t = new TerminalEmulator(120, 40, scrollback);
        t.Feed(Lines(0, scrollback + 100));
        Assert.Equal(scrollback, t.ScrollbackCount);
        var data = Lines(1000, 2000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var at = 0; at < data.Length; at += 4096) t.Feed(data.AsSpan(at, Math.Min(4096, data.Length - at)));
        var perByte = (double)(GC.GetAllocatedBytesForCurrentThread() - before) / data.Length;
        Assert.True(perByte < 5, $"{perByte:F2} bytes allocated per input byte");
        // And the screen is what was fed: the last line, with its colours, above the cursor's empty line.
        Assert.Equal(scrollback, t.ScrollbackCount);
        var last = t.Line(t.Rows - 2);
        Assert.StartsWith("002999 + ", last.Text());
        Assert.EndsWith(" é─⠋", last.Text());
        Assert.Equal(TermColor.Index(244), last.Cells[0].Fg);
        Assert.Equal(TermColor.Rgb(200, 180, 90), last.Cells[9].Fg);
        Assert.Equal(TermColor.Rgb(90, 180, 200), last.Cells[70].Fg);
        Assert.Equal(CellFlags.Underline, last.Cells[70].Flags);
        Assert.Equal("", t.Line(t.Rows - 1).Text());
        Assert.StartsWith("002998 + ", t.Line(t.Rows - 3).Text());
        Assert.StartsWith($"{2999 - (t.Rows - 2) - scrollback:D6} + ", t.Line(-scrollback).Text());
    }

    /// <summary>A sequence's parameters as the emulator reads them (#501): empty ones, sub-parameters, numbers too large and too many.</summary>
    [Fact]
    public void ParametersKeepTheirMeaningEmptyLargeOrMany()
    {
        // An empty parameter is the default; a number stops at 65535 (the cursor stays on the screen); a sub-parameter is not a parameter.
        var t = Term($"{E}[;5Ha{E}[99999999999999999999;3Hb{E}[2:9;4Hc", 20, 5);
        Assert.Equal("    a\n   c\n\n\n  b", t.ScreenText());
        // 4:0 turns the underline off, 4:3 on; 38;5 and 48;2 read the parameters after them; one too short changes nothing more.
        t = Term($"{E}[4:3;38;5;200;48;2;1;2;3mA{E}[4:0;38;2;9mB{E}[1;38mC");
        var cells = t.Line(0).Cells;
        Assert.Equal((CellFlags.Underline, TermColor.Index(200), TermColor.Rgb(1, 2, 3)), (cells[0].Flags, cells[0].Fg, cells[0].Bg));
        Assert.Equal((CellFlags.None, TermColor.Default, TermColor.Rgb(1, 2, 3)), (cells[1].Flags, cells[1].Fg, cells[1].Bg));
        Assert.Equal((CellFlags.Bold, TermColor.Default), (cells[2].Flags, cells[2].Fg));
        // More parameter characters than the emulator keeps: the rest is dropped, the sequence still ends and text goes on.
        t = Term($"{E}[{string.Concat(Enumerable.Repeat(";1", 400))}31mred");
        Assert.Equal("red", t.ScreenText().TrimEnd('\n'));
        Assert.Equal(CellFlags.Bold, t.Line(0).Cells[0].Flags);
        // Intermediates: a charset choice, DECALN, a soft reset and an ignored cursor shape; two intermediates are no sequence the emulator knows.
        t = Term($"{E}(0q{E}(B{E}[1 qx{E}[4h{E}[!p{E}[1Gy{E}[4Gz{E}( !0q");
        Assert.Equal("yx zq", t.ScreenText().TrimEnd('\n'));
        Assert.Equal("─", Term($"{E}(0q").Line(0).Text());
    }

    /// <summary>
    /// A full scrollback of the reviewer's workload, 5,000 coloured log lines of 79 characters in a terminal 160 columns wide,
    /// holds under 12 MiB (#504; it was 29 MiB, and 37.9 MiB before #501): a line in the scrollback has no cells for the default
    /// blanks it ends with, and a cell is 24 bytes. Counted, not measured from the heap, which other tests fill at the same time.
    /// </summary>
    [Fact]
    public void AFullScrollbackOfLogLinesHoldsUnderTwelveMebibytes()
    {
        var s = new System.Text.StringBuilder();
        var random = new Random(1);
        for (var i = 0; i < 20000; i++)
        {
            s.Append($"{E}[38;5;244m{i:D6}{E}[0m {E}[1;32m+{E}[0m {E}[38;2;200;180;90m");
            for (var k = 0; k < 70; k++) s.Append((char)('a' + random.Next(26)));
            s.Append($"{E}[0m\r\n");
        }
        var t = new TerminalEmulator(160, 50);
        t.Feed(System.Text.Encoding.UTF8.GetBytes(s.ToString()));
        Assert.Equal(TerminalEmulator.DefaultScrollback, t.ScrollbackCount);
        var cell = System.Runtime.CompilerServices.Unsafe.SizeOf<TermCell>();
        Assert.Equal(24, cell);
        // Per line: the row object (two headers words, the array, the version, two flags: 32 bytes) and the array's own 24.
        long bytes = 0;
        var rows = new HashSet<TermRow>(ReferenceEqualityComparer.Instance);
        for (var i = -t.ScrollbackCount; i < t.Rows; i++)
        {
            Assert.True(rows.Add(t.Line(i)), "one row in two places");
            bytes += 32 + 24 + (long)t.Line(i).Cells.Length * cell;
        }
        Assert.True(bytes < 12 * 1024 * 1024, $"{bytes / 1048576.0:F1} MiB");
        // The lines are whole: text, colours, and blanks where the cells are gone.
        var line = t.Line(-1);
        Assert.Equal(80, line.Cells.Length);
        Assert.StartsWith($"{20000 - t.Rows:D6} + ", line.Text());
        Assert.Equal(79, line.Text().Length);
        Assert.Equal(TermColor.Index(244), line.Cell(0).Fg);
        Assert.Equal((TermColor.Index(2), CellFlags.Bold), (line.Cell(7).Fg, line.Cell(7).Flags));
        Assert.Equal(TermColor.Rgb(200, 180, 90), line.Cell(78).Fg);
        Assert.Equal((null, 1, TermColor.Default, TermColor.Default, CellFlags.None), (line.Cell(159).Text, line.Cell(159).Width, line.Cell(159).Fg, line.Cell(159).Bg, line.Cell(159).Flags));
    }

    /// <summary>
    /// What a line keeps when it enters the scrollback (#504): everything but the default blanks at its end. Blanks with a
    /// background colour, an attribute or a link are content; so are the right half of a wide character and the wrap flag.
    /// </summary>
    [Fact]
    public void ALineEnteringTheScrollbackLosesOnlyItsTrailingDefaultBlanks()
    {
        var t = new TerminalEmulator(20, 1);
        t.Feed("ab\r\n"                                        // -8: two cells
            + $"cd{E}[44m   {E}[0m\r\n"                        // -7: three blue blanks after the text
            + $"ef{E}[44m{E}[K{E}[0m\r\n"                      // -6: erased to the end in blue
            + "0123456789012345678日本\r\n"                    // -5, -4: a wide character that did not fit wraps
            + "\r\n"                                           // -3: nothing
            + $"gh{E}[7m {E}[0m  \r\n"                         // -2: an inverse blank, then default ones
            + $"{E}]8;;https://example.com{E}\\ij  {E}]8;;{E}\\  \r\n"); // -1: blanks under a link
        Assert.Equal(8, t.ScrollbackCount);
        Assert.Equal(("ab", 8), (t.Line(-8).Text(), t.Line(-8).Cells.Length));
        Assert.Equal(TermColor.Index(4), t.Line(-7).Cell(4).Bg);
        Assert.Equal(TermColor.Default, t.Line(-7).Cell(5).Bg);
        Assert.Equal(8, t.Line(-7).Cells.Length);
        Assert.Equal(TermColor.Index(4), t.Line(-6).Cell(19).Bg);
        Assert.Equal(20, t.Line(-6).Cells.Length);
        Assert.True(t.Line(-5).Wrapped);
        Assert.Equal("0123456789012345678", t.Line(-5).Text());
        Assert.Equal(("日本", false), (t.Line(-4).Text(), t.Line(-4).Wrapped));
        Assert.Equal((2, 0, 2, 0, 1), (t.Line(-4).Cell(0).Width, t.Line(-4).Cell(1).Width, t.Line(-4).Cell(2).Width, t.Line(-4).Cell(3).Width, t.Line(-4).Cell(4).Width));
        Assert.Empty(t.Line(-3).Cells);
        Assert.Equal("", t.Line(-3).Text());
        Assert.Equal(1, t.Line(-3).Cell(0).Width);
        Assert.Equal(CellFlags.Inverse, t.Line(-2).Cell(2).Flags);
        Assert.Equal(CellFlags.None, t.Line(-2).Cell(3).Flags);
        Assert.Equal("https://example.com", t.Line(-1).Cell(3).Link);
        Assert.Null(t.Line(-1).Cell(4).Link);
        Assert.Equal("https://example.com", TerminalLink.At(t, -1, 3));
        // A wide character that ends a line keeps both halves, also where its line is cut to a multiple of eight cells.
        t = new TerminalEmulator(20, 1);
        t.Feed("123456日\r\n");
        Assert.Equal((8, 2, 0), (t.Line(-1).Cells.Length, t.Line(-1).Cells[6].Width, t.Line(-1).Cells[7].Width));
        // A wider terminal later reads the short lines as before; a narrower one cuts them.
        t = new TerminalEmulator(10, 1);
        t.Feed("abcdefghij\r\nkl\r\n");
        t.Resize(30, 1);
        Assert.Equal(("abcdefghij", "kl"), (t.Line(-2).Text(), t.Line(-1).Text()));
        t.Resize(4, 1);
        Assert.Equal(("abcd", "kl"), (t.Line(-2).Text(0, t.Cols), t.Line(-1).Text(0, t.Cols)));
        Assert.Null(t.Line(-2).Cell(4).Text);
    }

    /// <summary>
    /// The lines of a full scrollback are made of the lines it drops (#501, #504): such a line is another line now, which its
    /// version says to a view that drew it (#500), and the line that left the screen is not the screen's row any more.
    /// </summary>
    [Fact]
    public void AFullScrollbackMakesItsNewLinesOfTheOnesItDrops()
    {
        var t = new TerminalEmulator(20, 2, 3);
        t.Feed("one\r\ntwo\r\nthree\r\nfour\r\n");
        var (oldest, version, top) = (t.Line(-3), t.Line(-3).Version, t.Line(0));
        Assert.Equal("one", oldest.Text());
        t.Feed("five\r\n");
        Assert.Equal(new[] { "two", "three", "four" }, new[] { t.Line(-3).Text(), t.Line(-2).Text(), t.Line(-1).Text() });
        Assert.NotSame(top, t.Line(-1));
        t.Feed("six\r\n");
        // "one" was dropped when "four" came, and is the line "five" now.
        Assert.Same(oldest, t.Line(-1));
        Assert.Equal("five", oldest.Text());
        Assert.NotEqual(version, oldest.Version);
        // The cell's packed fields hold every value apart.
        var cell = new TermCell { Width = 2, Fg = TermColor.Rgb(255, 254, 253), Bg = TermColor.Index(255), Flags = (CellFlags)511 };
        Assert.Equal((2, TermColor.Rgb(255, 254, 253), TermColor.Index(255), (CellFlags)511), (cell.Width, cell.Fg, cell.Bg, cell.Flags));
        cell.Flags = CellFlags.Hidden;
        cell.Width = 0;
        cell.Bg = TermColor.Default;
        Assert.Equal((0, TermColor.Rgb(255, 254, 253), TermColor.Default, CellFlags.Hidden), (cell.Width, cell.Fg, cell.Bg, cell.Flags));
        foreach (var flag in Enum.GetValues<CellFlags>())
            Assert.Equal(flag, new TermCell { Flags = flag, Fg = TermColor.Rgb(255, 255, 255), Bg = TermColor.Rgb(255, 255, 255), Width = 3 }.Flags);
    }

    [Theory]
    [InlineData("漢b", 2, "[@", "   b")] // between the halves: both go
    [InlineData("漢b", 2, "[2@", "    b")]
    [InlineData("漢b", 1, "[@", " 漢b")] // before it, and after it: it stays whole
    [InlineData("漢b", 3, "[@", "漢 b")]
    [InlineData("漢b", 2, "[4hx", " x b")] // insert mode
    public void InsertingInsideAWideCharacterLeavesNoHalf(string text, int column, string insert, string expected)
    {
        var t = Term(text + E + $"[{column}G" + E + insert, cols: 8, rows: 2);
        Assert.Equal(expected, t.Line(0).Text());
        AssertWholeWideCharacters(t, insert);
    }

    [Fact]
    public void NoSequenceLeavesHalfAWideCharacter()
    {
        string[] pieces = ["a", "bc ", "漢", "👩", "\r", "\n", "\b", "\t", E + "[4h", E + "[4l", E + "[?7l", E + "[?7h", E + "[K", E + "[1K", E + "[J", E + "[1J", E + "[?1049h", E + "[?1049l", E + "M"];
        for (var seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            var t = new TerminalEmulator(random.Next(2, 30), random.Next(2, 8), 10);
            for (var i = 0; i < 80; i++)
            {
                var pick = random.Next(10);
                if (pick == 0) t.Resize(random.Next(1, 40), random.Next(1, 12));
                else if (pick < 4) t.Feed(E + $"[{random.Next(1, 30)}{"@PXGLMST"[random.Next(8)]}");
                else t.Feed(pieces[random.Next(pieces.Length)]);
                AssertWholeWideCharacters(t, $"seed {seed}, step {i}");
            }
        }
    }

    private static void AssertWholeWideCharacters(TerminalEmulator t, string context)
    {
        for (var y = -t.ScrollbackCount; y < t.Rows; y++)
            for (var x = 0; x < t.Cols; x++)
            {
                var row = t.Line(y);
                var whole = row.Cell(x).Width switch
                {
                    2 => x + 1 < t.Cols && row.Cell(x + 1).Width == 0,
                    0 => x > 0 && row.Cell(x - 1).Width == 2,
                    _ => true,
                };
                Assert.True(whole, $"Half a wide character at line {y}, column {x} ({context})");
            }
    }
}
