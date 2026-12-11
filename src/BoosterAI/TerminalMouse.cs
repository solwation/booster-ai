using Avalonia.Input;

namespace BoosterAI;

/// <summary>
/// Mouse reports to the CLI as xterm encodes them (#484, the wheel's since #437): sent only while the CLI turned mouse reporting on
/// (<see cref="TerminalEmulator.MouseMode"/> 1000, 1002 or 1003), in SGR form (<c>ESC [ &lt; b ; x ; y M/m</c>) when it also turned
/// on 1006, otherwise in the X10/normal form (<c>ESC [ M</c> and three characters, each value plus 32).
/// </summary>
public static class TerminalMouse
{
    public const int Left = 0, Middle = 1, Right = 2, NoButton = 3, WheelUp = 64, WheelDown = 65;
    /// <summary>The highest zero-based row or column the X10 form can carry (one character, value plus 33, at most 255).</summary>
    public const int MaxX10Cell = 222;

    /// <summary>The button code's modifier bits: Shift 4, Alt 8, Ctrl 16.</summary>
    public static int ModifierBits(KeyModifiers mods) =>
        (mods.HasFlag(KeyModifiers.Shift) ? 4 : 0) | (mods.HasFlag(KeyModifiers.Alt) ? 8 : 0) | (mods.HasFlag(KeyModifiers.Control) ? 16 : 0);

    /// <summary>
    /// The report for <paramref name="button"/> (<see cref="Left"/>, <see cref="Middle"/>, <see cref="Right"/>, <see cref="NoButton"/>
    /// for motion without a button, or a wheel code) at zero-based screen <paramref name="row"/> and <paramref name="col"/>: a press,
    /// a release, or with <paramref name="motion"/> a move (32 added). Null without mouse reporting, for a negative cell, or in the
    /// X10 form for a cell it cannot encode (past <see cref="MaxX10Cell"/>; the X10 form has no button in a release either).
    /// </summary>
    public static string? Report(TerminalEmulator t, int button, int row, int col, KeyModifiers mods = KeyModifiers.None,
        bool release = false, bool motion = false)
    {
        if (t.MouseMode == 0 || row < 0 || col < 0) return null;
        var code = button | ModifierBits(mods) | (motion ? 32 : 0);
        if (t.SgrMouse) return $"\u001b[<{code};{col + 1};{row + 1}{(release ? 'm' : 'M')}";
        if (row > MaxX10Cell || col > MaxX10Cell) return null;
        if (release) code = (code & ~3) | NoButton;
        return "\u001b[M" + (char)(32 + code) + (char)(33 + col) + (char)(33 + row);
    }

    /// <summary>Whether a move with <paramref name="button"/> held (or none) is reported: 1002 with a button, 1003 always.</summary>
    public static bool ReportsMotion(TerminalEmulator t, bool buttonHeld) => t.MouseMode == 1003 || t.MouseMode == 1002 && buttonHeld;
}
