using System.Text;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>
/// HTTP(S) links in displayed cells, and local paths that exist when a <see cref="TerminalPaths"/> is given (#792). A cell the CLI printed under an OSC 8 hyperlink opens that link's target (Codex links every
/// URL that way and breaks long ones over rows itself, #472); otherwise a URL is found in the text, and only autowrap joins rows,
/// explicit newlines never do. <see cref="Visible"/> finds every such link on a range of lines at once, cell for cell what
/// <see cref="At"/> would open, so Ctrl can mark them all (#475).
/// </summary>
internal static class TerminalLink
{
    /// <summary>The longest run of autowrapped lines searched for a URL in its text (cells), bounding work on an unbroken stream.</summary>
    private const int MaxWrappedCells = 65536;

    private static readonly Regex Web = new("https?://[^\\s<>\"'`“”‘’]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Local paths (#792), tried in this order: what stands within quotes (it may hold spaces), a word with a slash or an extension, and the
    // same word without brackets, '#', '=' and the like, so (docs/a.png), key=docs/a.png and docs/a.md#L12 are found too. ':' ends a word,
    // which leaves out the line number of a.cs:12.
    private const string PathStart = @"(?<![\w:/\\.~-])";
    private static readonly Regex[] Paths =
    [
        new("\"(?<p>[^\"\r\n]{1,400})\"", RegexOptions.CultureInvariant),
        new("`(?<p>[^`\r\n]{1,400})`", RegexOptions.CultureInvariant),
        new("'(?<p>[^'\r\n]{1,400})'", RegexOptions.CultureInvariant),
        new(PathStart + @"(?<p>file://[^\s<>""'`]+|[A-Za-z]:[\\/][^\s<>""'`“”‘’|*?:]*|[\w.~/\\][^\s<>""'`“”‘’|*?:]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"(?<![\w:/\\.~-])(?<p>[A-Za-z]:[\\/][^\s<>""'`“”‘’|*?:()\[\]{}=,;#]*|[\w.~/\\][^\s<>""'`“”‘’|*?:()\[\]{}=,;#]*)", RegexOptions.CultureInvariant),
    ];

    /// <summary>The links in a line's text, in order and without overlap.</summary>
    private static List<(int Start, int End, string Url)> Matches(string text, TerminalPaths? paths)
    {
        var found = new List<(int Start, int End, string Url)>();
        // A web address is never searched for paths, also not what is trimmed off it.
        var taken = new List<(int Start, int End)>();
        foreach (Match match in Web.Matches(text))
        {
            var url = Trim(match.Value);
            taken.Add((match.Index, match.Index + match.Length));
            if (ExternalLink.IsHttp(url)) found.Add((match.Index, match.Index + url.Length, url));
        }
        if (paths is null) return found;
        foreach (var pattern in Paths)
            foreach (Match match in pattern.Matches(text))
            {
                var group = match.Groups["p"];
                var printed = Trim(group.Value);
                if (printed.IndexOfAny(['/', '\\', '.']) < 0) continue;
                var (start, end) = (group.Index, group.Index + printed.Length);
                if (taken.Exists(t => start < t.End && end > t.Start) || paths.Target(printed) is not { } target) continue;
                taken.Add((start, end));
                found.Add((start, end, target));
            }
        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        return found;
    }

    /// <summary>What a hyperlink the CLI printed opens: a web address, or a file that exists.</summary>
    private static string? Hyperlink(string link, TerminalPaths? paths) => ExternalLink.IsHttp(link) ? link
        : link.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? paths?.Target(link) : null;

    public static string? At(TerminalEmulator terminal, int line, int col, TerminalPaths? paths = null)
    {
        if (line < -terminal.ScrollbackCount || line >= terminal.Rows || col < 0 || col >= terminal.Cols) return null;
        // A scrollback line may be shorter than the terminal is wide (#503): its columns past the end are blanks, also between wrapped lines.
        var hitRow = terminal.Line(line);
        var at = hitRow.Cell(col).Width == 0 && col > 0 ? hitRow.Cell(col - 1) : hitRow.Cell(col);
        // A hyperlink decides on its own: its target is opened only if it is a web address or an existing file, never the visible text instead.
        if (at.Link is { } link) return (at.Flags & CellFlags.Hidden) == 0 ? Hyperlink(link, paths) : null;
        var first = line;
        var last = line;
        while (first > -terminal.ScrollbackCount && terminal.Line(first - 1).Wrapped) first--;
        while (last + 1 < terminal.Rows && terminal.Line(last).Wrapped) last++;
        // Bound work on a pathological unbroken output stream, independently of scrollback size.
        if ((long)(last - first + 1) * terminal.Cols > MaxWrappedCells) return null;
        var text = new StringBuilder();
        var hit = -1;
        for (var y = first; y <= last; y++)
        {
            var row = terminal.Line(y);
            var count = terminal.Cols - (row.Wrapped && row.WideWrapPadding ? 1 : 0);
            for (var x = 0; x < count; x++)
            {
                var cell = row.Cell(x);
                if (y == line && x == col) hit = cell.Width == 0 ? Math.Max(0, text.Length - 1) : text.Length;
                if (cell.Width == 0) continue;
                text.Append((cell.Flags & CellFlags.Hidden) != 0 ? " " : cell.Text ?? " ");
            }
        }
        foreach (var match in Matches(text.ToString(), paths))
            if (hit >= match.Start && hit < match.End) return match.Url;
        return null;
    }

    /// <summary>
    /// Every link on lines <paramref name="top"/> to <paramref name="top"/> + <paramref name="count"/> - 1 (screen and scrollback
    /// numbering as for <see cref="At"/>) as runs of cells per line that open the same URL, in line and column order: the cells
    /// <see cref="At"/> gives a URL, with that URL. A URL wrapped over lines gives a run on each, also on lines just outside the range
    /// it continues from; only lines in the range are returned.
    /// </summary>
    public static IReadOnlyList<LinkSpan> Visible(TerminalEmulator terminal, int top, int count, TerminalPaths? paths = null)
    {
        var spans = new List<LinkSpan>();
        var from = Math.Max(top, -terminal.ScrollbackCount);
        var to = Math.Min(top + Math.Max(0, count), terminal.Rows);
        var hyperlinks = new Dictionary<string, string?>();
        var urls = new string?[terminal.Cols];
        var y = from;
        while (y < to)
        {
            var first = y;
            var last = y;
            while (first > -terminal.ScrollbackCount && terminal.Line(first - 1).Wrapped) first--;
            while (last + 1 < terminal.Rows && terminal.Line(last).Wrapped) last++;
            var end = Math.Min(last, to - 1);
            var text = (long)(last - first + 1) * terminal.Cols > MaxWrappedCells ? null : TextLinks(terminal, first, last, y, end, paths);
            for (var line = y; line <= end; line++)
            {
                // The columns past the end of a shorter scrollback line are blanks: no link is there.
                var cells = terminal.Line(line).Cells;
                var cols = Math.Min(cells.Length, terminal.Cols);
                Array.Clear(urls);
                for (var x = 0; x < cols; x++)
                {
                    var at = cells[x].Width == 0 && x > 0 ? cells[x - 1] : cells[x];
                    if (at.Link is { } link)
                    {
                        if (!hyperlinks.TryGetValue(link, out var target)) hyperlinks[link] = target = Hyperlink(link, paths);
                        urls[x] = (at.Flags & CellFlags.Hidden) == 0 ? target : null;
                    }
                    else urls[x] = text?[line - y][x];
                }
                for (var x = 0; x < cols;)
                {
                    if (urls[x] is not { } url) { x++; continue; }
                    var start = x;
                    while (x < cols && urls[x] == url) x++;
                    spans.Add(new LinkSpan(line, start, x, url));
                }
            }
            y = last + 1;
        }
        return spans;
    }

    /// <summary>The URL <paramref name="spans"/> give a cell (null: none).</summary>
    public static string? In(IReadOnlyList<LinkSpan> spans, int line, int col)
    {
        foreach (var span in spans)
            if (span.Line == line && col >= span.From && col < span.To) return span.Url;
        return null;
    }

    // The URLs found in the text of autowrapped lines first..last, per cell of lines from..to, as At finds them (OSC 8 cells aside).
    private static string?[][] TextLinks(TerminalEmulator terminal, int first, int last, int from, int to, TerminalPaths? paths)
    {
        var result = new string?[to - from + 1][];
        var text = new StringBuilder();
        var hits = new List<(int Line, int Col, int Hit)>();
        for (var y = first; y <= last; y++)
        {
            var row = terminal.Line(y);
            if (y >= from && y <= to) result[y - from] = new string?[terminal.Cols];
            var count = terminal.Cols - (row.Wrapped && row.WideWrapPadding ? 1 : 0);
            for (var x = 0; x < count; x++)
            {
                var cell = row.Cell(x);
                if (y >= from && y <= to) hits.Add((y, x, cell.Width == 0 ? Math.Max(0, text.Length - 1) : text.Length));
                if (cell.Width == 0) continue;
                text.Append((cell.Flags & CellFlags.Hidden) != 0 ? " " : cell.Text ?? " ");
            }
        }
        var matches = Matches(text.ToString(), paths);
        // Hits only grow along the text, so one pass over the matches serves them all.
        var m = 0;
        foreach (var (line, col, hit) in hits)
        {
            while (m < matches.Count && matches[m].End <= hit) m++;
            if (m == matches.Count) break;
            if (hit >= matches[m].Start) result[line - from][col] = matches[m].Url;
        }
        return result;
    }

    private static string Trim(string url)
    {
        var end = url.Length;
        var round = url.Count(c => c == ')') - url.Count(c => c == '(');
        var square = url.Count(c => c == ']') - url.Count(c => c == '[');
        var curly = url.Count(c => c == '}') - url.Count(c => c == '{');
        while (end > 0)
        {
            var c = url[end - 1];
            if (".,;:!?".Contains(c)) { end--; continue; }
            if (c == ')' && round > 0) { round--; end--; continue; }
            if (c == ']' && square > 0) { square--; end--; continue; }
            if (c == '}' && curly > 0) { curly--; end--; continue; }
            break;
        }
        return url[..end];
    }
}

/// <summary>Cells <see cref="From"/> to <see cref="To"/> (exclusive) of a line that open <see cref="Url"/> with Ctrl+click.</summary>
internal readonly record struct LinkSpan(int Line, int From, int To, string Url);
