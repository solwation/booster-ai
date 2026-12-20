using System.Globalization;
using System.Text;

namespace BoosterAI;

/// <summary>A cell colour as the CLI asked for it: the theme's default, one of the 256 indexed colours, or a 24-bit colour.</summary>
public readonly record struct TermColor(TermColorKind Kind, uint Value)
{
    public static readonly TermColor Default = new(TermColorKind.Default, 0);
    public static TermColor Index(int n) => new(TermColorKind.Indexed, (uint)n);
    public static TermColor Rgb(byte r, byte g, byte b) => new(TermColorKind.Rgb, (uint)(r << 16 | g << 8 | b));
}

public enum TermColorKind : byte { Default, Indexed, Rgb }

[Flags]
public enum CellFlags : ushort
{
    None = 0, Bold = 1, Dim = 2, Italic = 4, Underline = 8, Blink = 16, Inverse = 32, Hidden = 64, Strike = 128, Overline = 256,
}

/// <summary>
/// One cell: its text (a character with any combining marks; null for a blank), its width (1, 2 for the left half of a wide
/// character, 0 for the right half) and its attributes.
/// 24 bytes (#504; a full scrollback is a million cells): the width and the flags sit in the bits the two colours leave free.
/// </summary>
public struct TermCell
{
    public string? Text;
    /// <summary>The OSC 8 hyperlink target the CLI printed this cell under (null: none). Erased cells never carry one.</summary>
    public string? Link;
    // Both: the colour's value in bits 0-23 and its kind in 24-25. _fg: the width in 26-27 and the flags from Hidden on in 28-30;
    // _bg: the six flags below Hidden in 26-31. One bit (31 of _fg) is free for a tenth flag.
    private uint _fg, _bg;
    private const uint ColorBits = 0x03FF_FFFF, BlankFg = 1u << 26;

    public byte Width
    {
        readonly get => (byte)(_fg >> 26 & 3);
        set => _fg = _fg & ~(3u << 26) | (uint)(value & 3) << 26;
    }

    public TermColor Fg
    {
        readonly get => new((TermColorKind)(_fg >> 24 & 3), _fg & 0xFF_FFFF);
        set => _fg = _fg & ~ColorBits | Packed(value);
    }

    public TermColor Bg
    {
        readonly get => new((TermColorKind)(_bg >> 24 & 3), _bg & 0xFF_FFFF);
        set => _bg = _bg & ~ColorBits | Packed(value);
    }

    public CellFlags Flags
    {
        readonly get => (CellFlags)(_bg >> 26 | (_fg >> 28 & 7) << 6);
        set
        {
            _bg = _bg & ColorBits | (uint)value << 26;
            _fg = _fg & ~(7u << 28) | ((uint)value >> 6 & 7) << 28;
        }
    }

    private static uint Packed(TermColor color) => (uint)color.Kind << 24 | color.Value & 0xFF_FFFF;

    public static TermCell Blank(TermColor bg) => new() { _fg = BlankFg, _bg = Packed(bg) };

    /// <summary>A blank with the default colours and nothing else: what a column past the end of a line holds (<see cref="TermRow.Cell"/>).</summary>
    internal readonly bool IsDefaultBlank => Text is null && Link is null && _fg == BlankFg && _bg == 0;
}

/// <summary>
/// One line of the screen or the scrollback; <see cref="Wrapped"/>: it continues on the next line (autowrap).
/// A line keeps the cells it has when the terminal's width changes (#503): after the terminal got wider it has fewer cells than
/// there are columns, and the columns past its end are blank (<see cref="Cell"/>; the emulator gives it the rest when it next
/// writes to it); after the terminal got narrower its cells from that width on are blanks that stay, so whoever reads it stops
/// at the terminal's columns.
/// </summary>
public sealed class TermRow(int cols, TermColor bg)
{
    public TermCell[] Cells = Fill(cols, bg);

    /// <summary>The cell at a column: a blank past the end of a line that is shorter than the terminal is wide.</summary>
    public TermCell Cell(int column) => column < Cells.Length ? Cells[column] : TermCell.Blank(TermColor.Default);
    public bool Wrapped;
    /// <summary>A final empty cell skipped because the next wide character needed two columns.</summary>
    internal bool WideWrapPadding;
    /// <summary>Counts the changes of <see cref="Cells"/> (the emulator stamps each one), so a view knows when what it made of the row is old (#500).</summary>
    public int Version;

    internal static TermCell[] Fill(int cols, TermColor bg)
    {
        var cells = new TermCell[cols];
        Array.Fill(cells, TermCell.Blank(bg));
        return cells;
    }

    /// <summary>The row's text, trailing blanks removed (tests, copy).</summary>
    public string Text(int from = 0, int to = int.MaxValue)
    {
        var s = new StringBuilder();
        for (var i = Math.Max(0, from); i < Math.Min(Cells.Length, to); i++)
            if (Cells[i].Width != 0) s.Append(Cells[i].Text ?? " ");
        return s.ToString().TrimEnd();
    }
}

/// <summary>
/// A VT/xterm terminal emulator for the embedded terminal view (#367): it plays a tab's mirror (#366), the raw bytes the CLI wrote,
/// into a grid of cells. UTF-8 with wide and combining characters; C0 controls; cursor movement and saving; erase, insert and delete
/// of characters and lines; scroll regions and scrolling; SGR (bold, dim, italic, underline, inverse, hidden, strike, 16, 256 and
/// 24-bit colours); the alternate screen (47, 1047, 1049); DEC special graphics; modes the view needs to know (application cursor
/// keys, kitty's extended keys, bracketed paste, mouse reporting, synchronized output 2026, cursor visibility); OSC titles; OSC 8 hyperlinks; and a
/// scrollback of the main screen. It never answers the CLI's queries (DA, DSR, ...): the tab's real terminal does, and two answers would confuse the CLI.
/// Not thread-safe: the view feeds and draws it on the UI thread.
/// </summary>
public sealed class TerminalEmulator
{
    public const int DefaultScrollback = 5000;
    private const int MaxOsc = 4096, MaxParams = 256, MaxKeyboard = 32;

    private sealed class Buffer(int cols, int rows)
    {
        public List<TermRow> Rows = Enumerable.Range(0, rows).Select(_ => new TermRow(cols, TermColor.Default)).ToList();
        public Cursor Saved = new();
        /// <summary>The kitty keyboard flags the CLI pushed on this screen; the last one is in use (none: 0).</summary>
        public readonly List<int> Keyboard = [];
    }

    private struct Cursor
    {
        public int X, Y;
        public TermCell Attr;
        public bool Origin, PendingWrap, Graphics;
    }

    private enum State { Ground, Escape, EscapeIntermediate, Csi, Osc, OscEscape, String, StringEscape }

    private readonly int _scrollbackLimit;
    // A ring (#686): a full scrollback overwrites its oldest line in place instead of shifting the list. The array grows to the limit.
    private TermRow?[] _ring = [];
    private int _head, _count;
    // Lines a full scrollback dropped, by their length in steps of LengthStep cells (the lengths scrollback lines are made in,
    // up to the terminal's width; emptied when the width changes).
    private const int LengthStep = 8, DroppedPerLength = 8;
    private List<TermRow>?[] _dropped = [];
    private Buffer _main, _alt, _screen;
    private int _x, _y, _top, _bottom;
    private bool _pendingWrap, _origin, _graphicsG0, _graphicsG1, _shifted;
    private TermCell _attr = TermCell.Blank(TermColor.Default);
    // The open OSC 8 hyperlink, kept apart from the SGR attributes: SGR 0 does not end a hyperlink.
    private string? _link;
    private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);
    private bool[] _tabs = [];
    private State _state;
    private readonly StringBuilder _osc = new();
    // The sequence being read: its parameter characters and intermediates, and at dispatch the parsed parameters. All reused,
    // so reading a sequence allocates nothing (#501).
    private readonly char[] _params = new char[MaxParams];
    private int _paramsLength;
    private int _intermediateCount;
    private char _intermediate;
    // Parameter i is _values[_starts[i].._starts[i + 1]]: its value, then its colon sub-parameters.
    private readonly int[] _values = new int[MaxParams + 1], _starts = new int[MaxParams + 2];
    private int _paramCount;
    private char _private;
    private int _lastPrinted = ' ';
    // UTF-8 decoding across feeds.
    private int _utf8, _utf8Left, _utf8Min;

    public TerminalEmulator(int cols = 80, int rows = 24, int scrollback = DefaultScrollback)
    {
        Cols = Math.Max(1, cols);
        Rows = Math.Max(1, rows);
        _scrollbackLimit = Math.Max(0, scrollback);
        _main = new Buffer(Cols, Rows);
        _alt = new Buffer(Cols, Rows);
        _screen = _main;
        ResetModes();
    }

    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public int CursorX => _x;
    public int CursorY => _y;
    // A standalone PTY needs terminal reports. Mirrored tabs have a separate terminal that replies for them.
    internal event Action<string>? Reply;
    public bool CursorVisible { get; private set; } = true;
    public bool AltScreen => _screen == _alt;
    /// <summary>DECCKM (CSI ?1h): arrow keys send ESC O A instead of ESC [ A.</summary>
    public bool AppCursorKeys { get; private set; }
    /// <summary>DECKPAM (ESC =): the keypad sends application sequences.</summary>
    public bool AppKeypad { get; private set; }
    /// <summary>Mode 2004: pasted text goes between ESC [200~ and ESC [201~.</summary>
    public bool BracketedPaste { get; private set; }
    /// <summary>
    /// The CLI asked for kitty's extended keys (#528; flag 1, tell ambiguous keys apart, or 8, every key as a code), so a key that
    /// shares its control character with another is sent as CSI code ; modifiers u (<see cref="TerminalInput"/>).
    /// </summary>
    public bool ExtendedKeys => (KeyboardFlags & (1 | 8)) != 0;
    private int KeyboardFlags => _screen.Keyboard is [.., var flags] ? flags : 0;
    /// <summary>Mode 2026: the CLI is drawing a frame; a view waits for its end (or a timeout) before it shows the screen.</summary>
    public bool SyncOutput { get; private set; }
    /// <summary>Mouse reporting the CLI turned on (1000, 1002 or 1003; 0: none) and whether it wants SGR reports (1006).</summary>
    public int MouseMode { get; private set; }
    public bool SgrMouse { get; private set; }
    public string Title { get; private set; } = "";
    /// <summary>Counts every change, so a view knows when to draw again.</summary>
    public long Version { get; private set; }
    public int ScrollbackCount => _count;

    /// <summary>
    /// A line: 0 to Rows-1 is the screen, negative numbers go back into the scrollback (-1 is the line just above the screen).
    /// After a width change a line may have fewer or more cells than <see cref="Cols"/> (<see cref="TermRow"/>).
    /// </summary>
    public TermRow Line(int index) => index >= 0 ? _screen.Rows[index] : _ring[(_head + _count + index) % _ring.Length]!;

    /// <summary>The screen as text, one line per row with trailing blanks removed (tests and debugging).</summary>
    public string ScreenText() => string.Join("\n", Enumerable.Range(0, Rows).Select(i => _screen.Rows[i].Text()));

    public void Feed(string text) => Feed(Encoding.UTF8.GetBytes(text));

    public void Feed(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (_utf8Left > 0)
            {
                if ((b & 0xC0) == 0x80)
                {
                    _utf8 = _utf8 << 6 | b & 0x3F;
                    if (--_utf8Left == 0) Put(_utf8 < _utf8Min || _utf8 is >= 0xD800 and <= 0xDFFF || _utf8 > 0x10FFFF ? 0xFFFD : _utf8);
                    continue;
                }
                _utf8Left = 0;
                Put(0xFFFD);
            }
            if (b < 0x80) Put(b);
            else if ((b & 0xE0) == 0xC0) (_utf8, _utf8Left, _utf8Min) = (b & 0x1F, 1, 0x80);
            else if ((b & 0xF0) == 0xE0) (_utf8, _utf8Left, _utf8Min) = (b & 0x0F, 2, 0x800);
            else if ((b & 0xF8) == 0xF0) (_utf8, _utf8Left, _utf8Min) = (b & 0x07, 3, 0x10000);
            else Put(0xFFFD);
        }
        Version++;
    }

    /// <summary>Everything back to a new terminal of the same size, scrollback included (a new stream, or a gap in the mirror).</summary>
    public void Reset()
    {
        ClearScrollback();
        _main = new Buffer(Cols, Rows);
        _alt = new Buffer(Cols, Rows);
        _screen = _main;
        _state = State.Ground;
        _utf8Left = 0;
        ResetModes();
        Version++;
    }

    private void ResetModes()
    {
        _x = _y = 0;
        _top = 0;
        _bottom = Rows - 1;
        _pendingWrap = _origin = _graphicsG0 = _graphicsG1 = _shifted = false;
        _attr = TermCell.Blank(TermColor.Default);
        _link = null;
        CursorVisible = true;
        AppCursorKeys = AppKeypad = BracketedPaste = SyncOutput = SgrMouse = false;
        AutoWrap = true;
        Insert = false;
        MouseMode = 0;
        _tabs = DefaultTabs(Cols);
    }

    private bool AutoWrap { get; set; } = true;
    private bool Insert { get; set; }

    private static bool[] DefaultTabs(int cols) => Enumerable.Range(0, cols).Select(i => i > 0 && i % 8 == 0).ToArray();

    /// <summary>
    /// A new size (the CLI's pseudo-terminal changed). Lines are cut or padded, not re-wrapped: the CLI draws its screen again
    /// after a size change. A shorter main screen moves its top lines into the scrollback so the cursor's line stays visible.
    /// Every line keeps its cells (#503): what a narrower terminal cuts off is blanked in place, and in a wider one a line is as
    /// long as it was until it is written to (<see cref="Widened"/>), so a width step copies nothing, however long the scrollback.
    /// </summary>
    public void Resize(int cols, int rows)
    {
        cols = Math.Max(1, cols);
        rows = Math.Max(1, rows);
        if (cols == Cols && rows == Rows) return;
        foreach (var buffer in new[] { _main, _alt })
        {
            var cursorY = buffer == _screen ? _y : buffer.Saved.Y;
            if (rows < buffer.Rows.Count)
            {
                var drop = Math.Max(0, Math.Min(buffer.Rows.Count - rows, cursorY - rows + 1));
                for (var i = 0; i < drop; i++)
                {
                    if (buffer == _main) PushScrollback(buffer.Rows[0]);
                    buffer.Rows.RemoveAt(0);
                }
                if (buffer == _screen) _y -= drop;
                else buffer.Saved.Y = Math.Max(0, buffer.Saved.Y - drop);
                buffer.Rows.RemoveRange(rows, buffer.Rows.Count - rows);
            }
            while (buffer.Rows.Count < rows) buffer.Rows.Add(new TermRow(cols, TermColor.Default));
        }
        if (cols != Cols)
        {
            foreach (var row in _main.Rows) CutRow(row, cols, Cols);
            foreach (var row in _alt.Rows) CutRow(row, cols, Cols);
            for (var i = -_count; i < 0; i++) CutRow(Line(i), cols, Cols);
            Array.Clear(_dropped);
        }
        Cols = cols;
        Rows = rows;
        _top = 0;
        _bottom = rows - 1;
        _x = Math.Min(_x, cols - 1);
        _y = Math.Clamp(_y, 0, rows - 1);
        _pendingWrap = false;
        var tabs = DefaultTabs(cols);
        Array.Copy(_tabs, tabs, Math.Min(_tabs.Length, cols));
        _tabs = tabs;
        Version++;
    }

    /// <summary>
    /// A row at a new width, in its own cells: nothing to do for a wider terminal; for a narrower one the cells it cuts off
    /// become blanks (those from the old width on already are).
    /// </summary>
    private static void CutRow(TermRow row, int cols, int oldCols)
    {
        row.WideWrapPadding = false;
        var cells = row.Cells;
        if (cols >= oldCols || cols >= cells.Length) return;
        Array.Fill(cells, TermCell.Blank(TermColor.Default), cols, Math.Min(cells.Length, oldCols) - cols);
        // A wide character cut in half is no character.
        if (cells[cols - 1].Width == 2) cells[cols - 1] = TermCell.Blank(cells[cols - 1].Bg);
        row.Version++;
    }

    /// <summary>A row of the screen about to be written to: with a cell for every column (a wider terminal left it as long as it was).</summary>
    private TermRow Widened(TermRow row)
    {
        if (row.Cells.Length >= Cols) return row;
        var cells = TermRow.Fill(Cols, TermColor.Default);
        Array.Copy(row.Cells, cells, row.Cells.Length);
        row.Cells = cells;
        row.Version++;
        return row;
    }

    /// <summary>
    /// Adds a row of the screen to the scrollback: a copy without its trailing default blanks (#504; most lines are far shorter
    /// than the terminal is wide, and <see cref="TermRow.Cell"/> gives those blanks back). Blanks with a background colour stay,
    /// and so does the right half of a wide character. The row itself is the caller's to use again (<see cref="BlankRow(TermRow?)"/>).
    /// The copy is made of a line a full scrollback dropped when one of about its length is at hand (<see cref="_dropped"/>), so
    /// that steady output allocates no rows (#501); such a line is stamped, since a view may still know it as what it was.
    /// </summary>
    private void PushScrollback(TermRow row)
    {
        if (_scrollbackLimit == 0) return;
        var cells = row.Cells;
        var length = Math.Min(cells.Length, Cols);
        while (length > 0 && cells[length - 1].IsDefaultBlank) length--;
        var size = (length + LengthStep - 1) / LengthStep;
        TermRow kept;
        if (size < _dropped.Length && _dropped[size] is { Count: > 0 } free)
        {
            kept = free[^1];
            free.RemoveAt(free.Count - 1);
            kept.Version++;
        }
        else kept = new TermRow(0, TermColor.Default) { Cells = size == 0 ? [] : new TermCell[Math.Min(size * LengthStep, Cols)] };
        Array.Copy(cells, kept.Cells, length);
        Array.Fill(kept.Cells, TermCell.Blank(TermColor.Default), length, kept.Cells.Length - length);
        kept.Wrapped = row.Wrapped;
        kept.WideWrapPadding = row.WideWrapPadding;
        if (_count < _scrollbackLimit)
        {
            if (_count == _ring.Length) Array.Resize(ref _ring, Math.Min(_scrollbackLimit, Math.Max(16, _ring.Length * 2)));
            _ring[(_head + _count) % _ring.Length] = kept;
            _count++;
            return;
        }
        var oldest = _ring[_head]!;
        _ring[_head] = kept;
        _head = (_head + 1) % _ring.Length;
        // Kept for the next line of its length; a few per length are enough, since each new line drops one.
        size = (oldest.Cells.Length + LengthStep - 1) / LengthStep;
        if (oldest.Cells.Length != Math.Min(size * LengthStep, Cols)) return;
        if (size >= _dropped.Length) Array.Resize(ref _dropped, size + 1);
        var same = _dropped[size] ??= [];
        if (same.Count < DroppedPerLength) same.Add(oldest);
    }

    private void ClearScrollback()
    {
        Array.Clear(_ring);
        _head = _count = 0;
    }

    // ---- The parser (after DEC's VT500 state machine, simplified) ----

    private void Put(int c)
    {
        switch (_state)
        {
            case State.Ground:
                if (c == 0x1B) Enter(State.Escape);
                else if (c < 0x20) Execute(c);
                else if (c is 0x7F or (>= 0x80 and < 0xA0)) { }
                else Print(c);
                break;
            case State.Escape:
                if (c == 0x1B) Enter(State.Escape);
                else if (c < 0x20) { if (c is 0x18 or 0x1A) _state = State.Ground; else Execute(c); }
                else if (c is >= 0x20 and <= 0x2F) { Intermediate(c); _state = State.EscapeIntermediate; }
                else if (c == '[') Enter(State.Csi);
                else if (c == ']') Enter(State.Osc);
                else if (c is 'P' or 'X' or '^' or '_') Enter(State.String);
                else { EscDispatch((char)c); _state = State.Ground; }
                break;
            case State.EscapeIntermediate:
                if (c == 0x1B) Enter(State.Escape);
                else if (c < 0x20) { if (c is 0x18 or 0x1A) _state = State.Ground; else Execute(c); }
                else if (c is >= 0x20 and <= 0x2F) Intermediate(c);
                else { EscDispatch((char)c); _state = State.Ground; }
                break;
            case State.Csi:
                if (c == 0x1B) Enter(State.Escape);
                else if (c < 0x20) { if (c is 0x18 or 0x1A) _state = State.Ground; else Execute(c); }
                else if (c is >= '0' and <= '9' or ';' or ':') { if (_paramsLength < MaxParams) _params[_paramsLength++] = (char)c; }
                else if (c is '<' or '=' or '>' or '?') { if (_paramsLength == 0 && _private == 0) _private = (char)c; }
                else if (c is >= 0x20 and <= 0x2F) Intermediate(c);
                else if (c is >= 0x40 and <= 0x7E) { CsiDispatch((char)c); _state = State.Ground; }
                else _state = State.Ground;
                break;
            case State.Osc:
                if (c == 0x07) { OscDispatch(); _state = State.Ground; }
                else if (c == 0x1B) _state = State.OscEscape;
                else if (c is 0x18 or 0x1A) _state = State.Ground;
                else if (c >= 0x20 && _osc.Length < MaxOsc) { if (c < 0x10000) _osc.Append((char)c); else _osc.Append(char.ConvertFromUtf32(c)); }
                break;
            case State.OscEscape:
                OscDispatch();
                _state = State.Ground;
                // Not ST: the ESC starts a new sequence.
                if (c != '\\') { Put(0x1B); Put(c); }
                break;
            case State.String:
                // DCS, SOS, PM and APC strings (sixel, tmux passthrough, kitty graphics ...) are ignored up to ST.
                if (c == 0x1B) _state = State.StringEscape;
                else if (c is 0x18 or 0x1A) _state = State.Ground;
                break;
            case State.StringEscape:
                _state = c == '\\' ? State.Ground : State.String;
                if (c == 0x1B) _state = State.StringEscape;
                break;
        }
    }

    private void Enter(State state)
    {
        _state = state;
        _paramsLength = 0;
        _intermediateCount = 0;
        _osc.Clear();
        _private = '\0';
    }

    private void Intermediate(int c)
    {
        if (_intermediateCount++ == 0) _intermediate = (char)c;
    }

    /// <summary>The sequence has exactly this one intermediate character.</summary>
    private bool Inter(char c) => _intermediateCount == 1 && _intermediate == c;

    // One string per character for the whole process, up to the end of the box drawing, block, symbol and braille blocks
    // (U+2FFF): a cell's text is such a string, so printing makes none (#501). A race between threads only makes an equal string twice.
    private static readonly string?[] Shared = new string?[0x3000];

    private static string CharText(int c) => c < Shared.Length ? Shared[c] ??= char.ConvertFromUtf32(c) : char.ConvertFromUtf32(c);

    private void Execute(int c)
    {
        switch (c)
        {
            case 0x08: _x = Math.Max(0, _x - 1); _pendingWrap = false; break;
            case 0x09: Tab(1); break;
            case 0x0A or 0x0B or 0x0C: LineFeed(); break;
            case 0x0D: _x = 0; _pendingWrap = false; break;
            case 0x0E: _shifted = true; break;
            case 0x0F: _shifted = false; break;
        }
    }

    private void Tab(int n)
    {
        for (var i = 0; i < n; i++)
        {
            var x = _x + 1;
            while (x < Cols - 1 && !_tabs[x]) x++;
            _x = Math.Min(x, Cols - 1);
        }
        _pendingWrap = false;
    }

    private void BackTab(int n)
    {
        for (var i = 0; i < n && _x > 0; i++)
        {
            var x = _x - 1;
            while (x > 0 && !_tabs[x]) x--;
            _x = x;
        }
        _pendingWrap = false;
    }

    private TermRow CurrentRow => Widened(_screen.Rows[_y]);

    private void Print(int c)
    {
        if ((_shifted ? _graphicsG1 : _graphicsG0) && c is >= 0x5F and <= 0x7E) c = DecGraphics[c - 0x5F];
        var width = CharWidth(c);
        if (width == 0)
        {
            // A combining mark or joiner joins the character before it.
            var px = _pendingWrap ? _x : _x - 1;
            if (px < 0) return;
            var cells = CurrentRow.Cells;
            if (cells[px].Width == 0 && px > 0) px--;
            cells[px].Text = (cells[px].Text ?? " ") + CharText(c);
            CurrentRow.Version++;
            return;
        }
        if (_pendingWrap && AutoWrap)
        {
            CurrentRow.Wrapped = true;
            CurrentRow.WideWrapPadding = false;
            _x = 0;
            LineFeed();
        }
        _pendingWrap = false;
        if (width == 2 && _x == Cols - 1)
        {
            if (!AutoWrap || Cols < 2) return;
            Clear(CurrentRow, _x, _x + 1);
            CurrentRow.Wrapped = true;
            CurrentRow.WideWrapPadding = true;
            _x = 0;
            LineFeed();
        }
        var row = CurrentRow;
        if (Insert) InsertCells(row, _x, width);
        row.Version++;
        Overwrite(row, _x, width);
        row.Cells[_x] = _attr with { Text = c == ' ' ? null : CharText(c), Width = (byte)width, Link = _link };
        if (width == 2) row.Cells[_x + 1] = _attr with { Text = null, Width = 0, Link = _link };
        _lastPrinted = c;
        if (_x + width >= Cols)
        {
            _x = Cols - 1;
            _pendingWrap = AutoWrap;
        }
        else _x += width;
    }

    /// <summary>Before cells [x, x+width) are written: a wide character they cut in half is cleared.</summary>
    private void Overwrite(TermRow row, int x, int width)
    {
        var cells = row.Cells;
        if (cells[x].Width == 0 && x > 0) cells[x - 1] = TermCell.Blank(cells[x - 1].Bg);
        var end = x + width - 1;
        if (end >= Cols - 1 || end == Cols - 2 && cells[end].Width == 2) row.WideWrapPadding = false;
        if (end < Cols && cells[end].Width == 2 && end + 1 < Cols) cells[end + 1] = TermCell.Blank(cells[end + 1].Bg);
    }

    private TermCell Erased => TermCell.Blank(_attr.Bg);

    private void Clear(TermRow row, int from, int to)
    {
        from = Math.Max(0, from);
        to = Math.Min(Cols, to);
        if (from >= to) return;
        row.Version++;
        var cells = row.Cells;
        if (to == Cols || to == Cols - 1 && cells[to].Width == 0) row.WideWrapPadding = false;
        if (cells[from].Width == 0 && from > 0) cells[from - 1] = Erased;
        if (to < Cols && cells[to].Width == 0) cells[to] = Erased;
        for (var i = from; i < to; i++) cells[i] = Erased;
    }

    private void LineFeed()
    {
        _pendingWrap = false;
        if (_y == _bottom) ScrollUp(1);
        else if (_y < Rows - 1) _y++;
    }

    private void ReverseIndex()
    {
        _pendingWrap = false;
        if (_y == _top) ScrollDown(1);
        else if (_y > 0) _y--;
    }

    private TermRow BlankRow() => new(Cols, _attr.Bg);

    /// <summary>
    /// A blank row made of a row that left the screen for good (scrolled out of a region, erased, or pushed out of a full
    /// scrollback), so that scrolling allocates no row (#501). The row is stamped: whatever a view kept of it is old.
    /// A shorter row (or none) gives a new row.
    /// </summary>
    private TermRow BlankRow(TermRow? gone)
    {
        if (gone is null || gone.Cells.Length < Cols) return BlankRow();
        // Cells past the terminal's width (it was wider once) are blanks already.
        Array.Fill(gone.Cells, Erased, 0, Cols);
        gone.Wrapped = gone.WideWrapPadding = false;
        gone.Version++;
        return gone;
    }

    /// <summary>Scrolls the region up: its top lines go to the scrollback when the region starts at the top of the main screen.</summary>
    private void ScrollUp(int n)
    {
        n = Math.Clamp(n, 0, _bottom - _top + 1);
        for (var i = 0; i < n; i++)
        {
            var row = _screen.Rows[_top];
            _screen.Rows.RemoveAt(_top);
            if (_top == 0 && _screen == _main) PushScrollback(row);
            _screen.Rows.Insert(_bottom, BlankRow(row));
        }
    }

    private void ScrollDown(int n)
    {
        n = Math.Clamp(n, 0, _bottom - _top + 1);
        for (var i = 0; i < n; i++)
        {
            var row = _screen.Rows[_bottom];
            _screen.Rows.RemoveAt(_bottom);
            _screen.Rows.Insert(_top, BlankRow(row));
        }
    }

    private void InsertCells(TermRow row, int x, int n)
    {
        row.Version++;
        var cells = row.Cells;
        n = Math.Min(n, Cols - x);
        if (n <= 0) return;
        row.WideWrapPadding = false;
        // Inserting between the halves of a wide character clears both (#524).
        if (cells[x].Width == 0 && x > 0) cells[x - 1] = cells[x] = Erased;
        Array.Copy(cells, x, cells, x + n, Cols - x - n);
        for (var i = x; i < x + n; i++) cells[i] = Erased;
        if (cells[Cols - 1].Width == 2) cells[Cols - 1] = Erased;
    }

    private void DeleteCells(TermRow row, int x, int n)
    {
        row.Version++;
        var cells = row.Cells;
        n = Math.Min(n, Cols - x);
        if (n > 0) row.WideWrapPadding = false;
        if (cells[x].Width == 0 && x > 0) cells[x - 1] = Erased;
        Array.Copy(cells, x + n, cells, x, Cols - x - n);
        for (var i = Cols - n; i < Cols; i++) cells[i] = Erased;
        if (cells[x].Width == 0) cells[x] = Erased;
    }

    private void EscDispatch(char c)
    {
        if (Inter('(') || Inter(')'))
        {
            var graphics = c == '0';
            if (Inter('(')) _graphicsG0 = graphics; else _graphicsG1 = graphics;
            return;
        }
        if (Inter('#') && c == '8')
        {
            // DECALN: the screen full of E.
            foreach (var row in _screen.Rows)
            {
                Widened(row).Version++;
                for (var i = 0; i < Cols; i++) row.Cells[i] = TermCell.Blank(TermColor.Default) with { Text = "E" };
            }
            return;
        }
        if (_intermediateCount > 0) return;
        switch (c)
        {
            case '7': SaveCursor(); break;
            case '8': RestoreCursor(); break;
            case 'D': LineFeed(); break;
            case 'E': _x = 0; LineFeed(); break;
            case 'M': ReverseIndex(); break;
            case 'H': if (_x < Cols) _tabs[_x] = true; break;
            case 'c': Reset(); break;
            case '=': AppKeypad = true; break;
            case '>': AppKeypad = false; break;
        }
    }

    private void SaveCursor() =>
        _screen.Saved = new Cursor { X = _x, Y = _y, Attr = _attr, Origin = _origin, PendingWrap = _pendingWrap, Graphics = _graphicsG0 };

    private void RestoreCursor()
    {
        var s = _screen.Saved;
        _x = Math.Min(s.X, Cols - 1);
        _y = Math.Min(s.Y, Rows - 1);
        _attr = s.Attr;
        _origin = s.Origin;
        _pendingWrap = s.PendingWrap;
        _graphicsG0 = s.Graphics;
    }

    /// <summary>
    /// Reads the CSI parameters into <see cref="_values"/>: each may have sub-parameters (38:2::r:g:b). Empty ones are -1, and a
    /// number stops at 65535.
    /// </summary>
    private void ParseParams()
    {
        _paramCount = 0;
        if (_paramsLength == 0) return;
        var (n, value) = (0, -1);
        _starts[0] = 0;
        for (var i = 0; i < _paramsLength; i++)
        {
            var c = _params[i];
            if (c is ';' or ':')
            {
                _values[n++] = value;
                value = -1;
                if (c == ';') _starts[++_paramCount] = n;
            }
            else value = Math.Min(Math.Max(value, 0) * 10 + (c - '0'), 65535);
        }
        _values[n++] = value;
        _starts[++_paramCount] = n;
    }

    /// <summary>Parameter <paramref name="i"/>'s value (-1: empty), and its sub-parameters: how many values it has in all, and value <paramref name="j"/> of them.</summary>
    private int Param(int i) => _values[_starts[i]];
    private int SubCount(int i) => _starts[i + 1] - _starts[i];
    private int Sub(int i, int j) => _values[_starts[i] + j];

    private int Arg(int i, int fallback) => i < _paramCount && Param(i) > 0 ? Param(i) : fallback;
    private int Arg0(int i) => i < _paramCount && Param(i) >= 0 ? Param(i) : 0;

    private void CsiDispatch(char c)
    {
        ParseParams();
        if (c == 'u' && _private != '\0' && _intermediateCount == 0) { KeyboardMode(); return; }
        if (_private == '?')
        {
            // A mode that switches the screen reads no parameters itself, so the loop's own stay as they are.
            if (c is 'h' or 'l') for (var i = 0; i < _paramCount; i++) PrivateMode(Param(i), c == 'h');
            return;
        }
        if (_private != '\0' || !(_intermediateCount == 0 || Inter(' ') || Inter('!'))) return; // modifyOtherKeys (CSI > m), XTVERSION queries ...
        if (Inter('!')) { if (c == 'p') SoftReset(); return; }
        if (Inter(' ')) return; // DECSCUSR (cursor shape)
        var n = Arg(0, 1);
        switch (c)
        {
            case '@': InsertCells(CurrentRow, Math.Min(_x, Cols - 1), n); _pendingWrap = false; break;
            case 'A': _y = Math.Max(_y >= _top ? _top : 0, _y - n); _pendingWrap = false; break;
            case 'B' or 'e': _y = Math.Min(_y <= _bottom ? _bottom : Rows - 1, _y + n); _pendingWrap = false; break;
            case 'C' or 'a': _x = Math.Min(Cols - 1, _x + n); _pendingWrap = false; break;
            case 'D': _x = Math.Max(0, Math.Min(_x, Cols - 1) - n); _pendingWrap = false; break;
            case 'E': _y = Math.Min(_y <= _bottom ? _bottom : Rows - 1, _y + n); _x = 0; _pendingWrap = false; break;
            case 'F': _y = Math.Max(_y >= _top ? _top : 0, _y - n); _x = 0; _pendingWrap = false; break;
            case 'G' or '`': _x = Math.Min(Cols - 1, n - 1); _pendingWrap = false; break;
            case 'H' or 'f': MoveTo(Arg(0, 1) - 1, Arg(1, 1) - 1); break;
            case 'I': Tab(n); break;
            case 'J': EraseDisplay(Arg0(0)); break;
            case 'K': EraseLine(Arg0(0)); break;
            case 'L': if (_y >= _top && _y <= _bottom) { var t = _top; _top = _y; ScrollDown(n); _top = t; _x = 0; } break;
            case 'M': if (_y >= _top && _y <= _bottom) { var t = _top; _top = _y; ScrollUpNoScrollback(n); _top = t; _x = 0; } break;
            case 'P': DeleteCells(CurrentRow, Math.Min(_x, Cols - 1), n); _pendingWrap = false; break;
            case 'S': ScrollUp(n); break;
            case 'T': ScrollDown(n); break;
            case 'X': { var x = Math.Min(_x, Cols - 1); Clear(CurrentRow, x, x + n); _pendingWrap = false; break; }
            case 'Z': BackTab(n); break;
            case 'b': for (var i = 0; i < Math.Min(n, 65535); i++) Print(_lastPrinted); break;
            case 'd': MoveTo(n - 1, _x, keepOrigin: false); break;
            case 'g': if (Arg0(0) == 3) Array.Fill(_tabs, false); else if (Arg0(0) == 0 && _x < Cols) _tabs[_x] = false; break;
            case 'h' or 'l': for (var i = 0; i < _paramCount; i++) { if (Param(i) == 4) Insert = c == 'h'; } break;
            case 'n' when n == 6: Reply?.Invoke(FormattableString.Invariant($"\x1b[{_y + 1};{Math.Min(_x + 1, Cols)}R")); break;
            case 'n' when n == 5: Reply?.Invoke("\x1b[0n"); break;
            case 'c' when Arg0(0) == 0: Reply?.Invoke("\x1b[?1;2c"); break;
            case 'm': Sgr(); break;
            case 'r':
                {
                    var top = Arg(0, 1) - 1;
                    var bottom = Arg(1, Rows) - 1;
                    if (bottom > Rows - 1) bottom = Rows - 1;
                    if (top < bottom) { _top = top; _bottom = bottom; MoveTo(0, 0); }
                    break;
                }
            case 's': SaveCursor(); break;
            case 'u': RestoreCursor(); break;
        }
    }

    /// <summary>
    /// Kitty's keyboard protocol (#528): CSI > flags u pushes, CSI &lt; n u pops, CSI = flags ; mode u changes the flags in use (1 sets,
    /// 2 adds, 3 removes). Each screen has its own stack. Only flag 1 is claimed in the answer to the query.
    /// </summary>
    private void KeyboardMode()
    {
        var stack = _screen.Keyboard;
        switch (_private)
        {
            case '>':
                if (stack.Count == MaxKeyboard) stack.RemoveAt(0);
                stack.Add(Arg0(0));
                break;
            case '<':
                var pop = Math.Min(Arg(0, 1), stack.Count);
                stack.RemoveRange(stack.Count - pop, pop);
                break;
            case '=':
                var flags = Arg(1, 1) switch { 1 => Arg0(0), 2 => KeyboardFlags | Arg0(0), 3 => KeyboardFlags & ~Arg0(0), _ => KeyboardFlags };
                if (stack.Count == 0) stack.Add(flags); else stack[^1] = flags;
                break;
            case '?': Reply?.Invoke(ExtendedKeys ? "\x1b[?1u" : "\x1b[?0u"); break;
        }
    }

    /// <summary>Deleting lines (CSI M) never moves them into the scrollback, unlike scrolling at the top of the screen.</summary>
    private void ScrollUpNoScrollback(int n)
    {
        n = Math.Clamp(n, 0, _bottom - _top + 1);
        for (var i = 0; i < n; i++)
        {
            var row = _screen.Rows[_top];
            _screen.Rows.RemoveAt(_top);
            _screen.Rows.Insert(_bottom, BlankRow(row));
        }
    }

    private void MoveTo(int row, int col, bool keepOrigin = true)
    {
        if (_origin && keepOrigin) row = Math.Clamp(row + _top, _top, _bottom);
        _y = Math.Clamp(row, 0, Rows - 1);
        _x = Math.Clamp(col, 0, Cols - 1);
        _pendingWrap = false;
    }

    private void EraseDisplay(int mode)
    {
        switch (mode)
        {
            case 0:
                EraseLine(0);
                for (var i = _y + 1; i < Rows; i++) _screen.Rows[i] = BlankRow(_screen.Rows[i]);
                break;
            case 1:
                EraseLine(1);
                for (var i = 0; i < _y; i++) _screen.Rows[i] = BlankRow(_screen.Rows[i]);
                break;
            case 2:
                for (var i = 0; i < Rows; i++) _screen.Rows[i] = BlankRow(_screen.Rows[i]);
                break;
            case 3:
                ClearScrollback();
                break;
        }
    }

    private void EraseLine(int mode)
    {
        var x = Math.Min(_x, Cols - 1);
        switch (mode)
        {
            case 0: Clear(CurrentRow, x, Cols); CurrentRow.Wrapped = false; break;
            case 1: Clear(CurrentRow, 0, x + 1); break;
            case 2: Clear(CurrentRow, 0, Cols); CurrentRow.Wrapped = false; break;
        }
    }

    private void SoftReset()
    {
        CursorVisible = true;
        Insert = _origin = false;
        AutoWrap = true;
        AppCursorKeys = AppKeypad = false;
        _top = 0;
        _bottom = Rows - 1;
        _attr = TermCell.Blank(TermColor.Default);
        _screen.Saved = new Cursor();
    }

    private void PrivateMode(int mode, bool on)
    {
        switch (mode)
        {
            case 1: AppCursorKeys = on; break;
            case 6: _origin = on; MoveTo(0, 0); break;
            case 7: AutoWrap = on; if (!on) _pendingWrap = false; break;
            case 25: CursorVisible = on; break;
            case 47 or 1047: SwitchScreen(on, clear: mode == 1047 && on); break;
            case 1048: if (on) SaveCursor(); else RestoreCursor(); break;
            case 1049:
                if (on) { SaveCursor(); SwitchScreen(true, clear: true); }
                else { SwitchScreen(false, clear: false); RestoreCursor(); }
                break;
            case 1000 or 1002 or 1003: MouseMode = on ? mode : MouseMode == mode ? 0 : MouseMode; break;
            case 1006: SgrMouse = on; break;
            case 2004: BracketedPaste = on; break;
            case 2026: SyncOutput = on; break;
        }
    }

    private void SwitchScreen(bool alt, bool clear)
    {
        var target = alt ? _alt : _main;
        if (target == _screen) { if (clear && alt) ClearAlt(); return; }
        _screen = target;
        if (clear && alt) ClearAlt();
        _top = 0;
        _bottom = Rows - 1;
        _pendingWrap = false;
    }

    private void ClearAlt()
    {
        for (var i = 0; i < Rows; i++) _alt.Rows[i] = BlankRow(_alt.Rows[i]);
    }

    private void Sgr()
    {
        if (_paramCount == 0) { _attr = TermCell.Blank(TermColor.Default); return; }
        for (var i = 0; i < _paramCount; i++)
        {
            var v = Param(i) < 0 ? 0 : Param(i);
            switch (v)
            {
                case 0: _attr = TermCell.Blank(TermColor.Default); break;
                case 1: _attr.Flags |= CellFlags.Bold; break;
                case 2: _attr.Flags |= CellFlags.Dim; break;
                case 3: _attr.Flags |= CellFlags.Italic; break;
                case 4: if (SubCount(i) > 1 && Sub(i, 1) == 0) _attr.Flags &= ~CellFlags.Underline; else _attr.Flags |= CellFlags.Underline; break;
                case 5 or 6: _attr.Flags |= CellFlags.Blink; break;
                case 7: _attr.Flags |= CellFlags.Inverse; break;
                case 8: _attr.Flags |= CellFlags.Hidden; break;
                case 9: _attr.Flags |= CellFlags.Strike; break;
                case 21: _attr.Flags |= CellFlags.Underline; break;
                case 22: _attr.Flags &= ~(CellFlags.Bold | CellFlags.Dim); break;
                case 23: _attr.Flags &= ~CellFlags.Italic; break;
                case 24: _attr.Flags &= ~CellFlags.Underline; break;
                case 25: _attr.Flags &= ~CellFlags.Blink; break;
                case 27: _attr.Flags &= ~CellFlags.Inverse; break;
                case 28: _attr.Flags &= ~CellFlags.Hidden; break;
                case 29: _attr.Flags &= ~CellFlags.Strike; break;
                case >= 30 and <= 37: _attr.Fg = TermColor.Index(v - 30); break;
                case 38: _attr.Fg = ExtendedColor(ref i); break;
                case 39: _attr.Fg = TermColor.Default; break;
                case >= 40 and <= 47: _attr.Bg = TermColor.Index(v - 40); break;
                case 48: _attr.Bg = ExtendedColor(ref i); break;
                case 49: _attr.Bg = TermColor.Default; break;
                case 53: _attr.Flags |= CellFlags.Overline; break;
                case 55: _attr.Flags &= ~CellFlags.Overline; break;
                case 58: ExtendedColor(ref i); break; // underline colour: not drawn
                case >= 90 and <= 97: _attr.Fg = TermColor.Index(v - 90 + 8); break;
                case >= 100 and <= 107: _attr.Bg = TermColor.Index(v - 100 + 8); break;
            }
        }
    }

    /// <summary>38/48 with 5;n or 2;r;g;b, as separate parameters or as colon sub-parameters (with or without a colour space id).</summary>
    private TermColor ExtendedColor(ref int i)
    {
        var subs = SubCount(i);
        if (subs > 1)
        {
            if (Sub(i, 1) == 5 && subs > 2) return TermColor.Index(Math.Clamp(Sub(i, 2), 0, 255));
            if (Sub(i, 1) == 2)
            {
                var rgb = subs >= 6 ? 3 : subs == 5 ? 2 : -1;
                return rgb < 0 ? TermColor.Default : TermColor.Rgb(B(Sub(i, rgb)), B(Sub(i, rgb + 1)), B(Sub(i, rgb + 2)));
            }
            return TermColor.Default;
        }
        if (i + 1 >= _paramCount) return TermColor.Default;
        var kind = Param(i + 1);
        if (kind == 5 && i + 2 < _paramCount) { i += 2; return TermColor.Index(Math.Clamp(Param(i), 0, 255)); }
        if (kind == 2 && i + 4 < _paramCount) { var c = TermColor.Rgb(B(Param(i + 2)), B(Param(i + 3)), B(Param(i + 4))); i += 4; return c; }
        i = _paramCount;
        return TermColor.Default;
    }

    private static byte B(int v) => (byte)Math.Clamp(v, 0, 255);

    private void OscDispatch()
    {
        var s = _osc.ToString();
        var semi = s.IndexOf(';');
        if (semi > 0 && s[..semi] is "0" or "2") Title = s[(semi + 1)..];
        else if (semi > 0 && s[..semi] == "8")
        {
            // OSC 8 ; params ; URI: text printed until the next OSC 8 links to URI (an empty URI ends the link). A URI cut off at
            // the OSC length limit is no link at all. A redrawn URI reuses its string, so a CLI that repaints a link each frame
            // (Codex) does not fill the scrollback with copies; the bounded cache only shares strings.
            var uriStart = s.IndexOf(';', semi + 1) + 1;
            var uri = uriStart > 0 && _osc.Length < MaxOsc ? s[uriStart..] : "";
            if (uri.Length == 0) { _link = null; return; }
            if (!_links.TryGetValue(uri, out _link))
            {
                if (_links.Count >= 256) _links.Clear();
                _links[uri] = _link = uri;
            }
        }
    }

    // DEC special graphics for 0x5F..0x7E (ESC ( 0): blank, diamond, checkerboard, HT FF CR LF, degree, plus/minus, NL VT,
    // the line-drawing corners and crossings, scan lines, tees, bar, ≤ ≥ π ≠ £ ·.
    private static readonly int[] DecGraphics =
    [
        0x00A0, 0x25C6, 0x2592, 0x2409, 0x240C, 0x240D, 0x240A, 0x00B0, 0x00B1, 0x2424, 0x240B, 0x2518, 0x2510, 0x250C, 0x2514, 0x253C,
        0x23BA, 0x23BB, 0x2500, 0x23BC, 0x23BD, 0x251C, 0x2524, 0x2534, 0x252C, 0x2502, 0x2264, 0x2265, 0x03C0, 0x2260, 0x00A3, 0x00B7,
    ];

    /// <summary>
    /// How many cells a character takes, as wcwidth does: 0 for combining marks, format characters and variation selectors, 2 for
    /// East Asian wide and fullwidth characters and emoji shown as emoji by default, 1 otherwise.
    /// </summary>
    public static int CharWidth(int c)
    {
        if (c < 0x300) return 1;
        if (c is 0x200B or 0x200C or 0x200D or 0x2060 or 0xFEFF || c is >= 0xFE00 and <= 0xFE0F || c is >= 0xE0100 and <= 0xE01EF
            || c is >= 0x1160 and <= 0x11FF) return 0;
        if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format) return 0;
        foreach (var (from, to) in Wide)
        {
            if (c < from) break;
            if (c <= to) return 2;
        }
        return 1;
    }

    private static readonly (int From, int To)[] Wide =
    [
        (0x1100, 0x115F), (0x231A, 0x231B), (0x2329, 0x232A), (0x23E9, 0x23EC), (0x23F0, 0x23F0), (0x23F3, 0x23F3), (0x25FD, 0x25FE),
        (0x2614, 0x2615), (0x2648, 0x2653), (0x267F, 0x267F), (0x2693, 0x2693), (0x26A1, 0x26A1), (0x26AA, 0x26AB), (0x26BD, 0x26BE),
        (0x26C4, 0x26C5), (0x26CE, 0x26CE), (0x26D4, 0x26D4), (0x26EA, 0x26EA), (0x26F2, 0x26F3), (0x26F5, 0x26F5), (0x26FA, 0x26FA),
        (0x26FD, 0x26FD), (0x2705, 0x2705), (0x270A, 0x270B), (0x2728, 0x2728), (0x274C, 0x274C), (0x274E, 0x274E), (0x2753, 0x2755),
        (0x2757, 0x2757), (0x2795, 0x2797), (0x27B0, 0x27B0), (0x27BF, 0x27BF), (0x2B1B, 0x2B1C), (0x2B50, 0x2B50), (0x2B55, 0x2B55),
        (0x2E80, 0x303E), (0x3041, 0x33FF), (0x3400, 0x4DBF), (0x4E00, 0x9FFF), (0xA000, 0xA4CF), (0xA960, 0xA97F), (0xAC00, 0xD7A3),
        (0xF900, 0xFAFF), (0xFE10, 0xFE19), (0xFE30, 0xFE6F), (0xFF00, 0xFF60), (0xFFE0, 0xFFE6), (0x16FE0, 0x16FE4), (0x17000, 0x18AFF),
        (0x1B000, 0x1B2FF), (0x1F004, 0x1F004), (0x1F0CF, 0x1F0CF), (0x1F18E, 0x1F18E), (0x1F191, 0x1F19A), (0x1F200, 0x1F202),
        (0x1F210, 0x1F23B), (0x1F240, 0x1F248), (0x1F250, 0x1F251), (0x1F260, 0x1F265), (0x1F300, 0x1F320), (0x1F32D, 0x1F335),
        (0x1F337, 0x1F37C), (0x1F37E, 0x1F393), (0x1F3A0, 0x1F3CA), (0x1F3CF, 0x1F3D3), (0x1F3E0, 0x1F3F0), (0x1F3F4, 0x1F3F4),
        (0x1F3F8, 0x1F43E), (0x1F440, 0x1F440), (0x1F442, 0x1F4FC), (0x1F4FF, 0x1F53D), (0x1F54B, 0x1F54E), (0x1F550, 0x1F567),
        (0x1F57A, 0x1F57A), (0x1F595, 0x1F596), (0x1F5A4, 0x1F5A4), (0x1F5FB, 0x1F64F), (0x1F680, 0x1F6C5), (0x1F6CC, 0x1F6CC),
        (0x1F6D0, 0x1F6D2), (0x1F6D5, 0x1F6D7), (0x1F6DC, 0x1F6DF), (0x1F6EB, 0x1F6EC), (0x1F6F4, 0x1F6FC), (0x1F7E0, 0x1F7EB),
        (0x1F7F0, 0x1F7F0), (0x1F90C, 0x1F93A), (0x1F93C, 0x1F945), (0x1F947, 0x1F9FF), (0x1FA70, 0x1FAFF), (0x20000, 0x2FFFD),
        (0x30000, 0x3FFFD),
    ];
}
