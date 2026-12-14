namespace BoosterAI;

/// <summary>A keyboard shortcut a page can mention (#533) and the loc key of its text.</summary>
public sealed record ShortcutHint(string Id, string TextKey)
{
    public string Text => Loc.Get(TextKey);
}

/// <summary>
/// Which keyboard shortcut hint a page shows (#533, #537): one at a time, in turn, and only shortcuts that work right now on that page.
/// Pure logic; <c>MainWindow.Hints.cs</c> shows it.
/// </summary>
internal sealed class ShortcutHints
{
    internal static readonly ShortcutHint Consoles = new("consoles", "hint.consoles");
    internal static readonly ShortcutHint FullScreen = new("fullscreen", "hint.fullscreen");
    internal static readonly ShortcutHint LeaveFullScreen = new("fullscreen-exit", "hint.fullscreen.exit");
    internal static readonly ShortcutHint Zoom = new("zoom", "hint.zoom");
    internal static readonly ShortcutHint CloseTerminal = new("terminal-close", "hint.terminal.close");
    internal static readonly ShortcutHint NextTab = new("terminal-tab", "hint.terminal.tab");
    internal static readonly ShortcutHint NextPane = new("terminal-pane", "hint.terminal.pane");
    internal static readonly ShortcutHint StepPane = new("terminal-pane-step", "hint.terminal.paneStep");
    internal static readonly ShortcutHint Maximize = new("terminal-maximize", "hint.terminal.maximize");
    internal static readonly ShortcutHint Restore = new("terminal-restore", "hint.terminal.restore");
    internal static readonly ShortcutHint Help = new("terminal-help", "hint.terminal.help");
    internal static readonly ShortcutHint Back = new("back", "hint.back");

    /// <summary>How long one hint stays, and when the colours sweep over it again meanwhile.</summary>
    internal static readonly TimeSpan ShowTime = TimeSpan.FromSeconds(16), SweepEvery = TimeSpan.FromSeconds(8);

    private DateTime _since, _swept;
    private bool _hadFirst;
    private string _page = "";

    internal ShortcutHint? Current { get; private set; }

    internal static IReadOnlyList<ShortcutHint> StartPage(bool hasTerminal, bool fullScreen) =>
        [.. hasTerminal ? new[] { Consoles } : [], fullScreen ? LeaveFullScreen : FullScreen, Zoom];

    internal static IReadOnlyList<ShortcutHint> TerminalPage(bool multi, bool maximized, bool fullScreen) =>
        [CloseTerminal, multi ? NextPane : NextTab, .. multi ? new[] { StepPane, maximized ? Restore : Maximize } : [], Help, fullScreen ? LeaveFullScreen : FullScreen, Zoom];

    internal static IReadOnlyList<ShortcutHint> DetailPage(bool fullScreen) => [Back, fullScreen ? LeaveFullScreen : FullScreen];

    /// <summary>Screenshots and tests: shows <paramref name="hint"/> on <paramref name="page"/> as if its turn had come at <paramref name="now"/>.</summary>
    internal void Force(string page, ShortcutHint hint, DateTime now)
    {
        (_page, Current) = (page, hint);
        _since = _swept = now;
        _hadFirst = true;
    }

    /// <summary>
    /// One look at <paramref name="now"/>: a new <paramref name="page"/> starts with its first hint, and the next one comes when the hint has
    /// had its time or no longer works. Returns whether to sweep.
    /// </summary>
    internal bool Step(string page, IReadOnlyList<ShortcutHint> available, DateTime now)
    {
        // The first terminal opened: the hint that says how to see it comes at once.
        var hasFirst = available.Contains(Consoles);
        var restart = page != _page || hasFirst && !_hadFirst;
        (_page, _hadFirst) = (page, hasFirst);
        var at = Current is null || restart ? -1 : available.ToList().IndexOf(Current);
        if (at < 0 || now - _since >= ShowTime || now < _since)
        {
            Current = available[(at + 1) % available.Count];
            _since = _swept = now;
            return true;
        }
        if (now - _swept < SweepEvery) return false;
        _swept = now;
        return true;
    }
}
