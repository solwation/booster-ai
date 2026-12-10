using System.Globalization;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>A tab whose context Close all saved (#378): its name, the agent that ran, when and the digest as the tab's shell sees it.</summary>
public sealed record ResumeCandidate(string TabId, string Name, string Label, DateTime SavedAt, string File)
{
    internal string? LocalFile { get; init; }
    internal bool Maintenance { get; init; }

    /// <summary>"Atlas: claude · claude-opus-5-5, 4 dec 18:02" for the Start all question.</summary>
    public string Line => Loc.Format("resume.line", Name.Trim(), Label, SavedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
}

/// <summary>
/// The context Close all keeps for the next start (#378). The save turn of each AI tab ends with the handover digest of #375
/// (<see cref="Handoff"/>), written not to the session directory, which the next BoosterAI run does not reuse, but to a folder next
/// to it that outlives the run: resume/&lt;tab id&gt;.handoff.md, with resume/&lt;tab id&gt;.meta naming the agent and directory it
/// belongs to. Start all then offers it (setting Ask), uses it (Always) or neither (Never, which also saves none). A digest is used
/// once: starting the tab consumes the offer, while a copy stays with the new session if the tab uses it.
/// </summary>
public static class ResumeContext
{
    /// <summary>An older digest is no longer offered (and is removed when its tab starts).</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);

    /// <summary>Next to the sessions folder; the test assembly points it at a temporary folder, away from the real one.</summary>
    public static string Root
    {
        get => _root ?? Path.Combine(Path.GetDirectoryName(TabSession.DefaultRoot)!, "resume");
        internal set => _root = value;
    }

    private static string? _root;

    private static readonly Regex SafeId = new("^[A-Za-z0-9_-]{1,64}$");

    public static string FileName(string tabId) => tabId + ".handoff.md";
    public static string MetaName(string tabId) => tabId + ".meta";

    /// <summary>Whether Close all saves and Start all offers a digest for the tab: an interactive AI tab whose save turn runs.</summary>
    public static bool Applies(TabConfig? tab) =>
        tab is { Script: null } && tab.Llm != Catalog.ShellOnly && Launcher.CanSaveAndClose(tab) && !StartCommands.RunsOnce(tab)
        && SafeId.IsMatch(tab.Id);

    /// <summary>The digest step for <paramref name="tab"/>'s save turn and the local path of the file it writes.</summary>
    public sealed record Plan(string Step, string LocalFile);

    /// <summary>
    /// Before Close all queues the save turn of <paramref name="tab"/> (as launched, tracked by <paramref name="track"/>): writes the
    /// digest script to the session directory, removes an older digest of the tab and records what the new one belongs to. Null when
    /// the tab does not apply or the files cannot be written; the save turn then runs as before.
    /// </summary>
    public static Plan? Prepare(TabSession session, TabTrack track, TabConfig tab, long? sinceMs, string? root = null, bool maintenance = false)
    {
        if (!Applies(tab) && !(maintenance && Handoff.Applies(tab, tab) && SafeId.IsMatch(tab.Id))) return null;
        root ??= Root;
        var local = Path.Combine(root, FileName(tab.Id));
        var shell = OperatingSystem.IsWindows() ? PathMapping.ToWslPath(local) : local;
        if (shell.IndexOfAny([';', '\n', '\r', '"']) >= 0) return null;
        try
        {
            Directory.CreateDirectory(root);
            Handoff.WriteScript(session);
            File.Delete(local);
            File.WriteAllText(Path.Combine(root, MetaName(tab.Id)), Handoff.Label(tab) + "\n" + DirectoryKey(tab) + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return new Plan(Handoff.Step(track, Launcher.InWsl(tab), shell, sinceMs, to: null, maintenance: maintenance), local);
    }

    /// <summary>Whether the save turn left a digest (Close all's "Closed · context saved").</summary>
    public static bool Saved(Plan? plan)
    {
        try { return plan is not null && new FileInfo(plan.LocalFile) is { Exists: true, Length: > 0 }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The digest Close all saved for <paramref name="tab"/>, or null: none, older than <see cref="MaxAge"/>, or saved for another
    /// directory (the project moved since). The agent may differ: the new one reads what the previous one did.
    /// </summary>
    public static ResumeCandidate? Find(TabConfig tab, string name, DateTime nowUtc, string? root = null)
    {
        if (!Applies(tab)) return null;
        root ??= Root;
        var local = Path.Combine(root, FileName(tab.Id));
        try
        {
            var info = new FileInfo(local);
            if (!info.Exists || info.Length == 0 || nowUtc - info.LastWriteTimeUtc > MaxAge) return null;
            var meta = File.ReadAllText(Path.Combine(root, MetaName(tab.Id))).Split('\n');
            if (meta.Length < 2 || meta[1] != DirectoryKey(tab)) return null;
            var shell = OperatingSystem.IsWindows() ? PathMapping.ToWslPath(local) : local;
            return new ResumeCandidate(tab.Id, name, meta[0], info.LastWriteTimeUtc, shell);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Copies the digest into the receiving tab's session before its CLI starts.</summary>
    internal static ResumeCandidate? CopyToSession(ResumeCandidate candidate, TabSession session, TabTrack track)
    {
        var name = $"{track.Id}.{Guid.NewGuid():N}.resume.md";
        var shell = track.Dir + "/" + name;
        if (shell.IndexOfAny([';', '\n', '\r', '"']) >= 0) return null;
        var local = Path.Combine(session.Directory, name);
        var created = false;
        try
        {
            using var source = File.OpenRead(candidate.LocalFile ?? Path.Combine(Root, FileName(candidate.TabId)));
            if (source.Length == 0) return null;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var copy = new FileStream(local, options);
            created = true;
            source.CopyTo(copy);
            return candidate with { File = shell };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (created) DeleteFile(local);
            return null;
        }
    }

    /// <summary>Removes the tab's digest once it was offered for a start (used or declined), so it is never offered twice.</summary>
    public static void Discard(string tabId, string? root = null)
    {
        if (!SafeId.IsMatch(tabId)) return;
        root ??= Root;
        foreach (var file in new[] { FileName(tabId), MetaName(tabId) })
            DeleteFile(Path.Combine(root, file));
    }

    private static void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The first prompt of a tab that starts with its saved context, in English like the other prompts. No ';' or '"'.</summary>
    public static string Prompt(ResumeCandidate c) => c.Maintenance
        ? $"BoosterAI is reopening this tab after WSL maintenance. Read {c.File} for the available previous status and repository context. "
            + "The previous process was interrupted without an agent save turn. Check the files and repository before continuing. Unsaved process state is not restored."
        : $"BoosterAI closed this tab with Close all ({c.Label}, {c.SavedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}) and now starts it again. "
        + $"Read {c.File} for what the agent was doing (its recent prompts and replies, its last status and the repository state), "
        + "check the repository state and continue where it left off.";

    private static string DirectoryKey(TabConfig tab) => PathMapping.ToWslPath(tab.Directory).Trim().TrimEnd('/') is { Length: > 0 } d ? d : "~";
}
