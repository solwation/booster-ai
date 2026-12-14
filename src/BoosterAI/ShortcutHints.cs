namespace BoosterAI;

/// <summary>A keyboard shortcut the start page can mention (#533) and the loc key of its text.</summary>
public sealed record ShortcutHint(string Id, string TextKey)
{
    public string Text => Loc.Get(TextKey);
}

/// <summary>
/// Which keyboard shortcut hint the start page shows (#533): one at a time, in turn, and only shortcuts that work right now on that page.
/// Pure logic; <c>MainWindow.Hints.cs</c> shows it.
/// </summary>
internal sealed class ShortcutHints
{
    internal static readonly ShortcutHint Consoles = new("consoles", "hint.consoles");
    internal static readonly ShortcutHint FullScreen = new("fullscreen", "hint.fullscreen");
    internal static readonly ShortcutHint Zoom = new("zoom", "hint.zoom");

    /// <summary>How long one hint stays, and when the colours sweep over it again meanwhile.</summary>
    internal static readonly TimeSpan ShowTime = TimeSpan.FromSeconds(16), SweepEvery = TimeSpan.FromSeconds(8);

    private DateTime _since, _swept;
    private bool _hadTerminal;

    internal ShortcutHint? Current { get; private set; }

    internal static IReadOnlyList<ShortcutHint> Available(bool hasTerminal) => hasTerminal ? [Consoles, FullScreen, Zoom] : [FullScreen, Zoom];

    /// <summary>One look at <paramref name="now"/>: moves on when the hint has had its time or no longer works. Returns whether to sweep.</summary>
    internal bool Step(bool hasTerminal, DateTime now)
    {
        var available = Available(hasTerminal);
        var opened = hasTerminal && !_hadTerminal;
        _hadTerminal = hasTerminal;
        // The first terminal opened: the hint that says how to see it comes at once.
        var at = Current is null || opened ? -1 : available.ToList().IndexOf(Current);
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
