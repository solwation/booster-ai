using System.Text;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>
/// HTTP(S) links in displayed cells. A cell the CLI printed under an OSC 8 hyperlink opens that link's target (Codex links every
/// URL that way and breaks long ones over rows itself, #472); otherwise a URL is found in the text, and only autowrap joins rows,
/// explicit newlines never do.
/// </summary>
internal static class TerminalLink
{
    private static readonly Regex Web = new("https?://[^\\s<>\"'`“”‘’]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string? At(TerminalEmulator terminal, int line, int col)
    {
        if (line < -terminal.ScrollbackCount || line >= terminal.Rows || col < 0 || col >= terminal.Cols) return null;
        var hitRow = terminal.Line(line).Cells;
        if (col >= hitRow.Length) return null;
        var at = hitRow[col].Width == 0 && col > 0 ? hitRow[col - 1] : hitRow[col];
        // A hyperlink decides on its own: its target is opened only if it is a web address, never the visible text instead.
        if (at.Link is { } link) return (at.Flags & CellFlags.Hidden) == 0 && ExternalLink.IsHttp(link) ? link : null;
        var first = line;
        var last = line;
        while (first > -terminal.ScrollbackCount && terminal.Line(first - 1).Wrapped) first--;
        while (last + 1 < terminal.Rows && terminal.Line(last).Wrapped) last++;
        // Bound work on a pathological unbroken output stream, independently of scrollback size.
        if ((long)(last - first + 1) * terminal.Cols > 65536) return null;
        var text = new StringBuilder();
        var hit = -1;
        for (var y = first; y <= last; y++)
        {
            var row = terminal.Line(y);
            var cells = row.Cells;
            var count = Math.Min(cells.Length, terminal.Cols) - (row.Wrapped && row.WideWrapPadding ? 1 : 0);
            for (var x = 0; x < count; x++)
            {
                var cell = cells[x];
                if (y == line && x == col) hit = cell.Width == 0 ? Math.Max(0, text.Length - 1) : text.Length;
                if (cell.Width == 0) continue;
                text.Append((cell.Flags & CellFlags.Hidden) != 0 ? " " : cell.Text ?? " ");
            }
        }
        foreach (Match match in Web.Matches(text.ToString()))
        {
            var url = Trim(match.Value);
            if (hit >= match.Index && hit < match.Index + url.Length && ExternalLink.IsHttp(url)) return url;
        }
        return null;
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
