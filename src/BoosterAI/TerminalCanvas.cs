using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;

namespace BoosterAI;

/// <summary>
/// Draws a <see cref="TerminalViewModel"/>'s emulator as a grid of cells and takes the keyboard, the mouse and the clipboard for it
/// (#367). Every key goes to the CLI (Esc, Tab, arrows, Ctrl combinations and Enter included, <see cref="TerminalInput"/>), except
/// the view's own: Ctrl+Shift+C copies the selection, Ctrl+V, Ctrl+Shift+V, Shift+Insert and a right click paste (text, or an image the agent's way, #396), Ctrl+Shift+W closes the view
/// (<see cref="CloseRequested"/>), Ctrl+Plus/Minus/0 zoom the window (#403), F1 toggles shortcuts (#405), Shift+PageUp/PageDown and the wheel scroll back on the main screen. A drag selects text; Ctrl+click opens a printed HTTP(S) link in the system browser.
/// While the CLI has turned mouse reporting on, left and middle clicks, drags and (at 1003) moves go to it as mouse reports instead
/// (#484, <see cref="TerminalMouse"/>), except with Shift held (a Shift+drag selects) and a Ctrl+click on a link.
/// While Ctrl is held over the view or in it (#475), every link Ctrl+click would open is underlined on the visible lines, the one under
/// the pointer more strongly, and the pointer over it becomes a hand.
/// While the view owns the CLI's size the font keeps its size and the grid follows the view (<see cref="GridSize"/>); otherwise the
/// grid has the CLI's size and is scaled down to fit when it is larger than the view.
/// A row's shaped text is kept between frames (#500, <see cref="RowDrawing"/>): a frame after one changed cell shapes only that row again.
/// </summary>
public sealed class TerminalCanvas : Control
{
    public const double BaseFontSize = 13, MinScale = 0.55;
    /// <summary>How long synchronized output (mode 2026) may hold the screen before it is drawn anyway.</summary>
    public static readonly TimeSpan SyncLimit = TimeSpan.FromMilliseconds(500);
    /// <summary>
    /// The shortest time between two frames of a pane nobody types in (#687): about the view's normal pace, a little under it so a
    /// normal tick that comes early never skips a frame. A pane typed in (<see cref="TerminalViewModel.Typing"/>) draws every change.
    /// </summary>
    public static readonly TimeSpan MinFrame = TimeSpan.FromMilliseconds(25);

    private readonly TerminalPaint _paint = new();
    // What each row on screen draws, kept while the row, the font size and the palette stay the same (#500).
    private readonly Dictionary<TermRow, RowDrawing> _rows = [];
    private double _rowsSize;
    private long _frame;
    private readonly Dictionary<double, (double CellW, double CellH, double Baseline)> _metrics = [];
    private TerminalViewModel? _model;
    private TerminalPalette _palette = TerminalPalette.FromTheme();
    private Typeface _regular, _bold, _italic, _boldItalic;
    private double _cellW, _cellH, _baseline;
    private int _scroll;
    private (int Line, int Col)? _anchor, _extent;
    private bool _selecting;
    private (string Url, Point Position)? _linkPress;
    // The button whose press went to the CLI as a mouse report (#484), and the cell the last report named (moves report a new cell only).
    private int? _reportButton;
    private (int Row, int Col)? _reportedCell;
    // Ctrl held (#475) and where the pointer is over the view (null: elsewhere); the visible links, kept until the screen or scroll changes.
    private KeyModifiers _mods;
    private Point? _pointer;
    private (long Version, int Paths, int Top, int Rows, int Cols, IReadOnlyList<LinkSpan> Spans)? _links;
    private TopLevel? _topLevel;
    internal Func<string, bool> OpenLink { get; set; } = ExternalLink.OpenHttp;
    /// <summary>Opens a local path the user Ctrl+clicked (#792). Away from the UI thread, since a WSL file can be slow to reach.</summary>
    internal Action<string> OpenPath { get; set; }

    private async Task OpenPathAsync(string path)
    {
        if (!await Task.Run(() => TerminalPaths.Open(path))) LinkFailedWindow.ShowPath(this, path);
    }
    private DateTime? _syncSince;
    // What was drawn last: the screen does not change while synchronized output holds it.
    private long _drawnVersion = -1;
    // When the last frame was asked for (MinFrame), and whether a change waits for the next one.
    private long _invalidatedAt = long.MinValue / 2;
    private bool _drawPending;
    /// <summary>Milliseconds for <see cref="MinFrame"/> (tests give it a clock of their own).</summary>
    internal Func<long> Clock { get; set; } = () => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency;
    /// <summary>The frames <see cref="Tick"/> asked for (tests).</summary>
    internal int Invalidations { get; private set; }

    public TerminalCanvas()
    {
        OpenPath = path => _ = OpenPathAsync(path);
        Focusable = true;
        ClipToBounds = true;
        Cursor = IbeamCursor;
        var family = Application.Current?.TryGetResource("MonoFont", null, out var f) == true && f is FontFamily mono ? mono : new FontFamily("monospace");
        _regular = new Typeface(family);
        // SemiBold: BoosterAI's type scale has no heavier weight (and Plex Mono's SemiBold reads as a terminal's bold).
        _bold = new Typeface(family, FontStyle.Normal, FontWeight.SemiBold);
        _italic = new Typeface(family, FontStyle.Italic);
        _boldItalic = new Typeface(family, FontStyle.Italic, FontWeight.SemiBold);
        Measure(BaseFontSize);
    }

    public TerminalViewModel? Model
    {
        get => _model;
        set
        {
            if (_model?.Paths is { } old) old.Changed -= RefreshLinks;
            _model = value;
            if (_model?.Paths is { } paths) paths.Changed += RefreshLinks;
            _scroll = 0;
            _linkPress = null;
            _links = null;
            _selecting = false;
            _reportButton = null;
            _reportedCell = null;
            _anchor = _extent = null;
            _drawnVersion = -1;
            _rows.Clear();
            if (_preview) InvalidateMeasure();
            InvalidateVisual();
        }
    }

    /// <summary>
    /// A read-only miniature for a row's hover preview (#429): no focus, input or cursor; it draws only the screen's rows with content,
    /// scaled down (<see cref="TerminalThumbnail.Layout"/>), and sizes itself to them.
    /// </summary>
    public bool Preview
    {
        get => _preview;
        set
        {
            _preview = value;
            Focusable = !value;
            IsHitTestVisible = !value;
            Cursor = value ? null : IbeamCursor;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }
    private bool _preview;

    /// <summary>What the preview draws now (<see cref="ThumbnailLayout.Empty"/> without a model or content).</summary>
    public ThumbnailLayout PreviewLayout()
    {
        if (_model is not { } model) return ThumbnailLayout.Empty;
        Measure(BaseFontSize);
        var (w, h) = (_cellW, _cellH);
        var layout = TerminalThumbnail.Layout(model.Emulator, w, h, scaledCellH: s => { Measure(BaseFontSize * s); return _cellH; });
        Measure(BaseFontSize);
        return layout;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!_preview) return base.MeasureOverride(availableSize);
        var layout = PreviewLayout();
        if (layout.IsEmpty) return default;
        Measure(BaseFontSize * layout.Scale);
        var size = new Size(Math.Min(layout.Cols * _cellW, TerminalThumbnail.MaxWidth), layout.Count * _cellH);
        Measure(BaseFontSize);
        return size;
    }

    /// <summary>The view closes (Ctrl+Shift+W).</summary>
    public event Action? CloseRequested;

    /// <summary>The colours changed (the theme): read them again.</summary>
    public void RefreshPalette()
    {
        _palette = TerminalPalette.FromTheme();
        _paint.Clear();
        _rows.Clear();
        _drawnVersion = -1;
        InvalidateVisual();
    }

    public TerminalPalette Palette => _palette;

    // The cell at a font size: measured once per size (the font itself never changes), since every frame asks two or three times (#500).
    private void Measure(double size)
    {
        if (!_metrics.TryGetValue(size, out var m))
        {
            var probe = new FormattedText(Probe, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _regular, size, Brushes.Black);
            // A view dragged smaller passes through many scales; the few sizes in use come right back.
            if (_metrics.Count >= 64) _metrics.Clear();
            _metrics[size] = m = (probe.WidthIncludingTrailingWhitespace / 20, Math.Ceiling(probe.Height), probe.Baseline);
        }
        (_cellW, _cellH, _baseline) = m;
    }

    private static readonly string Probe = new('M', 20);
    private sealed record BaseMetrics(FontFamily Family, double CellWidth, double CellHeight);
    private static BaseMetrics? _baseMetrics;

    /// <summary>Base-font character cell dimensions (width, height in DIPs) for minimum multi-pane size calculations (#399).</summary>
    public static (double CellWidth, double CellHeight) BaseCellMetrics()
    {
        var family = Application.Current?.TryGetResource("MonoFont", null, out var f) == true && f is FontFamily mono ? mono : new FontFamily("monospace");
        if (_baseMetrics is not { } known || !known.Family.Equals(family))
        {
            var probe = new FormattedText(Probe, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(family), BaseFontSize, Brushes.Black);
            _baseMetrics = known = new BaseMetrics(family, probe.WidthIncludingTrailingWhitespace / 20, Math.Ceiling(probe.Height));
        }
        return (known.CellWidth, known.CellHeight);
    }

    /// <summary>The cells that fit <paramref name="size"/> at the base font size (what the view asks the CLI for when it owns the size).</summary>
    public (int Cols, int Rows) GridSize(Size size)
    {
        Measure(BaseFontSize);
        return (Math.Max(20, (int)(size.Width / _cellW)), Math.Max(5, (int)(size.Height / _cellH)));
    }

    /// <summary>
    /// The view's timer: plays new output, for as long as the tick's <paramref name="budget"/> gives this pane (#502), and draws
    /// when the screen changed (held while synchronized output lasts, and at most every <see cref="MinFrame"/> unless typed in, #687).
    /// </summary>
    internal void Tick(PlayBudget? budget = null)
    {
        if (_model is null) return;
        var changed = _model.Poll(budget);
        var emulator = _model.Emulator;
        if (emulator.SyncOutput)
        {
            _syncSince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - _syncSince < SyncLimit) return;
        }
        else _syncSince = null;
        if (!changed && !_drawPending && emulator.Version == _drawnVersion) return;
        var now = Clock();
        if (!_model.Typing && now - _invalidatedAt < MinFrame.TotalMilliseconds)
        {
            _drawPending = true;
            return;
        }
        _drawPending = false;
        _invalidatedAt = now;
        Invalidations++;
        if (_preview) InvalidateMeasure();
        InvalidateVisual();
    }

    private IImmutableSolidColorBrush Brush(Color c) => _paint.Brush(c);

    private double Scale()
    {
        if (_model is not { } m || _model.OwnsSize) return 1;
        Measure(BaseFontSize);
        var w = m.Emulator.Cols * _cellW;
        var h = m.Emulator.Rows * _cellH;
        return Math.Clamp(Math.Min(Bounds.Width / w, Bounds.Height / h), MinScale, 1);
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brush(_palette.Background), new Rect(Bounds.Size));
        if (_model is not { } model) return;
        var t = model.Emulator;
        _drawnVersion = t.Version;
        _frame++;
        if (_preview)
        {
            var layout = PreviewLayout();
            // A tab with nothing on its screen yet (or a model without a size) draws only the background: never a zero-size font.
            if (layout.IsEmpty) return;
            var small = BaseFontSize * layout.Scale;
            Measure(small);
            for (var i = 0; i < layout.Count; i++) DrawRow(context, t.Line(layout.First + i), i * _cellH, small, layout.First + i, null);
            ForgetRowsNotDrawn(layout.Count);
            return;
        }
        var size = BaseFontSize * Scale();
        Measure(size);
        _scroll = Math.Min(_scroll, t.ScrollbackCount);
        var selection = SelectionRange();
        var (links, hovered) = LinkMarks();
        for (var y = 0; y < t.Rows; y++)
        {
            var line = y - _scroll;
            DrawRow(context, t.Line(line), y * _cellH, size, line, selection);
        }
        ForgetRowsNotDrawn(t.Rows);
        if (links.Count > 0) DrawLinks(context, links, hovered, size);
        (_marked, _markedHover) = (links.Count > 0, links.Count > 0 ? hovered : null);
        UpdateCursor(hovered);
        if (t.CursorVisible && _scroll == 0 && t.CursorY < t.Rows)
        {
            var rect = new Rect(Math.Min(t.CursorX, t.Cols - 1) * _cellW, t.CursorY * _cellH, _cellW, _cellH);
            if (IsFocused) context.FillRectangle(Brush(Color.FromArgb(0xB0, _palette.Cursor.R, _palette.Cursor.G, _palette.Cursor.B)), rect);
            else context.DrawRectangle(_paint.Pen(_palette.Cursor, 1), rect.Deflate(0.5));
        }
    }

    private void DrawRow(DrawingContext context, TermRow row, double top, double size, int line, ((int Line, int Col) From, (int Line, int Col) To)? selection)
    {
        // A scrollback line may have fewer or more cells than the terminal has columns (#503): the rest is blank, or not shown.
        var cols = Math.Min(row.Cells.Length, _model!.Emulator.Cols);
        var drawing = Drawing(row, cols, size);
        // Backgrounds first, merged over runs of the same colour.
        foreach (var bg in drawing.Backgrounds) context.FillRectangle(bg.Brush, new Rect(bg.From * _cellW, top, (bg.To - bg.From) * _cellW, _cellH));
        if (selection is { } s && line >= s.From.Line && line <= s.To.Line)
        {
            var from = line == s.From.Line ? s.From.Col : 0;
            var to = line == s.To.Line ? s.To.Col + 1 : _model.Emulator.Cols;
            if (to > from) context.FillRectangle(Brush(_palette.Selection), new Rect(from * _cellW, top, (to - from) * _cellW, _cellH));
        }
        foreach (var item in drawing.Items)
        {
            var start = item.From;
            // Box drawing and block elements fill their whole cell, so lines join across rows (a font's glyph is shorter than the line height).
            if (item.Glyph != 0)
            {
                TerminalGlyphs.Draw(context, item.Glyph, new Rect(start * _cellW, top, (item.To - start) * _cellW, _cellH), item.Color, size / BaseFontSize, _paint);
                continue;
            }
            if (item.Line is { } shaped) shaped.Draw(context, new Point(start * _cellW, top + (_cellH - shaped.Height) / 2));
            else context.DrawText(item.Text!, new Point(start * _cellW, top + (_cellH - item.Text!.Height) / 2));
            if ((item.Look & Lines) == 0) continue;
            var pen = _paint.Pen(item.Color, Math.Max(1, size / 13));
            var width = (item.To - start) * _cellW;
            if ((item.Look & CellFlags.Underline) != 0) context.DrawLine(pen, new Point(start * _cellW, top + _cellH - 1.5), new Point(start * _cellW + width, top + _cellH - 1.5));
            if ((item.Look & CellFlags.Strike) != 0) context.DrawLine(pen, new Point(start * _cellW, top + _cellH / 2), new Point(start * _cellW + width, top + _cellH / 2));
            if ((item.Look & CellFlags.Overline) != 0) context.DrawLine(pen, new Point(start * _cellW, top + 0.5), new Point(start * _cellW + width, top + 0.5));
        }
    }

    internal int CachedItemCount(TermRow row) => _rows[row].Items.Count;

    /// <summary>
    /// What a row draws, in columns (where on the view is the frame's business): its background runs, then its text runs and
    /// box-drawing cells from left to right. It depends on the row's cells (<see cref="TermRow.Version"/>), the columns shown, the
    /// font size and the palette (which clear the whole cache), and on nothing else: the selection, the cursor and link marks are
    /// drawn apart, every frame.
    /// </summary>
    private sealed class RowDrawing
    {
        public int Version, Cols;
        public long Frame;
        public readonly List<(int From, int To, IBrush Brush)> Backgrounds = [];
        public readonly List<RowItem> Items = [];
    }

    /// <summary>
    /// A box-drawing run (<see cref="Glyph"/>) or a text run over columns [From, To) with its shaped line
    /// (<see cref="Text"/> instead for a text the formatter breaks into several lines).
    /// </summary>
    private readonly record struct RowItem(int From, int To, Color Color, char Glyph, CellFlags Look, TextLine? Line, FormattedText? Text);

    private RowDrawing Drawing(TermRow row, int cols, double size)
    {
        if (size != _rowsSize)
        {
            _rows.Clear();
            _rowsSize = size;
        }
        if (!_rows.TryGetValue(row, out var drawing)) _rows[row] = drawing = new RowDrawing { Version = row.Version - 1 };
        drawing.Frame = _frame;
        if (drawing.Version == row.Version && drawing.Cols == cols) return drawing;
        (drawing.Version, drawing.Cols) = (row.Version, cols);
        drawing.Backgrounds.Clear();
        drawing.Items.Clear();
        var cells = row.Cells;
        var x = 0;
        while (x < cols)
        {
            var bg = _palette.Colors(cells[x]).Bg;
            var end = x + 1;
            while (end < cols && _palette.Colors(cells[end]).Bg == bg) end++;
            if (bg != _palette.Background) drawing.Backgrounds.Add((x, end, Brush(bg)));
            x = end;
        }
        // Text: runs of plain ASCII with the same look as one string; anything else one cell at a time, at its own column, so a
        // glyph from a fallback font of another width never shifts the grid.
        x = 0;
        var text = _rowText;
        while (x < cols)
        {
            var cell = cells[x];
            if (cell.Width == 0 || cell.Text is null || (cell.Flags & CellFlags.Hidden) != 0) { x++; continue; }
            var (fg, _) = _palette.Colors(cell);
            if (cell.Text.Length == 1 && TerminalGlyphs.Handles(cell.Text[0]))
            {
                var first = x++;
                if (cell.Text[0] is '─' or '━' or '═')
                    while (x < cols && cells[x].Text == cell.Text && cells[x].Width != 0 &&
                        (cells[x].Flags & CellFlags.Hidden) == 0 && _palette.Colors(cells[x]).Fg == fg) x++;
                drawing.Items.Add(new RowItem(first, x, fg, cell.Text[0], CellFlags.None, null, null));
                continue;
            }
            var look = cell.Flags & Look;
            var start = x;
            text.Clear();
            text.Append(cell.Text);
            x += Math.Max(1, (int)cell.Width);
            if (IsAscii(cell.Text) && !TerminalGlyphs.Handles(cell.Text[0]))
                for (var end = TextRunEnd(_palette, cells, x, cols, fg, look); x < end; x++) text.Append(cells[x].Text ?? " ");
            var end2 = text.Length;
            while (end2 > 0 && char.IsWhiteSpace(text[end2 - 1])) end2--;
            if (end2 == 0) continue;
            var s2 = text.ToString(0, end2);
            var face = (look & CellFlags.Bold) != 0 ? (look & CellFlags.Italic) != 0 ? _boldItalic : _bold : (look & CellFlags.Italic) != 0 ? _italic : _regular;
            var shaped = Shape(s2, face, size, Brush(fg));
            drawing.Items.Add(new RowItem(start, x, fg, '\0', look, shaped,
                shaped is null ? new FormattedText(s2, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, Brush(fg)) : null));
        }
        return drawing;
    }

    private readonly StringBuilder _rowText = new();

    /// <summary>
    /// The one line a <see cref="FormattedText"/> of the same text formats and draws, kept so that it is shaped once and not on every
    /// frame (a FormattedText shapes its text again each time it is measured or drawn). Null when the text is not exactly one line.
    /// </summary>
    private static TextLine? Shape(string text, Typeface face, double size, IBrush brush)
    {
        var run = new GenericTextRunProperties(face, size, null, brush, null, BaselineAlignment.Baseline, CultureInfo.InvariantCulture);
        var paragraph = new GenericTextParagraphProperties(FlowDirection.LeftToRight, TextAlignment.Left, false, false, run, TextWrapping.WrapWithOverflow, 0, 0, 0);
        var shaped = TextFormatter.Current.FormatLine(new RunSource(text, run), 0, double.PositiveInfinity, paragraph);
        return shaped is { HasOverflowed: false } && shaped.Length >= text.Length ? shaped : null;
    }

    private sealed class RunSource(string text, TextRunProperties properties) : ITextSource
    {
        public TextRun GetTextRun(int index) => index >= text.Length ? new TextEndOfParagraph() : new TextCharacters(text.AsMemory(index), properties);
    }

    // Rows that left the view (scrolled away, or another screen): their drawings go, so the cache never outgrows the view.
    private void ForgetRowsNotDrawn(int drawn)
    {
        if (_rows.Count <= drawn) return;
        foreach (var (row, drawing) in _rows)
            if (drawing.Frame != _frame) _rows.Remove(row);
    }

    private static bool IsAscii(string s) => s.Length == 1 && s[0] < 0x7F;

    private const CellFlags Look = CellFlags.Bold | CellFlags.Italic | CellFlags.Underline | CellFlags.Strike | CellFlags.Overline;
    private const CellFlags Lines = CellFlags.Underline | CellFlags.Strike | CellFlags.Overline;

    /// <summary>
    /// Where a text run that started before <paramref name="from"/> with colour <paramref name="fg"/> and look <paramref name="look"/>
    /// ends (exclusive): it takes the following single-width ASCII cells of the same colour and look. A blank (a space) only shows its
    /// lines, so it joins when it has the run's underline/strike/overline (and, if any, its colour): a plain run keeps its blanks in one
    /// string, while an underlined one stops at its last underlined cell instead of underlining the plain blank after it (#477).
    /// </summary>
    internal static int TextRunEnd(TerminalPalette palette, TermCell[] cells, int from, int cols, Color fg, CellFlags look)
    {
        var x = from;
        while (x < cols && cells[x] is { Width: 1 } next && (next.Flags & CellFlags.Hidden) == 0
            && (next.Text is null
                ? (next.Flags & Lines) == (look & Lines) && ((look & Lines) == 0 || palette.Colors(next).Fg == fg)
                : IsAscii(next.Text) && (next.Flags & Look) == look && palette.Colors(next).Fg == fg))
            x++;
        return x;
    }

    // Every marked link a faint tint and a quiet underline in the accent colour (also over a link the CLI underlines itself); the hovered
    // one (all its cells, on every line) a stronger tint and a firmer line. Drawn over the text, so the tints stay light.
    private void DrawLinks(DrawingContext context, IReadOnlyList<LinkSpan> links, string? hovered, double size)
    {
        var accent = _palette.Cursor;
        var quiet = _paint.Pen(Color.FromArgb(0xC0, accent.R, accent.G, accent.B), Math.Max(1, size / 13));
        var firm = _paint.Pen(accent, Math.Max(2, size / 6.5));
        var faint = Brush(Color.FromArgb(0x1C, accent.R, accent.G, accent.B));
        var tint = Brush(Color.FromArgb(0x40, accent.R, accent.G, accent.B));
        foreach (var span in links)
        {
            var top = (span.Line + _scroll) * _cellH;
            var (left, right) = (span.From * _cellW, span.To * _cellW);
            var hot = span.Url == hovered;
            context.FillRectangle(hot ? tint : faint, new Rect(left, top, right - left, _cellH));
            var y = top + _cellH - (hot ? 1.5 : 1);
            context.DrawLine(hot ? firm : quiet, new Point(left, y), new Point(right, y));
        }
    }

    // ---- Keyboard ----

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_model is not { } model || e.Handled) return;
        var mods = e.KeyModifiers & ~KeyModifiers.Meta;
        var ctrlShift = mods == (KeyModifiers.Control | KeyModifiers.Shift);
        if (ctrlShift && e.Key == Key.C) { _ = CopyAsync(); e.Handled = true; return; }
        if (ctrlShift && e.Key == Key.W) { CloseRequested?.Invoke(); e.Handled = true; return; }
        if ((ctrlShift || mods == KeyModifiers.Control) && e.Key == Key.V || mods == KeyModifiers.Shift && e.Key == Key.Insert) { _ = PasteAsync(); e.Handled = true; return; }
        if (mods == KeyModifiers.Shift && e.Key is Key.PageUp or Key.PageDown)
        {
            ScrollBy(e.Key == Key.PageUp ? model.Emulator.Rows - 1 : -(model.Emulator.Rows - 1));
            e.Handled = true;
            return;
        }
        // Alt+F4 still closes the window; window zoom (#403), F11 fullscreen (#404) and unmodified F1 shortcuts (#405) stay with BoosterAI, never sent to the agent.
        if (e.Key == Key.F4 && mods == KeyModifiers.Alt) return;
        if (e.Key == Key.F1 && mods == KeyModifiers.None) return;
        if (MainZoom.Command(e.Key, e.KeyModifiers, e.KeySymbol) != ZoomKey.None) return;
        if (e.Key == Key.F11 && mods == KeyModifiers.None) return;
        if (TerminalInput.Encode(e.Key, mods, model.Emulator.AppCursorKeys, model.Emulator.ExtendedKeys) is { } keys)
        {
            Type(keys);
            e.Handled = true;
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_model is null || e.Handled || TerminalInput.Text(e.Text) is not { } text) return;
        Type(text);
        e.Handled = true;
    }

    private void Type(string keys)
    {
        _model!.Send(keys);
        _anchor = _extent = null;
        if (_scroll != 0) { _scroll = 0; InvalidateVisual(); }
    }

    private async Task CopyAsync()
    {
        if (SelectedText() is { Length: > 0 } text && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await ClipboardPaste.TryAsync(() => clipboard.SetTextAsync(text), m => _model?.ShowNotice(m));
    }

    /// <summary>
    /// Text as a (bracketed) paste; an image alone (no text) the way the tab's agent takes one (#396,
    /// <see cref="TerminalViewModel.PasteImage"/>): its paste key, or the path of a saved PNG.
    /// </summary>
    private async Task PasteAsync()
    {
        await ClipboardPaste.TryAsync(PasteCoreAsync, m => _model?.ShowNotice(m));
    }

    private async Task PasteCoreAsync()
    {
        if (_model is not { } model || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var text = await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard);
        var hasImage = string.IsNullOrEmpty(text)
            && (await Avalonia.Input.Platform.ClipboardExtensions.GetDataFormatsAsync(clipboard)).Contains(DataFormat.Bitmap);
        bool sent;
        switch (ClipboardPaste.Decide(text, hasImage))
        {
            case PasteKind.Text:
                model.Paste(text!);
                sent = true;
                break;
            case PasteKind.Image when model.ImageMethod == ImagePaste.Path:
                Avalonia.Media.Imaging.Bitmap? bitmap = null;
                // An image the platform cannot decode counts as none: the view then says it could not be saved.
                try { bitmap = await Avalonia.Input.Platform.ClipboardExtensions.TryGetBitmapAsync(clipboard); }
                catch (Exception e) when (e is not OutOfMemoryException) { }
                using (bitmap)
                    sent = model.PasteImage(bitmap is null ? null : stream => bitmap.Save(stream));
                break;
            case PasteKind.Image:
                sent = model.PasteImage(null);
                break;
            default:
                return;
        }
        if (sent && _scroll != 0) { _scroll = 0; InvalidateVisual(); }
    }

    // ---- Mouse: selection, paste, wheel ----

    private (int Line, int Col) CellAt(Point p)
    {
        var t = _model!.Emulator;
        var col = Math.Clamp((int)(p.X / _cellW), 0, t.Cols - 1);
        var row = Math.Clamp((int)(p.Y / _cellH), 0, t.Rows - 1);
        return (row - _scroll, col);
    }

    private bool IsInsideGrid(Point p) => _model is { } model && p.X >= 0 && p.Y >= 0
        && p.X < model.Emulator.Cols * _cellW && p.Y < model.Emulator.Rows * _cellH;

    /// <summary>Mouse reports go to the model's CLI (tests replace it).</summary>
    internal Action<string>? SendInput { get; set; }

    private void Report(string? report)
    {
        if (report is null) return;
        if (SendInput is { } send) send(report);
        else _model?.Send(report);
    }

    /// <summary>
    /// The screen cell a click or move at <paramref name="p"/> is reported for (#484), or null when it stays with the view: without
    /// mouse reporting, with Shift held (selection), outside the grid or while the view is scrolled back into the scrollback.
    /// </summary>
    private (int Row, int Col)? ReportCell(Point p, KeyModifiers mods)
    {
        if (_preview || _model is not { } model || model.Emulator.MouseMode == 0 || mods.HasFlag(KeyModifiers.Shift) || _scroll != 0
            || !IsInsideGrid(p)) return null;
        return ScreenCell(p);
    }

    /// <summary>The screen cell (not the scrolled line) nearest to <paramref name="p"/>.</summary>
    private (int Row, int Col) ScreenCell(Point p)
    {
        var (line, col) = CellAt(p);
        return (line + _scroll, col);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_model is null) return;
        Focus(NavigationMethod.Pointer);
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed)
        {
            _ = PasteAsync();
            e.Handled = true;
            return;
        }
        var button = point.Properties.IsLeftButtonPressed ? TerminalMouse.Left : point.Properties.IsMiddleButtonPressed ? TerminalMouse.Middle : -1;
        if (button < 0) return;
        // With mouse reporting on, a left or middle click goes to the CLI (#484); Ctrl+click on a link still opens it, Shift still selects.
        if (_reportButton is null && !_selecting && ReportCell(point.Position, e.KeyModifiers) is { } at
            && !(button == TerminalMouse.Left && e.KeyModifiers == KeyModifiers.Control && TerminalLink.At(_model.Emulator, at.Row, at.Col, _model.Paths) is not null))
        {
            Report(TerminalMouse.Report(_model.Emulator, button, at.Row, at.Col, e.KeyModifiers));
            _reportButton = button;
            _reportedCell = at;
            if (_anchor is not null) { _anchor = _extent = null; InvalidateVisual(); }
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (button != TerminalMouse.Left || _reportButton is not null) return;
        _anchor = _extent = CellAt(point.Position);
        var cell = _anchor.Value;
        _linkPress = e.KeyModifiers == KeyModifiers.Control && IsInsideGrid(point.Position)
            && TerminalLink.At(_model.Emulator, cell.Line, cell.Col, _model.Paths) is { } url ? (url, point.Position) : null;
        _selecting = true;
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Hover(e.GetPosition(this), e.KeyModifiers);
        if (_model is null) return;
        if (!_selecting)
        {
            ReportMotion(e.GetPosition(this), e.KeyModifiers);
            return;
        }
        if (_linkPress is { } press && ((Vector)(e.GetPosition(this) - press.Position)).Length > 4) _linkPress = null;
        _extent = CellAt(e.GetPosition(this));
        InvalidateVisual();
    }

    /// <summary>A move to a new cell, as a report with the held button at 1002/1003 or without one at 1003 (#484).</summary>
    private void ReportMotion(Point p, KeyModifiers mods)
    {
        var t = _model!.Emulator;
        if (!TerminalMouse.ReportsMotion(t, _reportButton is not null)) return;
        // A drag keeps reporting with Shift held and while the pointer is still over the view; only cells inside the grid are named.
        if ((_reportButton is null ? ReportCell(p, mods) : IsInsideGrid(p) ? ScreenCell(p) : null) is not { } at
            || at == _reportedCell) return;
        _reportedCell = at;
        Report(TerminalMouse.Report(t, _reportButton ?? TerminalMouse.NoButton, at.Row, at.Col, mods, motion: true));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_reportButton is { } button)
        {
            if (e.InitialPressMouseButton != (button == TerminalMouse.Left ? MouseButton.Left : MouseButton.Middle)) return;
            _reportButton = null;
            e.Pointer.Capture(null);
            e.Handled = true;
            // The release goes to the CLI wherever it happens (it saw the press), at the nearest cell of the grid.
            var at = ScreenCell(e.GetPosition(this));
            _reportedCell = at;
            Report(TerminalMouse.Report(_model!.Emulator, button, at.Row, at.Col, e.KeyModifiers, release: true));
            return;
        }
        if (!_selecting) return;
        _selecting = false;
        var press = _linkPress;
        _linkPress = null;
        e.Pointer.Capture(null);
        if (press is { } link && e.InitialPressMouseButton == MouseButton.Left && e.KeyModifiers == KeyModifiers.Control
            && ((Vector)(e.GetPosition(this) - link.Position)).Length <= 4 && IsInsideGrid(e.GetPosition(this)))
        {
            var cell = CellAt(e.GetPosition(this));
            if (TerminalLink.At(_model!.Emulator, cell.Line, cell.Col, _model.Paths) == link.Url)
            {
                _anchor = _extent = null;
                if (link.Url.StartsWith(TerminalPaths.Prefix, StringComparison.Ordinal)) OpenPath(link.Url[TerminalPaths.Prefix.Length..]);
                else OpenLink(link.Url);
                e.Handled = true;
                InvalidateVisual();
                return;
            }
        }
        // A click without a drag selects nothing.
        if (_anchor == _extent) { _anchor = _extent = null; InvalidateVisual(); }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        // A second finger can transfer the gesture to the window for a pinch (#730).
        if (e.Pointer.Type == PointerType.Touch && _selecting)
        {
            _selecting = false;
            _anchor = _extent = null;
            InvalidateVisual();
        }
        // A reported press whose release never comes here (the window lost the pointer): release it at the last cell, so the CLI
        // does not keep a button held and the next click is reported again.
        if (_reportButton is not { } button) return;
        _reportButton = null;
        if (_model is { } model && _reportedCell is { } at) Report(TerminalMouse.Report(model.Emulator, button, at.Row, at.Col, release: true));
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        Hover(e.GetPosition(this), e.KeyModifiers);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointer = null;
        RefreshLinks();
    }

    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        // Ctrl may be released elsewhere: start again from no modifier (the next key or pointer event tells).
        _mods = KeyModifiers.None;
        RefreshLinks();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Ctrl pressed or released while the pointer is still, in this view or anywhere in its window (a hovered, unfocused pane);
        // handled keys too, and never handled here: the key still goes where it went.
        _topLevel = TopLevel.GetTopLevel(this);
        _topLevel?.AddHandler(KeyDownEvent, OnWindowKey, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        _topLevel?.AddHandler(KeyUpEvent, OnWindowKey, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        if (_topLevel is WindowBase window) window.Deactivated += OnWindowDeactivated;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _topLevel?.RemoveHandler(KeyDownEvent, OnWindowKey);
        _topLevel?.RemoveHandler(KeyUpEvent, OnWindowKey);
        if (_topLevel is WindowBase window) window.Deactivated -= OnWindowDeactivated;
        _topLevel = null;
        _mods = KeyModifiers.None;
        _pointer = null;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        _mods = KeyModifiers.None;
        RefreshLinks();
    }

    private void OnWindowKey(object? sender, KeyEventArgs e)
    {
        _mods = Modifiers(e.Key, e.KeyModifiers, e.RoutedEvent == KeyDownEvent);
        RefreshLinks();
    }

    /// <summary>
    /// The modifiers held after a key event: the event's, with Ctrl itself counted as held on its own press and released on its own
    /// release (platforms differ in whether the event's modifiers already include the key's change).
    /// </summary>
    internal static KeyModifiers Modifiers(Key key, KeyModifiers mods, bool down) => key is Key.LeftCtrl or Key.RightCtrl
        ? down ? mods | KeyModifiers.Control : mods & ~KeyModifiers.Control
        : mods;

    private void Hover(Point position, KeyModifiers mods)
    {
        _pointer = position;
        _mods = mods;
        RefreshLinks();
    }

    /// <summary>Exactly Ctrl, as a click needs to open a link (Ctrl+Shift selects).</summary>
    private bool CtrlHeld => (_mods & ~KeyModifiers.Meta) == KeyModifiers.Control;

    /// <summary>
    /// The links to mark now and the URL under the pointer (#475): none in a preview, without exactly Ctrl held, or while the view
    /// neither has the focus nor the pointer. Only the visible lines are searched, once per screen version and scroll position.
    /// </summary>
    internal (IReadOnlyList<LinkSpan> Links, string? Hovered) LinkMarks()
    {
        if (_preview || _model is not { } model || !CtrlHeld || !IsFocused && _pointer is null)
        {
            _links = null; // the next press of Ctrl looks again, also for files made since
            return ([], null);
        }
        var t = model.Emulator;
        var top = -Math.Min(_scroll, t.ScrollbackCount);
        if (_links is not { } cached || cached.Version != t.Version || cached.Paths != (model.Paths?.Version ?? 0) || cached.Top != top || cached.Rows != t.Rows || cached.Cols != t.Cols)
            _links = cached = (t.Version, model.Paths?.Version ?? 0, top, t.Rows, t.Cols, TerminalLink.Visible(t, top, t.Rows, model.Paths));
        string? hovered = null;
        if (_pointer is { } p && IsInsideGrid(p))
        {
            var (line, col) = CellAt(p);
            hovered = TerminalLink.In(cached.Spans, line, col);
        }
        return (cached.Spans, hovered);
    }

    /// <summary>The pointer over a cell: a hand over a link while exactly Ctrl is held, otherwise the text cursor.</summary>
    internal static StandardCursorType CursorFor(KeyModifiers mods, string? link) =>
        (mods & ~KeyModifiers.Meta) == KeyModifiers.Control && link is not null ? StandardCursorType.Hand : StandardCursorType.Ibeam;

    /// <summary>The pointer's shape now (tests).</summary>
    internal StandardCursorType CursorKind { get; private set; } = StandardCursorType.Ibeam;

    private Cursor? _ibeam, _hand;
    private Cursor IbeamCursor => _ibeam ??= new Cursor(StandardCursorType.Ibeam);

    private void UpdateCursor(string? hovered)
    {
        if (_preview) return;
        var kind = CursorFor(_mods, hovered);
        if (kind == CursorKind) return;
        CursorKind = kind;
        Cursor = kind == StandardCursorType.Hand ? _hand ??= new Cursor(StandardCursorType.Hand) : IbeamCursor;
    }

    // The marks and the pointer follow a change of Ctrl, the pointer or focus; drawing happens only when there is or was something to show.
    private bool _marked;

    private void RefreshLinks()
    {
        if (_model is null || _preview) return;
        var (links, hovered) = LinkMarks();
        UpdateCursor(hovered);
        var marked = links.Count > 0;
        var key = marked ? hovered : null;
        if (marked != _marked || marked && key != _markedHover)
        {
            _marked = marked;
            _markedHover = key;
            InvalidateVisual();
        }
    }
    private string? _markedHover;

    /// <summary>Shows Ctrl held with the pointer over a cell (screenshots, #475; a headless render has no keyboard or pointer).</summary>
    internal void ShowSampleCtrl((int Line, int Col) cell)
    {
        Measure(BaseFontSize * Scale());
        Hover(new Point((cell.Col + 0.5) * _cellW, (cell.Line + _scroll + 0.5) * _cellH), KeyModifiers.Control);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_model is not { } model) return;
        var t = model.Emulator;
        var lines = (int)Math.Round(e.Delta.Y * 3);
        if (lines == 0) return;
        e.Handled = true;
        var (line, col) = CellAt(e.GetPosition(this));
        var input = TerminalWheel.Input(t, lines, line + _scroll, col, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        if (input is null) { ScrollBy(lines); return; }
        foreach (var sequence in input) model.Send(sequence);
    }

    internal void ScrollBy(int lines)
    {
        if (_model is null) return;
        _scroll = Math.Clamp(_scroll + lines, 0, _model.Emulator.ScrollbackCount);
        InvalidateVisual();
    }

    private ((int Line, int Col) From, (int Line, int Col) To)? SelectionRange()
    {
        if (_anchor is not { } a || _extent is not { } b || a == b) return null;
        return a.CompareTo(b) <= 0 ? (a, b) : (b, a);
    }

    /// <summary>The selected text: lines joined with line breaks, except where the CLI's text wrapped; trailing blanks removed.</summary>
    public string? SelectedText()
    {
        if (_model is null || SelectionRange() is not { } s) return null;
        var t = _model.Emulator;
        var text = new StringBuilder();
        for (var line = s.From.Line; line <= s.To.Line; line++)
        {
            if (line < -t.ScrollbackCount || line >= t.Rows) continue;
            var row = t.Line(line);
            text.Append(row.Text(line == s.From.Line ? s.From.Col : 0, line == s.To.Line ? s.To.Col + 1 : int.MaxValue));
            if (line < s.To.Line && !row.Wrapped) text.Append('\n');
        }
        return text.ToString();
    }

    /// <summary>Selects from one cell to another (tests; a drag does the same).</summary>
    internal void Select((int Line, int Col) from, (int Line, int Col) to)
    {
        _anchor = from;
        _extent = to;
        InvalidateVisual();
    }
}

/// <summary>
/// A terminal view's brushes and pens, one per colour (and per pen width and cap), made once and used again on every frame (#500).
/// </summary>
internal sealed class TerminalPaint
{
    // A CLI may print any 24-bit colour: past this many the set starts over.
    private const int Limit = 4096;
    private readonly Dictionary<Color, ImmutableSolidColorBrush> _brushes = [];
    private readonly Dictionary<(Color Color, double Thickness, PenLineCap Cap), ImmutablePen> _pens = [];

    public ImmutableSolidColorBrush Brush(Color color)
    {
        if (_brushes.TryGetValue(color, out var brush)) return brush;
        if (_brushes.Count >= Limit) _brushes.Clear();
        return _brushes[color] = new ImmutableSolidColorBrush(color);
    }

    public ImmutablePen Pen(Color color, double thickness, PenLineCap cap = PenLineCap.Flat)
    {
        if (_pens.TryGetValue((color, thickness, cap), out var pen)) return pen;
        if (_pens.Count >= Limit) _pens.Clear();
        return _pens[(color, thickness, cap)] = new ImmutablePen(Brush(color), thickness, lineCap: cap);
    }

    // A view can pass through many sizes and double-line lengths during a resize.
    private readonly Dictionary<(char Glyph, Size Size, double Scale), StreamGeometry> _paths = [];

    public StreamGeometry PathFor(char glyph, Size size, double scale)
    {
        var key = (glyph, size, scale);
        if (_paths.TryGetValue(key, out var path)) return path;
        if (_paths.Count >= 128) _paths.Clear();
        return _paths[key] = TerminalGlyphs.CreatePath(glyph, size, scale);
    }

    public void Clear()
    {
        _brushes.Clear();
        _pens.Clear();
    }
}

/// <summary>
/// Box drawing (U+2500–U+257F: light, heavy, double and rounded lines) and block elements (U+2580–U+259F) drawn as geometry that
/// fills the cell, as terminals do, so frames have no gaps between rows whatever the font. Others are left to the font.
/// </summary>
internal static class TerminalGlyphs
{
    // Per character: the weight toward up, down, left and right (0 none, 1 light, 2 heavy, 3 double).
    private static readonly Dictionary<char, (byte U, byte D, byte L, byte R)> Lines = new()
    {
        ['─'] = (0, 0, 1, 1), ['│'] = (1, 1, 0, 0), ['┌'] = (0, 1, 0, 1), ['┐'] = (0, 1, 1, 0), ['└'] = (1, 0, 0, 1), ['┘'] = (1, 0, 1, 0),
        ['├'] = (1, 1, 0, 1), ['┤'] = (1, 1, 1, 0), ['┬'] = (0, 1, 1, 1), ['┴'] = (1, 0, 1, 1), ['┼'] = (1, 1, 1, 1),
        ['━'] = (0, 0, 2, 2), ['┃'] = (2, 2, 0, 0), ['┏'] = (0, 2, 0, 2), ['┓'] = (0, 2, 2, 0), ['┗'] = (2, 0, 0, 2), ['┛'] = (2, 0, 2, 0),
        ['┣'] = (2, 2, 0, 2), ['┫'] = (2, 2, 2, 0), ['┳'] = (0, 2, 2, 2), ['┻'] = (2, 0, 2, 2), ['╋'] = (2, 2, 2, 2),
        ['═'] = (0, 0, 3, 3), ['║'] = (3, 3, 0, 0), ['╔'] = (0, 3, 0, 3), ['╗'] = (0, 3, 3, 0), ['╚'] = (3, 0, 0, 3), ['╝'] = (3, 0, 3, 0),
        ['╠'] = (3, 3, 0, 3), ['╣'] = (3, 3, 3, 0), ['╦'] = (0, 3, 3, 3), ['╩'] = (3, 0, 3, 3), ['╬'] = (3, 3, 3, 3),
        ['╴'] = (0, 0, 1, 0), ['╵'] = (1, 0, 0, 0), ['╶'] = (0, 0, 0, 1), ['╷'] = (0, 1, 0, 0),
    };

    public static bool Handles(char c) => Lines.ContainsKey(c) || c is >= '╭' and <= '╰' || c is >= '\u2580' and <= '\u2593';

    // Double lines start at the left edge. Rounded corners are relative to the pixel-aligned
    // centre, so a fractional cell width does not move the vertical arm off its column.
    internal static StreamGeometry CreatePath(char glyph, Size size, double scale)
    {
        var path = new StreamGeometry();
        using var g = path.Open();
        if (glyph == '═')
        {
            var offset = Math.Max(1, Math.Round(scale)) * 1.5;
            foreach (var y in new[] { -offset, offset })
            {
                g.BeginFigure(new Point(0, y), false);
                g.LineTo(new Point(size.Width, y));
                g.EndFigure(false);
            }
        }
        else
        {
            var radius = Math.Min(size.Width, size.Height) / 2;
            var sy = glyph is '╭' or '╮' ? 1 : -1;
            var sx = glyph is '╭' or '╰' ? 1 : -1;
            g.BeginFigure(new Point(0, (sy > 0 ? size.Height : 0) - Math.Floor(size.Height / 2) - 0.5), false);
            g.LineTo(new Point(0, sy * radius));
            g.QuadraticBezierTo(default, new Point(sx * radius, 0));
            g.LineTo(new Point(sx * size.Width / 2, 0));
            g.EndFigure(false);
        }
        return path;
    }

    public static bool Draw(DrawingContext context, char c, Rect cell, Color color, double scale, TerminalPaint paint)
    {
        var brush = paint.Brush(color);
        var light = Math.Max(1, Math.Round(scale));
        var (cx, cy) = (Math.Floor(cell.X + cell.Width / 2) + 0.5, Math.Floor(cell.Y + cell.Height / 2) + 0.5);
        if (c is '─' or '━')
        {
            var pen = paint.Pen(color, c == '━' ? light * 2 : light, PenLineCap.Square);
            context.DrawLine(pen, new Point(cell.Left, cy), new Point(cell.Right, cy));
            return true;
        }
        if (c is '═' or >= '╭' and <= '╰')
        {
            using var move = context.PushTransform(Matrix.CreateTranslation(c == '═' ? cell.Left : cx, cy));
            context.DrawGeometry(null, paint.Pen(color, light), paint.PathFor(c, cell.Size, scale));
            return true;
        }
        if (Lines.TryGetValue(c, out var w))
        {
            void Arm(byte weight, Point to, bool vertical)
            {
                if (weight == 0) return;
                var from = new Point(cx, cy);
                if (weight == 3)
                {
                    var o = light * 1.5;
                    var pen = paint.Pen(color, light);
                    var d = vertical ? new Vector(o, 0) : new Vector(0, o);
                    context.DrawLine(pen, from - d, to - d);
                    context.DrawLine(pen, from + d, to + d);
                    return;
                }
                context.DrawLine(paint.Pen(color, weight == 2 ? light * 2 : light, PenLineCap.Square), from, to);
            }
            Arm(w.U, new Point(cx, cell.Top), true);
            Arm(w.D, new Point(cx, cell.Bottom), true);
            Arm(w.L, new Point(cell.Left, cy), false);
            Arm(w.R, new Point(cell.Right, cy), false);
            return true;
        }
        if (c is >= '\u2580' and <= '\u2593')
        {
            Rect? block = c switch
            {
                '\u2580' => cell.WithHeight(cell.Height / 2),
                >= '\u2581' and <= '\u2588' => new Rect(cell.X, cell.Bottom - cell.Height * (c - '\u2580') / 8, cell.Width, cell.Height * (c - '\u2580') / 8),
                >= '\u2589' and <= '\u258F' => cell.WithWidth(cell.Width * ('\u2590' - c) / 8),
                '\u2590' => new Rect(cell.X + cell.Width / 2, cell.Y, cell.Width / 2, cell.Height),
                _ => null,
            };
            if (block is { } b) { context.FillRectangle(brush, b); return true; }
            // Shades: the colour at a quarter, half or three quarters.
            var alpha = (c - '\u2590') * 0.25;
            using (context.PushOpacity(alpha)) context.FillRectangle(brush, cell);
            return true;
        }
        return false;
    }
}
