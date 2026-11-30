using System.Diagnostics;
using System.Globalization;

namespace BoosterAI;

/// <summary>
/// "Show the tab in the terminal" (#213): switches Windows Terminal to the tab a BoosterAI row opened.
/// Every tab of a session opens in the session's named window (<see cref="TabSession.WindowName"/>). Windows Terminal's
/// CLI can only address a tab by index (<c>focus-tab -t</c>), never by title, and the index changes behind BoosterAI's
/// back: a closed and reopened tab is appended and then moved (#254), the user drags tabs and opens their own. So the
/// index is taken on every click from the window as it is (#336): the same read-only UI Automation snapshot of the tab
/// titles and the same title matching (also an agent's own title that ends with the tab's name, #341) and fill-in from the
/// saved order (#338) that <see cref="TerminalOrder"/> uses. Only without a snapshot (no owned window,
/// the read failed) is the saved order (<c>window-order</c>) used, and only for a tab it records. Where the position is
/// not certain (the tab's title is not in the window, or a tab BoosterAI does not own shares it) nothing is focused:
/// a wrong tab is worse than none, and the caller says so instead.
/// Linux terminals have no way to select one tab from outside (windows are only addressable by their active tab's title), so
/// the action is not offered there.
/// </summary>
internal static class TerminalFocus
{
    /// <summary>One process to start.</summary>
    internal sealed record Command(string Exe, IReadOnlyList<string> Args);

    /// <summary>Whether this platform can focus a single tab; the row hides the action otherwise. Screenshots may force it on.</summary>
    internal static bool Supported { get; set; } = OperatingSystem.IsWindows();

    /// <summary>Whether focus commands are built (Windows Terminal); tests turn it on elsewhere to follow a click through.</summary>
    internal static bool Windows { get; set; } = OperatingSystem.IsWindows();

    /// <summary>
    /// What locating a tab needs, gathered on the UI thread: the session window, the tab's id, the session's own live tabs
    /// with the titles each may show (launch name and current name, #281) in BoosterAI's last known order, the saved order
    /// and the live ids.
    /// </summary>
    internal sealed record Request(string Window, string Id, IReadOnlyList<(string Id, string Title)> Own, IReadOnlyList<string?> Saved, IReadOnlyList<string> Live);

    /// <summary>
    /// The result of <see cref="Resolve"/>: the command (null: the position is not certain, nothing must be focused) and,
    /// when a snapshot recognised every live own tab, the window's slots as seen, to keep as the saved order.
    /// </summary>
    internal sealed record Resolution(Command? Command, IReadOnlyList<string?>? Seen);

    /// <summary>
    /// The tab's index in a window whose tab titles are <paramref name="titles"/> (left to right), matched as
    /// <see cref="TerminalOrder.Match"/> does (equal own titles in <paramref name="own"/>'s order; an agent's title ending
    /// with the tab's name after a delimiter, #341). Every title counts, also those of tabs BoosterAI does not own or does not
    /// recognise, so the index is the real one. Null when the tab is not among them, or when more tabs show one of its titles
    /// than own tabs can claim it (a foreign tab with the same title could be the one matched); for a tab found by an
    /// agent's title, every title that is or ends with one of its names counts.
    /// </summary>
    internal static int? Locate(IReadOnlyList<string> titles, string id, IReadOnlyList<(string Id, string Title)> own) =>
        Locate(titles, TerminalOrder.Match(titles, own), id, own);

    /// <summary><see cref="Locate(IReadOnlyList{string}, string, IReadOnlyList{ValueTuple{string, string}})"/> on slots already matched (and possibly filled in).</summary>
    private static int? Locate(IReadOnlyList<string> titles, IReadOnlyList<string?> slots, string id, IReadOnlyList<(string Id, string Title)> own)
    {
        var at = slots.ToList().IndexOf(id);
        if (at < 0) return null;
        var names = own.Where(o => o.Id == id).Select(o => o.Title).ToHashSet(StringComparer.Ordinal);
        var claimants = own.Where(o => names.Contains(o.Title)).Select(o => o.Id).Distinct().Count();
        if (names.Contains(titles[at])) return titles.Count(names.Contains) > claimants ? null : at;
        if (!names.Any(n => TerminalOrder.NamedBy(titles[at], n))) return at; // filled in from the saved order (#338)
        return titles.Count(t => names.Contains(t) || names.Any(n => TerminalOrder.NamedBy(t, n))) > claimants ? null : at;
    }

    /// <summary>
    /// Without a snapshot: the tab's index in the saved order (<see cref="TerminalOrder.Believed"/>, dead own tabs left out),
    /// or null when the saved order has no position for it (a guess by start order could name a neighbour).
    /// </summary>
    internal static int? Saved(IReadOnlyList<string?> saved, IReadOnlyList<string> live, string id) =>
        saved.Contains(id) && TerminalOrder.Believed(saved, live).IndexOf(id) is var at and >= 0 ? at : null;

    /// <summary>
    /// The focus command for <paramref name="request"/>: from a fresh snapshot (<paramref name="read"/>) when there is one,
    /// otherwise from the saved order. Tabs whose titles the snapshot does not recognise are taken from the saved order where
    /// that is certain (<see cref="TerminalOrder.Infer"/>, as arranging does, #338/#341). Takes the snapshot (about half a
    /// second), so it runs off the UI thread.
    /// </summary>
    internal static Resolution Resolve(Request request, Func<string, TerminalOrder.Snapshot?> read, bool windows)
    {
        if (!windows || request.Window.Length == 0) return new(null, null);
        if (read(request.Window) is not { } snapshot)
            return new(Build(request.Window, Saved(request.Saved, request.Live, request.Id), windows), null);
        var seen = TerminalOrder.Match(snapshot.Titles, request.Own);
        var known = TerminalOrder.Infer(seen, TerminalOrder.Believed(request.Saved, request.Live));
        return new(Build(request.Window, Locate(snapshot.Titles, known, request.Id, request.Own), windows),
            request.Live.All(known.Contains) ? known : null);
    }

    /// <summary>
    /// <c>wt.exe -w &lt;window&gt; focus-tab -t &lt;index&gt;</c>; null off Windows or for an unknown position. A window name that
    /// no longer exists would make wt.exe open a new window, which is why the row only offers this while the tab is alive.
    /// </summary>
    internal static Command? Build(string window, int? index, bool windows) =>
        windows && index is >= 0 && window.Length > 0
            ? new Command("wt.exe", ["-w", window, "focus-tab", "-t", index.Value.ToString(CultureInfo.InvariantCulture)])
            : null;

    internal static string Describe(Command command) =>
        command.Exe + " " + string.Join(' ', command.Args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));

    /// <summary>Starts the command; tests replace it so no terminal is touched.</summary>
    internal static Action<Command> Run { get; set; } = RunReal;

    private static void RunReal(Command command)
    {
        var psi = new ProcessStartInfo(command.Exe) { UseShellExecute = false };
        foreach (var arg in command.Args) psi.ArgumentList.Add(arg);
        try { using var process = Process.Start(psi); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { /* no wt.exe: nothing to focus */ }
    }
}
