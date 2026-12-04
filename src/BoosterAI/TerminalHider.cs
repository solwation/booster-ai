namespace BoosterAI;

/// <summary>
/// "Hide WSL" (#368): hides every Windows Terminal window BoosterAI owns (<see cref="TerminalPlacement"/>) with SW_HIDE,
/// so the tabs and their processes keep running while the work happens inside BoosterAI. Windows are found by their
/// session name, like <see cref="TerminalWindows"/>; the window handling is replaced by delegates in tests.
/// Showing never activates a window (SW_SHOWNOACTIVATE), so no focus is stolen, and a window keeps its place while hidden.
/// </summary>
internal sealed class TerminalHider
{
    private readonly object _lock = new();
    private readonly HashSet<nint> _hidden = [];
    private bool _on;

    /// <summary>Whether the button is offered: only Windows has these windows. Screenshots turn it on elsewhere.</summary>
    internal static bool Supported { get; set; } = OperatingSystem.IsWindows();

    /// <summary>The marked window of a session (0: none).</summary>
    internal Func<string, nint> Find { get; set; } = name => OperatingSystem.IsWindows() ? TerminalPlacement.FindOwnedWindow(name) : 0;
    internal Func<nint, bool> Exists { get; set; } = h => OperatingSystem.IsWindows() && TerminalPlacement.IsWindow(h);
    internal Func<nint, bool> IsVisible { get; set; } = h => OperatingSystem.IsWindows() && TerminalPlacement.IsWindowVisible(h);
    internal Action<nint> Hide { get; set; } = h => { if (OperatingSystem.IsWindows()) TerminalPlacement.HideWindow(h); };
    internal Action<nint> Show { get; set; } = h => { if (OperatingSystem.IsWindows()) TerminalPlacement.ShowWindowNoActivate(h); };

    /// <summary>Whether windows are being kept hidden.</summary>
    internal bool On { get { lock (_lock) return _on; } }

    /// <summary>
    /// Turns hiding on or off for the windows of <paramref name="windows"/> (session names). Off shows the remembered
    /// windows and any other owned window that is invisible (left so by an instance that crashed).
    /// </summary>
    internal void Set(bool on, IEnumerable<string> windows)
    {
        lock (_lock)
        {
            _on = on;
            if (on) HideAll(windows);
            else ShowAllWindows(windows);
        }
    }

    /// <summary>
    /// Resumes hiding at start-up when the saved setting is on (the previous run showed every window as it exited): the
    /// next status poll's <see cref="Keep"/> hides the windows, once the tabs' sessions are known.
    /// </summary>
    internal void Resume()
    {
        lock (_lock) _on = true;
    }

    /// <summary>
    /// Hides windows that appeared since (a launch opens a new one, or brings a hidden one back); no-op while off. An owned
    /// window that is already invisible is remembered too, so <see cref="ShowAll"/> brings it back on exit.
    /// </summary>
    internal void Keep(IEnumerable<string> windows)
    {
        lock (_lock) if (_on) HideAll(windows);
    }

    /// <summary>Shows every window hidden so far and stops hiding; on exit, so no tab stays invisible.</summary>
    internal void ShowAll()
    {
        lock (_lock) { _on = false; ShowAllWindows([]); }
    }

    private void HideAll(IEnumerable<string> windows)
    {
        foreach (var name in windows.Distinct(StringComparer.Ordinal))
        {
            var hwnd = Find(name);
            if (hwnd == 0) continue;
            if (IsVisible(hwnd)) Hide(hwnd);
            _hidden.Add(hwnd); // also an owned window already invisible (left so by a killed instance, #372): shown on exit
        }
    }

    private void ShowAllWindows(IEnumerable<string> windows)
    {
        var shown = new HashSet<nint>();
        foreach (var hwnd in _hidden)
            if (Exists(hwnd) && shown.Add(hwnd)) Show(hwnd);
        foreach (var name in windows.Distinct(StringComparer.Ordinal))
            if (Find(name) is var hwnd and not 0 && !IsVisible(hwnd) && shown.Add(hwnd)) Show(hwnd);
        _hidden.Clear();
    }
}
