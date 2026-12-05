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
    private readonly HashSet<string> _watched = new(StringComparer.Ordinal);
    private bool _on;
    private bool _watching;
    private long _watchUntil;

    /// <summary>Whether the button is offered: only Windows has these windows. Screenshots turn it on elsewhere.</summary>
    internal static bool Supported { get; set; } = OperatingSystem.IsWindows();

    /// <summary>The marked window of a session (0: none).</summary>
    internal Func<string, nint> Find { get; set; } = name => OperatingSystem.IsWindows() ? TerminalPlacement.FindOwnedWindow(name) : 0;
    internal Func<nint, bool> Exists { get; set; } = h => OperatingSystem.IsWindows() && TerminalPlacement.IsWindow(h);
    internal Func<nint, bool> IsVisible { get; set; } = h => OperatingSystem.IsWindows() && TerminalPlacement.IsWindowVisible(h);
    internal Action<nint> Hide { get; set; } = h => { if (OperatingSystem.IsWindows()) TerminalPlacement.HideWindow(h); };
    internal Action<nint> Show { get; set; } = h => { if (OperatingSystem.IsWindows()) TerminalPlacement.ShowWindowNoActivate(h); };

    /// <summary>How long <see cref="Watch"/> keeps looking after its latest call (#384): covers the placement watcher's handshake.</summary>
    internal TimeSpan WatchFor { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How often <see cref="Watch"/> looks (#384): a window that appears or is shown again is hidden within this.</summary>
    internal TimeSpan WatchEvery { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>The running <see cref="Watch"/> loop (completed when none); tests wait for it.</summary>
    internal Task WatchTask { get; private set; } = Task.CompletedTask;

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
    /// windows are hidden by <see cref="Watch"/> as soon as the running tabs' sessions are found, and by each status poll's
    /// <see cref="Keep"/> after that.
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

    /// <summary>
    /// Hides the windows of <paramref name="windows"/> at once and keeps hiding them every <see cref="WatchEvery"/> for
    /// <see cref="WatchFor"/> (#384), off the calling thread; no-op while off. For the moments a window appears or comes back
    /// between two status polls: the windows of a restarted BoosterAI as soon as its running tabs are found, a new window from
    /// Start all as soon as its placement watcher marks it, and a hidden window that Windows Terminal brings forward for a
    /// new-tab or move-tab command or that the watcher's placement shows maximized. A later call extends the time and adds names.
    /// The loop ends when hiding is switched off (<see cref="Set"/>, <see cref="ShowAll"/>), so it never hides after them.
    /// </summary>
    internal void Watch(IEnumerable<string> windows)
    {
        lock (_lock)
        {
            if (!_on) return;
            _watched.UnionWith(windows);
            _watchUntil = Environment.TickCount64 + (long)WatchFor.TotalMilliseconds;
            if (_watching) return;
            _watching = true;
            WatchTask = Task.Run(WatchLoop);
        }
    }

    private async Task WatchLoop()
    {
        var ended = false;
        try
        {
            while (true)
            {
                lock (_lock)
                {
                    if (!_on || Environment.TickCount64 >= _watchUntil) { StopWatching(); ended = true; return; }
                    HideAll(_watched);
                }
                await Task.Delay(WatchEvery).ConfigureAwait(false);
            }
        }
        finally { if (!ended) lock (_lock) StopWatching(); }
    }

    private void StopWatching()
    {
        _watching = false;
        _watched.Clear();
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
