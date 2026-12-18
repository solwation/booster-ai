using Avalonia.Input;

namespace BoosterAI;

/// <summary>
/// What the embedded terminal view (#367) sends for a key, as xterm does: Enter CR, Backspace DEL, Tab, Shift+Tab CSI Z, Esc, arrows
/// and Home/End as CSI or, in application cursor mode (DECCKM), SS3, the editing and function keys as CSI n ~, with the modifier
/// parameter (1 + Shift 1 + Alt 2 + Ctrl 4) when a modifier is held, Ctrl+letter and Ctrl+@[\]^_ as their control characters, and
/// Alt as an ESC prefix. Everything else is text and comes through the text input event (so AltGr, which Windows reports as
/// Ctrl+Alt, still types @, { and the like on a Swedish keyboard).
/// </summary>
public static class TerminalInput
{
    private const string Esc = "\u001b";

    /// <summary>The bytes for a key press, or null when the key is text (or nothing) and the text input event carries it.</summary>
    public static string? Encode(Key key, KeyModifiers modifiers, bool appCursor = false, bool extendedKeys = false)
    {
        var shift = (modifiers & KeyModifiers.Shift) != 0;
        var alt = (modifiers & KeyModifiers.Alt) != 0;
        var ctrl = (modifiers & KeyModifiers.Control) != 0;
        var m = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);
        string Cursor(char final) => m > 1 ? $"{Esc}[1;{m}{final}" : (appCursor ? Esc + "O" : Esc + "[") + final;
        string Tilde(int n) => m > 1 ? $"{Esc}[{n};{m}~" : $"{Esc}[{n}~";
        string Ss3(char final) => m > 1 ? $"{Esc}[1;{m}{final}" : Esc + "O" + final;
        var prefix = alt ? Esc : "";
        switch (key)
        {
            case Key.Up: return Cursor('A');
            case Key.Down: return Cursor('B');
            case Key.Right: return Cursor('C');
            case Key.Left: return Cursor('D');
            case Key.Home: return Cursor('H');
            case Key.End: return Cursor('F');
            case Key.Insert: return Tilde(2);
            case Key.Delete: return Tilde(3);
            case Key.PageUp: return Tilde(5);
            case Key.PageDown: return Tilde(6);
            case Key.F1: return Ss3('P');
            case Key.F2: return Ss3('Q');
            case Key.F3: return Ss3('R');
            case Key.F4: return Ss3('S');
            case >= Key.F5 and <= Key.F12: return Tilde(new[] { 15, 17, 18, 19, 20, 21, 23, 24 }[key - Key.F5]);
            // Shift+Enter and Alt+Enter: ESC CR, which Claude Code and most line editors take as a new line. Ctrl+Enter: LF, the same as
            // Ctrl+J, unless the CLI asked to tell them apart (#528): Claude Code sends the message at once on Ctrl+Enter.
            case Key.Enter when ctrl && extendedKeys: return $"{Esc}[13;{m}u";
            case Key.Enter: return ctrl ? "\n" : shift || alt ? Esc + "\r" : "\r";
            case Key.Tab: return shift ? Esc + "[Z" : prefix + "\t";
            case Key.Back: return ctrl ? prefix + "\b" : prefix + "\u007f";
            case Key.Escape: return Esc;
        }
        // AltGr (Ctrl+Alt) types characters: leave it to the text input.
        if (ctrl && alt) return null;
        if (ctrl)
        {
            if (key is >= Key.A and <= Key.Z) return ((char)(key - Key.A + 1)).ToString();
            return key switch
            {
                Key.Space or Key.D2 => "\0",
                Key.OemOpenBrackets or Key.D3 => Esc,
                Key.OemPipe or Key.OemBackslash or Key.D4 => "\u001c",
                Key.OemCloseBrackets or Key.D5 => "\u001d",
                Key.D6 => "\u001e",
                Key.OemMinus or Key.Oem2 or Key.D7 => "\u001f",
                Key.D8 => "\u007f",
                _ => null,
            };
        }
        if (alt)
        {
            if (key is >= Key.A and <= Key.Z) return Esc + (char)((shift ? 'A' : 'a') + (key - Key.A));
            if (key is >= Key.D0 and <= Key.D9) return Esc + (char)('0' + (key - Key.D0));
        }
        return null;
    }

    /// <summary>
    /// The tab switch (#380, #387): -1 for the previous step in <see cref="StepTab{T}"/>'s cycle (Ctrl+PageUp, Ctrl+Shift+Tab), +1
    /// for the next (Ctrl+PageDown, Ctrl+Tab), 0 for every other key, which goes to the agent. Not Alt+Left/Right: Claude Code, Codex, Gemini CLI
    /// and bash's readline all move a word with them. Ctrl+PageUp/PageDown is bound in none of them, and Ctrl+Tab and Ctrl+Shift+Tab
    /// are Windows Terminal's and the browsers' tab keys (they would otherwise reach the agent as a plain Tab and Shift+Tab).
    /// </summary>
    public static int TabStep(Key key, KeyModifiers modifiers) => (key, modifiers & ~KeyModifiers.Meta) switch
    {
        (Key.PageUp, KeyModifiers.Control) => -1,
        (Key.PageDown, KeyModifiers.Control) => 1,
        (Key.Tab, KeyModifiers.Control | KeyModifiers.Shift) => -1,
        (Key.Tab, KeyModifiers.Control) => 1,
        _ => 0,
    };

    /// <summary>
    /// The shortcut that changes what the focused pane shows (#543, #644): -1 for Ctrl+Alt+Left or Ctrl+Alt+PageUp, 1 for Ctrl+Alt+Right or
    /// Ctrl+Alt+PageDown, else 0. Not Ctrl+Shift with the arrows: AGY, Aider (prompt_toolkit) and OpenHands (Textual) select a word with them.
    /// Claude Code moves a word with Ctrl+Alt and the arrows (measured in 2.1.346), as it also does with Ctrl alone, which still reaches it.
    /// The arrows stay for where they work, but GNOME (Ubuntu's default) takes Ctrl+Alt+Left/Right to switch workspace, so they never reach
    /// the window there. Ctrl+Alt+PageUp/PageDown is the sibling of <see cref="TabStep"/>'s Ctrl+PageUp/PageDown (the same direction for the
    /// same key) and is bound by neither GNOME, KDE nor Windows by default, nor by any of the agents. <see cref="TabStep"/> matches plain Ctrl
    /// only, so it never takes these.
    /// </summary>
    public static int PaneStep(Key key, KeyModifiers modifiers) => (modifiers & ~KeyModifiers.Meta) != (KeyModifiers.Control | KeyModifiers.Alt) ? 0
        : key switch { Key.Left or Key.PageUp => -1, Key.Right or Key.PageDown => 1, _ => 0 };

    /// <summary>
    /// The cycle the tab shortcut walks (#380, #387): the main page, then the tabs in <paramref name="tabs"/> (the main list's order)
    /// that <paramref name="eligible"/> accepts, and round. Returns the tab <paramref name="step"/> places from
    /// <paramref name="current"/>, or null for the main page; null for <paramref name="current"/> is the main page too, as is a tab
    /// no longer listed. From the main page without an eligible tab it stays there (null), and from a tab the main page is always
    /// one step away, so stepping off a tab never lands on that tab again.
    /// </summary>
    public static T? StepTab<T>(IReadOnlyList<T> tabs, T? current, int step, Func<T, bool> eligible) where T : class
    {
        if (step == 0) return current;
        // Positions 0..n: 0 is the main page, k is tabs[k - 1].
        var n = tabs.Count + 1;
        var at = current is null ? 0 : tabs.ToList().IndexOf(current) + 1;
        var dir = Math.Sign(step);
        for (var i = 1; i < n; i++)
        {
            var pos = (((at + dir * i) % n) + n) % n;
            if (pos == 0) return null;
            if (eligible(tabs[pos - 1])) return tabs[pos - 1];
        }
        return null;
    }

    /// <summary>Text from the text input event, or null for text that holds control characters (sent as keys instead).</summary>
    public static string? Text(string? text) =>
        string.IsNullOrEmpty(text) || text.Any(c => c < ' ' || c == '\u007f') ? null : text;
}
