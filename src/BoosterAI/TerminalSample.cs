using System.Text;

namespace BoosterAI;

/// <summary>
/// An invented agent screen for screenshots of the terminal view (#367): the kind of output Claude Code writes (its colours for a
/// dark terminal, 24-bit and 256-colour, a diff on coloured backgrounds, dim hints, bold and italic, box drawing, a wide character),
/// fed through the real emulator. Nothing is read from a real tab.
/// </summary>
internal static class TerminalSample
{
    public const int Cols = 100, Rows = 30;
    private const string E = "\u001b[";

    private static string Fg(int r, int g, int b) => $"{E}38;2;{r};{g};{b}m";
    private static string Bg(int r, int g, int b) => $"{E}48;2;{r};{g};{b}m";

    public static string Screen() => Screen(Cols);

    public static string Screen(int cols)
    {
        var s = new StringBuilder();
        var claude = Fg(215, 119, 87);
        var gray = Fg(153, 153, 153);
        var white = Fg(255, 255, 255);
        var green = Fg(78, 186, 101);
        const string reset = E + "0m";
        void Line(string text = "") => s.Append(text).Append(reset).Append("\r\n");
        void Box(string color, params string[] lines)
        {
            Line(color + "╭" + new string('─', cols - 4) + "╮");
            foreach (var l in lines)
            {
                var plain = System.Text.RegularExpressions.Regex.Replace(l, "\u001b\\[[0-9;]*m", "");
                Line(color + "│" + reset + " " + l + reset + new string(' ', Math.Max(0, cols - 6 - plain.Length)) + " " + color + "│");
            }
            Line(color + "╰" + new string('─', cols - 4) + "╯");
        }
        s.Append(E + "?25l");
        Box(claude, claude + "✻" + reset + " Welcome to " + E + "1mClaude Code" + E + "22m!", "",
            gray + "  /help for help, /status for your current setup", "", gray + "  cwd: /srv/atlas");
        Line();
        Line(gray + "> " + reset + "Fix the failing date test in the parser");
        Line();
        Line(white + "⏺" + reset + " I'll look at the test first.");
        Line();
        Line(green + "⏺ " + reset + E + "1mRead" + E + "22m(tests/DateParserTests.cs)");
        Line(gray + "  ⎿  Read " + E + "1m84" + E + "22m lines " + E + "3m(ctrl+r to expand)");
        Line();
        Line(green + "⏺ " + reset + E + "1mUpdate" + E + "22m(src/DateParser.cs)");
        Line(gray + "  ⎿  Updated " + reset + E + "1msrc/DateParser.cs" + E + "22m" + gray + " with 1 addition and 1 removal");
        Line(gray + "       41      " + reset + "var parts = text.Split('-');");
        var diffPad = Math.Max(0, cols - 54);
        Line(Bg(122, 41, 54) + white + "       42 -    var month = int.Parse(parts[2]);" + new string(' ', diffPad));
        Line(Bg(34, 92, 43) + white + "       42 +    var month = int.Parse(parts[1]);" + new string(' ', diffPad));
        Line(gray + "       43      " + reset + "return new DateOnly(year, month, day);");
        Line();
        Line(white + "⏺" + reset + " The month was read from the day's position. All " + E + "38;5;114m128 tests pass" + reset + " now ✓");
        Line();
        Box(gray, "> ");
        var footerGap = Math.Max(4, cols - 48);
        s.Append(gray + "  ? for shortcuts" + new string(' ', footerGap) + E + "38;5;214m◯ Opus 4.1" + reset + gray + " · auto-accept off" + reset);
        // The cursor in the prompt box.
        s.Append($"{E}26;5H" + E + "?25h");
        return s.ToString();
    }

    /// <summary>The cell <see cref="LinkScreen"/>'s pointer rests on: the continuation of its autowrapped URL.</summary>
    public static readonly (int Line, int Col) LinkHover = (5, 4);

    /// <summary>
    /// Invented agent output with every kind of link Ctrl+click opens (#475): an OSC 8 hyperlink showing its URL, one with other text
    /// (a markdown link as Codex prints it), a plain URL long enough to autowrap, the URL of a markdown link in plain text, and paths and
    /// other schemes that are no links.
    /// </summary>
    public static string LinkScreen(int cols = Cols)
    {
        var s = new StringBuilder();
        var gray = Fg(153, 153, 153);
        var white = Fg(255, 255, 255);
        var blue = E + "4m" + Fg(137, 180, 250);
        const string reset = E + "0m";
        static string Osc8(string url, string text) => "\u001b]8;;" + url + "\u0007" + text + "\u001b]8;;\u0007";
        void Line(string text = "") => s.Append(text).Append(reset).Append("\r\n");
        s.Append(E + "?25l");
        Line(gray + "> " + reset + "Is the release ready?");
        Line();
        Line(white + "⏺" + reset + " Yes. The pull request is merged and the notes are published:");
        Line("  Pull request: " + blue + Osc8("https://example.com/atlas/pull/42", "https://example.com/atlas/pull/42"));
        Line("  Build log: https://ci.example.com/atlas/builds/8812/logs?step=integration-tests&attempt=2&view=full&filter=failed-only");
        Line("  Notes: " + blue + Osc8("https://example.com/atlas/releases/v2.4", "v2.4 release notes") + reset + " · see also [the guide](https://example.com/atlas/docs/contributing).");
        Line(gray + "  Not links: /srv/atlas/src/DateParser.cs  ftp://files.example.com/atlas  file:///srv/README.md");
        Line();
        s.Append(gray + "> " + reset + E + "?25h");
        return s.ToString();
    }

    /// <summary>
    /// Distinct neutral sample screens for multi-pane screenshots (#399): pane 0 keeps <see cref="Screen"/>, later panes show
    /// realistic agent output tailored to <paramref name="tab"/> so each pane is visibly independent.
    /// </summary>
    public static string ScreenForPane(TabViewModel tab, int paneIndex, int cols = Cols)
    {
        if (paneIndex <= 0) return Screen(cols);
        var s = new StringBuilder();
        var accent = (paneIndex % 3) switch
        {
            1 => Fg(111, 164, 240),
            2 => Fg(91, 194, 110),
            _ => Fg(232, 169, 58),
        };
        var gray = Fg(153, 153, 153);
        var white = Fg(255, 255, 255);
        var green = Fg(78, 186, 101);
        const string reset = E + "0m";
        void Line(string text = "") => s.Append(text).Append(reset).Append("\r\n");
        var agent = Loc.Display("llm", tab.Llm);
        var model = string.IsNullOrWhiteSpace(tab.Model) ? "" : " · " + tab.Model;
        var dir = string.IsNullOrWhiteSpace(tab.Directory) ? "/srv/" + tab.Name.ToLowerInvariant() : tab.Directory;
        s.Append(E + "?25l");
        Line(accent + "╭" + new string('─', cols - 4) + "╮");
        var header = $"{agent}{model}  —  {tab.Name}";
        Line(accent + "│" + reset + " " + E + "1m" + header + E + "22m" + new string(' ', Math.Max(0, cols - 6 - header.Length)) + " " + accent + "│");
        var cwd = "cwd: " + dir;
        Line(accent + "│" + reset + " " + gray + cwd + reset + new string(' ', Math.Max(0, cols - 6 - cwd.Length)) + " " + accent + "│");
        Line(accent + "╰" + new string('─', cols - 4) + "╯");
        Line();
        switch (paneIndex % 4)
        {
            case 1:
                Line(gray + "> " + reset + "Add pagination tests for the search endpoint");
                Line();
                Line(green + "⏺ " + reset + E + "1mRun" + E + "22m(dotnet test --filter SearchPagination)");
                Line(gray + "  ⎿  Passed!  - Failed: 0, Passed: 24, Skipped: 0 (1.4 s)");
                Line();
                Line(white + "⏺" + reset + " All 24 pagination tests pass, including cursor boundary cases.");
                Line();
                Line(gray + "  Diff summary: tests/SearchPaginationTests.cs (+62 -4)");
                break;
            case 2:
                Line(gray + "> " + reset + "Check memory usage in the worker pool under load");
                Line();
                Line(green + "⏺ " + reset + E + "1mRead" + E + "22m(src/WorkerPool.cs)");
                Line(gray + "  ⎿  Read 142 lines");
                Line();
                Line(white + "⏺" + reset + " Pooled buffers were kept per-task instead of returned in finally.");
                Line(Bg(122, 41, 54) + white + "  88 -  var buf = new byte[65536];" + new string(' ', Math.Max(0, cols - 38)));
                Line(Bg(34, 92, 43) + white + "  88 +  var buf = ArrayPool<byte>.Shared.Rent(65536);" + new string(' ', Math.Max(0, cols - 57)));
                break;
            default:
                Line(gray + "> " + reset + "Summarize the remaining open tasks for the release");
                Line();
                Line(white + "⏺" + reset + " Two items left before tagging:");
                Line("  1. Verify dark-mode contrast on compact headers  " + green + "✓");
                Line("  2. Update changelog entries in docs/DETAILS.md   " + gray + "(in progress)");
                break;
        }
        Line();
        Line(gray + "> " + reset);
        s.Append(E + "?25h");
        return s.ToString();
    }
}
