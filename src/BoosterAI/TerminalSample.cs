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

    public static string Screen()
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
            Line(color + "╭" + new string('─', Cols - 4) + "╮");
            foreach (var l in lines)
            {
                var plain = System.Text.RegularExpressions.Regex.Replace(l, "\u001b\\[[0-9;]*m", "");
                Line(color + "│" + reset + " " + l + reset + new string(' ', Math.Max(0, Cols - 6 - plain.Length)) + " " + color + "│");
            }
            Line(color + "╰" + new string('─', Cols - 4) + "╯");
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
        Line(Bg(122, 41, 54) + white + "       42 -    var month = int.Parse(parts[2]);" + new string(' ', 46));
        Line(Bg(34, 92, 43) + white + "       42 +    var month = int.Parse(parts[1]);" + new string(' ', 46));
        Line(gray + "       43      " + reset + "return new DateOnly(year, month, day);");
        Line();
        Line(white + "⏺" + reset + " The month was read from the day's position. All " + E + "38;5;114m128 tests pass" + reset + " now ✓");
        Line();
        Box(gray, "> ");
        s.Append(gray + "  ? for shortcuts" + new string(' ', 52) + E + "38;5;214m◯ Opus 4.1" + reset + gray + " · auto-accept off" + reset);
        // The cursor in the prompt box.
        s.Append($"{E}26;5H" + E + "?25h");
        return s.ToString();
    }
}
