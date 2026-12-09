using Avalonia.Input;

namespace BoosterAI;

/// <summary>
/// Where the mouse wheel goes in a terminal pane (#437), as Windows Terminal and xterm do it: to the CLI as mouse reports whenever
/// it turned mouse reporting on (1000, 1002 or 1003), on the main screen too; as arrow keys on the alternate screen without mouse
/// reporting; otherwise to BoosterAI's own scrollback. Shift+wheel always scrolls the scrollback. Claude Code's in-place renderer
/// turns on mouse reporting without the alternate screen and keeps its transcript itself, so the scrollback stays almost empty and
/// the wheel did nothing before.
/// </summary>
public static class TerminalWheel
{
    /// <summary>
    /// The sequences to send for <paramref name="lines"/> wheel steps (positive: up) at screen <paramref name="row"/> and
    /// <paramref name="col"/> (zero-based), or null when the wheel scrolls BoosterAI's scrollback instead.
    /// </summary>
    public static IReadOnlyList<string>? Input(TerminalEmulator t, int lines, int row, int col, bool shift)
    {
        if (lines == 0 || shift) return null;
        var count = Math.Abs(lines);
        if (t.MouseMode != 0)
        {
            var button = lines > 0 ? 64 : 65;
            var report = t.SgrMouse
                ? $"\u001b[<{button};{col + 1};{row + 1}M"
                // X10/normal encoding: each value plus 32 in one character; coordinates past 222 cannot be encoded.
                : "\u001b[M" + (char)(32 + button) + (char)(33 + Math.Clamp(col, 0, 222)) + (char)(33 + Math.Clamp(row, 0, 222));
            return Enumerable.Repeat(report, count).ToList();
        }
        if (!t.AltScreen) return null;
        var key = TerminalInput.Encode(lines > 0 ? Key.Up : Key.Down, KeyModifiers.None, t.AppCursorKeys)!;
        return Enumerable.Repeat(key, count).ToList();
    }
}
