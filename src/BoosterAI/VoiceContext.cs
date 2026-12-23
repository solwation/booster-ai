using System.Text;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>What the voice dialog shows about a recipient tab: its labels, no file contents.</summary>
internal sealed record VoiceContextTab(string Name, string Directory, string Agent, string Model);

/// <summary>
/// A short, trimmed background text about the recipient tab for the voice prompt's AI rewrite (#567): the tab's name,
/// directory and agent/model, its latest status and open questions from the status channel (#247) and the last lines of
/// its terminal mirror (#366). Read-only: nothing is written to the tab. Secrets are masked with the handoff digest's
/// patterns (#375), and the text never passes <see cref="Budget"/> characters; the oldest screen lines go first.
/// </summary>
internal static class VoiceContext
{
    /// <summary>The most characters the context may have; the rewrite request carries it on stdin, never in arguments.</summary>
    public const int Budget = 4000;
    /// <summary>The most screen lines considered before the budget is applied.</summary>
    public const int ScreenLines = 60;
    /// <summary>One field or screen line is cut to this many characters, so one long line cannot use the whole budget.</summary>
    public const int LineLimit = 400;
    /// <summary>Only the last part of the mirror is replayed: enough for the lines kept, and cheap to emulate.</summary>
    public const int MirrorBytes = 256 * 1024;
    public const string Redacted = "[redacted]";
    private const string ScreenTitle = "Last lines on the tab's screen:";

    // The same names and token formats as handoff.py (Handoff.cs).
    private static readonly Regex SecretName = new("KEY|TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex[] Patterns = new[]
    {
        @"sk-[A-Za-z0-9_\-]{16,}", @"gh[pousr]_[A-Za-z0-9]{20,}", @"github_pat_[A-Za-z0-9_]{20,}", @"glpat-[A-Za-z0-9_\-]{16,}",
        @"xox[abposr]-[A-Za-z0-9\-]{10,}", @"AKIA[0-9A-Z]{16}", @"AIza[0-9A-Za-z_\-]{30,}",
        @"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|$)",
    }.Select(p => new Regex(p, RegexOptions.CultureInvariant)).ToArray();

    /// <summary>Values of this process's environment variables named like secrets (at least 8 characters), longest first.</summary>
    internal static IReadOnlyList<string> KnownSecrets()
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string key && e.Value is string value && value.Length >= 8 && SecretName.IsMatch(key)) found.Add(value);
        return found.OrderByDescending(v => v.Length).ToList();
    }

    internal static string Redact(string text, IReadOnlyList<string> known)
    {
        foreach (var secret in known) text = text.Replace(secret, Redacted, StringComparison.Ordinal);
        foreach (var pattern in Patterns) text = pattern.Replace(text, Redacted);
        return text;
    }

    /// <summary>Use the exact same label when resolving a numbered reference in an answer (#717).</summary>
    internal static string CleanLabel(string label, IReadOnlyList<string> secrets) => Cut(Redact(OneLine(label), secrets));

    /// <summary>
    /// Reads the tab's mirror and status channel and composes the context. Null when neither has anything to tell, or
    /// neither can be read; the rewrite then runs as without context.
    /// </summary>
    internal static string? Build(VoiceContextTab tab, TabMirror? mirror, Func<TabChannelState> channel, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        IReadOnlyList<string> screen;
        try { screen = mirror is null ? [] : ScreenTail(mirror, ScreenLines); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { screen = []; }
        cancellation.ThrowIfCancellationRequested();
        TabChannelState state;
        try { state = channel(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { state = TabChannelState.Empty; }
        cancellation.ThrowIfCancellationRequested();
        return Compose(tab, screen, state, KnownSecrets());
    }

    /// <summary>
    /// The context text: labels first, then status and open questions, then the screen lines oldest to newest. Over
    /// <paramref name="budget"/>, screen lines are dropped from the oldest; the labels and channel lines are cut last.
    /// </summary>
    /// <param name="facts">Further lines after the agent (AI monitoring's state line, #666); masked and cut like the rest, and they count as something to tell.</param>
    internal static string? Compose(VoiceContextTab tab, IReadOnlyList<string> screen, TabChannelState channel,
        IReadOnlyList<string> secrets, int budget = Budget, IReadOnlyList<string>? facts = null)
    {
        string Clean(string text) => CleanLabel(text, secrets);
        var head = new List<string>();
        if (tab.Name.Length > 0) head.Add("Tab: " + Clean(tab.Name));
        if (tab.Directory.Length > 0) head.Add("Directory: " + Clean(tab.Directory));
        if (tab.Agent.Length > 0)
            head.Add("Agent: " + Clean(tab.Model.Length > 0 && tab.Model != Catalog.StandardModel ? tab.Agent + " · " + tab.Model : tab.Agent));
        var known = 0;
        foreach (var fact in facts ?? [])
            if (fact.Length > 0) { head.Add(Clean(fact)); known++; }
        if (channel.Status is { } status)
        {
            head.Add("Status (" + status.State.ToString().ToLowerInvariant() + "): " + Clean(status.Text)); known++;
        }
        foreach (var question in channel.Open.OrderBy(q => q.At).TakeLast(2))
        {
            head.Add("Open question: " + Clean(question.Text)
                + (question.Options.Count > 0 ? " [" + Clean(string.Join(" | ", question.Options)) + "]" : "")); known++;
        }
        // Redacted as one block, so a private key spread over several lines is masked to its end.
        var lines = screen.Count == 0 ? [] : Redact(string.Join("\n", screen.Select(l => l.TrimEnd())), secrets).Split('\n').Select(Cut).ToList();
        var text = new StringBuilder(string.Join("\n", head));
        if (text.Length >= budget) return known == 0 && lines.Count == 0 ? null : text.ToString(0, budget);
        var room = budget - text.Length - ScreenTitle.Length - 1;
        var kept = new List<string>();
        for (var i = lines.Count - 1; i >= 0 && room >= lines[i].Length + 1; i--) { kept.Add(lines[i]); room -= lines[i].Length + 1; }
        kept.Reverse();
        while (kept.Count > 0 && kept[0].Length == 0) kept.RemoveAt(0);
        if (known == 0 && kept.Count == 0) return null;
        if (kept.Count > 0) text.Append('\n').Append(ScreenTitle).Append('\n').AppendJoin('\n', kept);
        return text.ToString();
    }

    /// <summary>
    /// The last <paramref name="count"/> lines of the tab's screen: the mirror's last <see cref="MirrorBytes"/> replayed in a
    /// terminal emulator at the mirror's size, so redraws and escape sequences leave only the text a user would see.
    /// Trailing blanks, runs of blank lines and lines drawn only with box characters (input frames) are left out.
    /// </summary>
    internal static IReadOnlyList<string> ScreenTail(TabMirror mirror, int count)
    {
        if (mirror.End() is not { } end) return [];
        var chunk = mirror.Read(new MirrorPosition(end.Stream, Math.Max(0, end.Offset - MirrorBytes)), MirrorBytes);
        if (chunk is null) return [];
        var emulator = new TerminalEmulator(Math.Clamp(chunk.Header.Cols, 20, 500), Math.Clamp(chunk.Header.Rows, 5, 300), scrollback: 1000);
        emulator.Feed(chunk.Data);
        var lines = new List<string>();
        for (var i = -emulator.ScrollbackCount; i < emulator.Rows; i++)
        {
            var row = emulator.Line(i).Text().TrimEnd();
            if (IsRule(row)) continue;
            if (row.Length == 0 && (lines.Count == 0 || lines[^1].Length == 0)) continue;
            lines.Add(row);
        }
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines.Count > count ? lines[^count..] : lines;
    }

    // A line drawn only from box-drawing and block characters carries no words.
    private static bool IsRule(string line)
    {
        var any = false;
        foreach (var c in line)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (c is < '─' or > '▟') return false;
            any = true;
        }
        return any;
    }

    private static string OneLine(string text) => text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
    private static string Cut(string text) => text.Length <= LineLimit ? text : text[..(LineLimit - 1)] + "…";
}
