using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoosterAI;

[JsonSerializable(typeof(IReadOnlyList<string>))]
internal partial class TerminalOrderJson : JsonSerializerContext;

/// <summary>
/// Keeps BoosterAI's tabs in its session's Windows Terminal window in the order of their rows (#254). Windows Terminal
/// appends every <c>new-tab</c> at the end and its command line can neither open a tab at a position nor move one.
/// What it can do (since 1.11): <c>focus-tab -t i ; move-pane -t &lt;beyond the last tab&gt;</c> moves the single pane of
/// tab i into a new tab at the end, keeping its process, title and colour. A sequence of such "move to the end" steps
/// produces any order, so a new tab, or a reordered row, is put in place by moving the tabs that belong after it to
/// the end, in row order.
/// <para>
/// BoosterAI knows the window's tabs from a UI Automation snapshot of the window it owns (<see cref="TerminalPlacement"/>):
/// the tab titles left to right, so tabs the user dragged or opened by hand are seen. Without one (no owned window,
/// the snapshot failed) it uses the order it last arranged, kept per session in <c>window-order</c>, in which a tab
/// the user opened or dragged by hand is not known. Tabs that are not BoosterAI's are never moved: BoosterAI's own
/// tabs keep their order among them, and a tab moved to the end lands after them.
/// </para>
/// Every <c>wt -w</c> command brings the window forward, so a reorder briefly shows the terminal and BoosterAI then
/// takes the focus back. Linux terminals cannot address a tab from outside; there nothing is arranged.
/// </summary>
internal static class TerminalOrder
{
    /// <summary>A move-pane target past any real tab: the pane then becomes a new tab at the end.</summary>
    internal const int BeyondLast = 9999;
    /// <summary>A tab BoosterAI does not own, in the saved order (window-order).</summary>
    internal const string ForeignMark = "-";

    /// <summary>Whether this platform can arrange tabs; tests turn it on.</summary>
    internal static bool Supported { get; set; } = OperatingSystem.IsWindows();

    /// <summary>
    /// The steps that put <paramref name="desired"/> (own tab ids in row order) in that order in <paramref name="window"/>
    /// (its slots left to right, null for a tab BoosterAI does not own). <see cref="Plan.Moves"/> are the indices of the
    /// tabs to move to the end, each counted in the window as it is at that step; <see cref="Plan.Order"/> holds, for each
    /// resulting slot, the index it had in <paramref name="window"/>. The longest start of <paramref name="desired"/> that
    /// is already in order stays where it is; ids not in the window are ignored.
    /// </summary>
    internal static Plan Arrange(IReadOnlyList<string?> window, IReadOnlyList<string> desired)
    {
        var wanted = desired.Distinct().Where(id => window.Contains(id)).ToList();
        var kept = 0;
        foreach (var slot in window)
            if (kept < wanted.Count && slot == wanted[kept]) kept++;
        var order = Enumerable.Range(0, window.Count).ToList();
        var moves = new List<int>();
        for (var i = kept; i < wanted.Count; i++)
        {
            var at = order.FindIndex(o => window[o] == wanted[i]);
            moves.Add(at);
            var original = order[at];
            order.RemoveAt(at);
            order.Add(original);
        }
        return new(moves, order, order.Select(o => window[o]).ToList());
    }

    /// <summary>The result of <see cref="Arrange"/>; <see cref="Slots"/> is the window after the moves.</summary>
    internal sealed record Plan(IReadOnlyList<int> Moves, List<int> Order, List<string?> Slots)
    {
        /// <summary>Where the tab that was at <paramref name="before"/> ends up.</summary>
        public int? After(int? before) => before is { } b && Order.IndexOf(b) is var at and >= 0 ? at : null;
    }

    /// <summary>
    /// <c>wt.exe -w &lt;window&gt; focus-tab -t i ; move-pane -t 9999 ; ... ; focus-tab -t &lt;focus&gt;</c>; null when nothing
    /// has to move. <paramref name="focus"/> is the tab to show afterwards (each move leaves the moved tab focused).
    /// </summary>
    internal static TerminalFocus.Command? Build(string window, Plan plan, int? focus)
    {
        if (plan.Moves.Count == 0 || window.Length == 0) return null;
        var args = new List<string> { "-w", window };
        foreach (var at in plan.Moves)
        {
            if (args.Count > 2) args.Add(";");
            args.AddRange(["focus-tab", "-t", Num(at), ";", "move-pane", "-t", Num(BeyondLast)]);
        }
        if (focus is >= 0) args.AddRange([";", "focus-tab", "-t", Num(focus.Value)]);
        return new TerminalFocus.Command("wt.exe", args);
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The window as BoosterAI believes it to be: the saved slots (own ids and foreign marks) without own tabs that are no
    /// longer live, then live ids it has no position for, by start order (tab1, tab2, ...), as they were appended.
    /// </summary>
    internal static List<string?> Believed(IReadOnlyList<string?> saved, IEnumerable<string> live)
    {
        var alive = live.ToList();
        var slots = saved.Where(s => s is null || alive.Contains(s)).ToList();
        foreach (var id in alive.Where(id => !slots.Contains(id)).Distinct().OrderBy(TrackNumber).ThenBy(id => id, StringComparer.Ordinal))
            slots.Add(id);
        return slots;
    }

    internal static int TrackNumber(string id) =>
        int.TryParse(id.Length > 3 ? id[3..] : "", NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;

    /// <summary>
    /// The window's slots from its tab <paramref name="titles"/> (left to right): each title takes the first own tab with that
    /// title that is not taken yet, in <paramref name="own"/>'s (believed) order; other titles are foreign (null). An id may
    /// be listed with several titles (a renamed tab shows its launch name until the status poll retitles it, #281); it
    /// takes one slot. Exact titles are matched first; a title an agent set that ends with an own tab's name after a
    /// delimiter (<see cref="NamedBy"/>, #341) then takes a tab that is still free, but only where it is unambiguous: when more
    /// such titles end with one name than free own tabs have it, none of them is matched (the saved order may still fill
    /// them in, <see cref="Infer"/>).
    /// </summary>
    internal static List<string?> Match(IReadOnlyList<string> titles, IReadOnlyList<(string Id, string Title)> own)
    {
        var free = own.ToList();
        var slots = new List<string?>();
        foreach (var title in titles)
        {
            var at = free.FindIndex(o => o.Title == title);
            if (at < 0) { slots.Add(null); continue; }
            var id = free[at].Id;
            slots.Add(id);
            free.RemoveAll(o => o.Id == id);
        }
        // The name each still unmatched title ends with: the longest free own title it ends with after a delimiter.
        var names = titles.Select((title, i) => slots[i] is null
            ? free.Select(o => o.Title).Where(name => NamedBy(title, name)).OrderByDescending(name => name.Length).FirstOrDefault()
            : null).ToList();
        var unambiguous = names.OfType<string>().Distinct()
            .Where(name => names.Count(n => n == name) <= free.Where(o => o.Title == name).Select(o => o.Id).Distinct().Count())
            .ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < titles.Count; i++)
        {
            if (names[i] is not { } name || !unambiguous.Contains(name) || free.FindIndex(o => o.Title == name) is var at && at < 0) continue;
            var id = free[at].Id;
            slots[i] = id;
            free.RemoveAll(o => o.Id == id);
        }
        return slots;
    }

    /// <summary>
    /// Whether <paramref name="title"/> is the title an agent set for a tab named <paramref name="name"/> (#341): it ends with
    /// the name, and what comes before is either a delimiter (a space, one of <c>| · • - – —</c> and a space, or <c>: </c>, as in Codex's
    /// <c>⠙ /orkester | lunden-3d-apartment</c>: spinner, thread title and project) or only status symbols and spaces (a
    /// spinner alone, <c>⠙ name</c>). So <c>booster-ai</c> never matches <c>booster-ai-docs</c> or <c>my booster-ai</c>.
    /// An exact title is not "named by" (<see cref="Match"/> takes those first).
    /// </summary>
    internal static bool NamedBy(string title, string name)
    {
        var trimmed = title.TrimEnd();
        if (name.Length == 0 || trimmed.Length <= name.Length || !trimmed.EndsWith(name, StringComparison.Ordinal)) return false;
        var before = trimmed[..^name.Length];
        if (!char.IsWhiteSpace(before[^1])) return false;
        var head = before.TrimEnd();
        if (head.Length == 0) return false;
        if (head.Length >= 2 && Delimiters.Contains(head[^1]) && (char.IsWhiteSpace(head[^2]) || head[^1] == ':')) return true;
        return head.All(c => !char.IsLetterOrDigit(c) && c is not ('/' or '\\' or '~' or '.'));
    }

    /// <summary>The characters that separate an agent's title items from the project name, between spaces.</summary>
    private const string Delimiters = "|·•-–—:";

    /// <summary>The title Windows Terminal shows for a tab BoosterAI opened (see Launcher.WindowsTerminalArgs).</summary>
    internal static string Title(string name) => name.Replace('"', '”');

    /// <summary>The saved order, one slot per line (<see cref="ForeignMark"/> for a tab BoosterAI does not own).</summary>
    internal static string Format(IEnumerable<string?> slots) => string.Concat(slots.Select(s => (s ?? ForeignMark) + "\n"));

    internal static List<string?> Parse(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l == ForeignMark ? null : l).ToList();

    /// <summary>A window's tabs as UI Automation sees them: titles left to right and the selected one (or null).</summary>
    internal sealed record Snapshot(IReadOnlyList<string> Titles, int? Selected);

    /// <summary>
    /// PowerShell that prints one line per tab item of window <paramref name="hwnd"/>: "1" or "0" (selected), a space and
    /// the title as base64 UTF-8 (console encodings cannot mangle it). It only reads; nothing is shown or focused.
    /// </summary>
    internal static string SnapshotScript(long hwnd) => """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        Add-Type -AssemblyName UIAutomationClient
        Add-Type -AssemblyName UIAutomationTypes
        $w = [Windows.Automation.AutomationElement]::FromHandle([IntPtr]
        """ + hwnd.ToString(CultureInfo.InvariantCulture) + """
        )
        $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::TabItem)
        foreach ($t in $w.FindAll([Windows.Automation.TreeScope]::Descendants, $c)) {
          $s = '0'
          $p = $null
          if ($t.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p) -and $p.Current.IsSelected) { $s = '1' }
          [Console]::Out.WriteLine($s + ' ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($t.Current.Name)))
        }
        """;

    /// <summary>Parses <see cref="SnapshotScript"/>'s output; null when it is not that output.</summary>
    internal static Snapshot? ParseSnapshot(string output)
    {
        var titles = new List<string>();
        int? selected = null;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.Length < 2 || line[1] != ' ' || line[0] is not ('0' or '1')) return null;
            try { titles.Add(Encoding.UTF8.GetString(Convert.FromBase64String(line[2..]))); }
            catch (FormatException) { return null; }
            if (line[0] == '1') selected ??= titles.Count - 1;
        }
        return new(titles, selected);
    }

    /// <summary>Takes the snapshot of the session window; tests replace it so no terminal or PowerShell is touched.</summary>
    internal static Func<string, Snapshot?> Read { get; set; } = ReadReal;

    private static Snapshot? ReadReal(string window)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var hwnd = TerminalPlacement.FindOwnedWindow(window);
        if (hwnd == 0) return null;
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(SnapshotScript(hwnd))) })
            psi.ArgumentList.Add(arg);
        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10000)) return null;
            return process.ExitCode == 0 ? ParseSnapshot(output.Result) : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
        finally
        {
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            process?.Dispose();
        }
    }

    /// <summary>
    /// False when Windows Terminal opens new tabs next to the focused one (<c>"newTabPosition": "afterCurrentTab"</c>):
    /// then neither <c>new-tab</c> nor a pane moved to a new tab lands at the end, and BoosterAI leaves the order alone.
    /// </summary>
    internal static bool NewTabsAppend(IEnumerable<string> settingsJson)
    {
        foreach (var json in settingsJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("newTabPosition", out var p)
                    && p.ValueKind == JsonValueKind.String && p.GetString() == "afterCurrentTab")
                    return false;
            }
            catch (JsonException) { }
        }
        return true;
    }

    /// <summary>Windows Terminal's settings files (store, preview, canary and unpackaged), those that exist.</summary>
    internal static IEnumerable<string> SettingsFiles()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var package in new[] { "Microsoft.WindowsTerminal_8wekyb3d8bbwe", "Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe", "Microsoft.WindowsTerminalCanary_8wekyb3d8bbwe" })
            yield return Path.Combine(local, "Packages", package, "LocalState", "settings.json");
        yield return Path.Combine(local, "Microsoft", "Windows Terminal", "settings.json");
    }

    /// <summary>Whether the user's Windows Terminal appends new tabs; tests replace it.</summary>
    internal static Func<bool> Appends { get; set; } = () => NewTabsAppend(SettingsFiles().Select(f =>
    {
        try { return File.Exists(f) ? File.ReadAllText(f) : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }));

    /// <summary>What one arrange did: the window afterwards (null: unknown, keep the saved order) and whether wt.exe ran.</summary>
    internal sealed record Outcome(IReadOnlyList<string?>? Slots, bool Ran);

    /// <summary>
    /// The snapshot's slots with the tabs it could not name filled in from <paramref name="believed"/> (#338): a CLI may
    /// set its own tab title (Codex does, also in a tab just reopened), and such a tab looks foreign until the status poll
    /// restores the name. When the window has as many tabs as BoosterAI believes and every tab the snapshot did recognise
    /// sits where it is believed to be, the window has not changed shape, so an unrecognised slot is the tab believed
    /// there (or the user's own tab when that is what is believed). Otherwise nothing is filled in.
    /// </summary>
    internal static List<string?> Infer(IReadOnlyList<string?> seen, IReadOnlyList<string?> believed)
    {
        var known = seen.ToList();
        if (seen.Count != believed.Count || !seen.Any(s => s is not null)) return known;
        for (var i = 0; i < seen.Count; i++)
            if (seen[i] is { } id && believed[i] != id) return known;
        for (var i = 0; i < known.Count; i++)
            if (known[i] is null && believed[i] is { } b && !seen.Contains(b)) known[i] = b;
        return known;
    }

    /// <summary>
    /// The own tabs that make <paramref name="window"/>'s plan unsafe: a tab in <paramref name="desired"/> that is not in the
    /// window as known (its title was not recognised) stays where it is, so every tab moved to the end, and every tab just
    /// appended (<paramref name="fresh"/>), must belong after it. Otherwise the plan would put a tab before one it belongs
    /// after, and nothing is moved.
    /// </summary>
    internal static List<string> Unplaced(IReadOnlyList<string?> window, IReadOnlyList<string> desired, IReadOnlyCollection<string> fresh)
    {
        var plan = Arrange(window, desired);
        var after = plan.Moves.Count == 0 ? fresh.ToList()
            : plan.Slots.Skip(plan.Slots.Count - plan.Moves.Count).OfType<string>().Concat(fresh).ToList();
        var rank = desired.Distinct().Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        int Rank(string id) => rank.GetValueOrDefault(id, -1);
        return desired.Distinct().Where(id => !window.Contains(id) && after.Any(a => Rank(a) < Rank(id))).ToList();
    }

    /// <summary>
    /// Arranges one session window: reads it (<see cref="Read"/>) or, without a snapshot, takes <paramref name="believed"/>,
    /// plans the moves for <paramref name="desired"/> and runs them. Tabs whose titles the snapshot does not recognise are
    /// taken from <paramref name="believed"/> where that is certain (<see cref="Infer"/>). <paramref name="mustSee"/> are tabs
    /// just launched: the snapshot is retried until they show, and nothing moves if they never do; the same holds while an
    /// unrecognised own tab would end up on the wrong side of a moved one (<see cref="Unplaced"/>). Afterwards the tab
    /// <paramref name="focusId"/> is shown, otherwise the tab that was selected before. <paramref name="log"/> gets one line
    /// per snapshot and one for the decision. Runs off the UI thread.
    /// </summary>
    internal static Outcome ArrangeWindow(string window, IReadOnlyList<string?> believed, IReadOnlyList<string> desired,
        IReadOnlyDictionary<string, IReadOnlyList<string>> titles, IReadOnlyCollection<string> mustSee, string? focusId, Action<TimeSpan> sleep,
        Action<string>? log = null)
    {
        log ??= _ => { };
        var head = $"arrange window={window} desired={Ids(desired)} fresh={Ids(mustSee)}";
        if (!Appends()) { log(head + " skipped: newTabPosition is afterCurrentTab"); return new(null, false); }
        IReadOnlyList<string?> slots = believed;
        int? selected = null;
        var own = believed.OfType<string>().Concat(desired).Distinct().Where(titles.ContainsKey)
            .SelectMany(id => titles[id].Select(title => (id, title))).ToList();
        for (var attempt = 1; ; attempt++)
        {
            if (Read(window) is not { } snapshot) { log(head + $" no snapshot, believed={Ids(believed)}"); break; }
            var seen = Match(snapshot.Titles, own);
            var known = Infer(seen, believed);
            var missing = mustSee.Where(id => !known.Contains(id)).ToList();
            var unplaced = missing.Count == 0 ? Unplaced(known, desired, mustSee) : [];
            log(head + $" snapshot={attempt} titles={JsonSerializer.Serialize(snapshot.Titles, LogJson.IReadOnlyListString)} seen={Ids(seen)} believed={Ids(believed)} known={Ids(known)}"
                + (missing.Count > 0 ? $" missing={Ids(missing)}" : "") + (unplaced.Count > 0 ? $" unplaced={Ids(unplaced)}" : ""));
            if (missing.Count == 0 && unplaced.Count == 0) { slots = known; selected = snapshot.Selected; break; }
            if (attempt == 4)
            {
                log(head + " skipped: " + (missing.Count > 0 ? "a new tab was not found" : "an unrecognised tab would be passed") + ", nothing moved");
                return new(null, false);
            }
            sleep(TimeSpan.FromMilliseconds(1500));
        }
        var plan = Arrange(slots, desired);
        var focus = focusId is not null && plan.Slots.IndexOf(focusId) is var at and >= 0 ? at : plan.After(selected);
        var command = Build(window, plan, focus);
        log(head + (command is null ? " in order, nothing moved" : " sent: " + TerminalFocus.Describe(command)) + $" result={Ids(plan.Slots)}");
        if (command is not null) Run(command);
        return new(plan.Slots, command is not null);
    }

    /// <summary>Ids for the log: comma-separated, <see cref="ForeignMark"/> for a tab BoosterAI does not own or recognise.</summary>
    private static string Ids(IEnumerable<string?> ids) => string.Join(',', ids.Select(i => i ?? ForeignMark));

    /// <summary>Titles in the log as written, not \u-escaped.</summary>
    private static readonly TerminalOrderJson LogJson = new(new JsonSerializerOptions
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    /// <summary>The session folder's record of arrange decisions (#338), one line each.</summary>
    internal const string LogFile = "terminal-order.log";

    /// <summary>Appends a timestamped line to <see cref="LogFile"/> in <paramref name="directory"/>; a long log starts over (the previous kept as .1).</summary>
    internal static void Log(string directory, string line)
    {
        var path = Path.Combine(directory, LogFile);
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: > 256 * 1024 }) File.Move(path, path + ".1", overwrite: true);
            File.AppendAllText(path, DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + " " + line + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* diagnostics only */ }
    }

    /// <summary>Runs the command and waits briefly for wt.exe to hand it over; tests replace it so no terminal is touched.</summary>
    internal static Action<TerminalFocus.Command> Run { get; set; } = RunReal;

    private static void RunReal(TerminalFocus.Command command)
    {
        var psi = new ProcessStartInfo(command.Exe) { UseShellExecute = false };
        foreach (var arg in command.Args) psi.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(psi);
            process?.WaitForExit(5000);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { /* no wt.exe */ }
    }
}
