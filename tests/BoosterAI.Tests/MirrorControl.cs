using BoosterAI;

namespace BoosterAI.Tests;

/// <summary>Reading what the terminal view sends a tab's fake mirror through tabN.term, shared by the terminal view UI tests.</summary>
internal static class MirrorControl
{
    /// <summary>
    /// Reads and deletes tab <paramref name="id"/>'s tabN.term as bs_pty does: for <paramref name="ms"/>, and then on until
    /// <paramref name="expected"/> holds or <see cref="TabMirror.GiveUp"/> has passed since the start (the mirror drops what it could
    /// not write by then). A line queued behind a file not yet taken only follows on the mirror's retry timer, which a loaded runner
    /// can hold back for hundreds of milliseconds (#648, #667, the macOS runner), so a line the test expects is waited for instead of
    /// looked for within a fixed short time. Without <paramref name="expected"/> (a check that nothing is sent) it reads for
    /// <paramref name="ms"/> only.
    /// </summary>
    public static List<string> Drain(TabSession session, string id, int ms, Func<List<string>, bool>? expected = null)
    {
        var lines = new List<string>();
        var path = Path.Combine(session.Directory, TabMirror.ControlFile(id));
        var start = Environment.TickCount64;
        while (true)
        {
            if (ControlFileTaker.Take(path) is { } taken) lines.AddRange(taken);
            var elapsed = Environment.TickCount64 - start;
            if (elapsed >= ms && (expected is null || expected(lines) || elapsed >= TabMirror.GiveUp.TotalMilliseconds)) return lines;
            Thread.Sleep(5);
        }
    }

    /// <summary>Whether the lines hold <c>size release</c>: what a drain after a pane gives up its tab's size waits for.</summary>
    public static bool Released(List<string> lines) => lines.Contains("size release");

    /// <summary>The last size (not <c>size release</c>) among the lines, or null when none was sent.</summary>
    public static (int Cols, int Rows)? LastSize(IEnumerable<string> lines)
    {
        (int, int)? last = null;
        foreach (var line in lines)
        {
            if (!line.StartsWith("size ", StringComparison.Ordinal) || line == "size release") continue;
            var parts = line.Split(' ');
            if (parts.Length == 3 && int.TryParse(parts[1], out var c) && int.TryParse(parts[2], out var r))
                last = (c, r);
        }
        return last;
    }

    /// <summary>
    /// Whether the last size sent to tab <paramref name="id"/>'s CLI is the grid its pane asks for now (#648): what a drain after the
    /// view opens, resizes or zooms waits for. The grid is measured when this is called, on the UI thread.
    /// </summary>
    public static Func<List<string>, bool> SizedToItsPane(MainWindow window, string id)
    {
        var canvas = window.TerminalViewControl.PaneViews.Single(p => p.Model?.Tab?.TrackId == id).TerminalCanvas;
        var grid = canvas.GridSize(canvas.Bounds.Size);
        return lines => LastSize(lines) == grid;
    }
}
