namespace BoosterAI;

/// <summary>A removal that was refused because it would reach outside the model's own folder (#719).</summary>
internal sealed class LocalModelRemovalException(string message) : IOException(message);

/// <summary>
/// Removes one locally downloaded model or embedded voice (#719): its prepared markers, then its own folder under
/// <c>models/&lt;owner&gt;/&lt;name&gt;</c>. The shared runtime (node_modules, scripts, dependency markers), the other catalog
/// entries' folders and everything outside the models folder are kept. A folder shared with another catalog entry is narrowed to
/// this entry's revision, and a revision shared with another entry is never deleted. No symbolic link or junction is followed.
/// </summary>
internal static class LocalModelRemoval
{
    private static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The models folder every removal stays inside.</summary>
    internal static string ModelsRoot(string root) => Path.GetFullPath(Path.Combine(root, "models"));

    /// <summary>
    /// The folder a removal deletes, or null when nothing of this entry's own may be deleted (another entry uses the same revision).
    /// Throws <see cref="LocalModelRemovalException"/> for a repository or revision that is not plain folder names, or that would
    /// resolve outside the models folder.
    /// </summary>
    internal static string? TargetDirectory(string root, string repo, string revision, IEnumerable<(string Repo, string Revision)> others)
    {
        var parts = repo.Split('/');
        if (parts.Length != 2) throw Refused(repo);
        foreach (var part in parts) CheckName(part);
        CheckName(revision);
        var shared = others.Where(o => string.Equals(o.Repo, repo, PathComparison)).ToList();
        if (shared.Any(o => string.Equals(o.Revision, revision, PathComparison))) return null;
        var models = ModelsRoot(root);
        var target = Path.GetFullPath(shared.Count == 0
            ? Path.Combine(models, parts[0], parts[1])
            : Path.Combine(models, parts[0], parts[1], revision));
        if (!IsInside(models, target)) throw Refused(repo);
        return target;
    }

    /// <summary>True when <paramref name="path"/> is strictly below <paramref name="folder"/> (both full paths).</summary>
    internal static bool IsInside(string folder, string path)
    {
        var prefix = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        return path.Length > prefix.Length && path.StartsWith(prefix, PathComparison);
    }

    /// <summary>
    /// Deletes the markers (so the entry is never used half-removed), then the entry's folder, then the owner folders it leaves
    /// empty below models. Returns the bytes of the files removed. Missing files and folders are not an error: removal is idempotent.
    /// </summary>
    internal static long Remove(string root, IEnumerable<string> markerNames, string repo, string revision,
        IEnumerable<(string Repo, string Revision)> others)
    {
        var target = TargetDirectory(root, repo, revision, others);
        var fullRoot = Path.GetFullPath(root);
        foreach (var name in markerNames)
        {
            CheckName(name);
            var marker = Path.GetFullPath(Path.Combine(fullRoot, name));
            if (!IsInside(fullRoot, marker)) throw Refused(name);
            if (File.Exists(marker)) File.Delete(marker);
            if (File.Exists(marker + ".tmp")) File.Delete(marker + ".tmp");
        }
        if (target is null) return 0;
        var models = ModelsRoot(root);
        // A linked models folder, owner or repository folder could point at the user's own files: refuse rather than follow it.
        for (var folder = Path.GetDirectoryName(target); folder is not null && (IsInside(models, folder) || PathEquals(models, folder));
             folder = Path.GetDirectoryName(folder))
        {
            if (new DirectoryInfo(folder) is { Exists: true, LinkTarget: not null }) throw Refused(repo);
            if (PathEquals(models, folder)) break;
        }
        var info = new DirectoryInfo(target);
        if (info.LinkTarget is not null)
        {
            // The entry's folder itself is a link: remove only the link, never what it points at.
            info.Delete();
            return 0;
        }
        if (!info.Exists) { RemoveEmptyParents(models, target); return 0; }
        var bytes = Size(info);
        info.Delete(recursive: true);
        RemoveEmptyParents(models, target);
        return bytes;
    }

    /// <summary>The size of the files below <paramref name="folder"/>, without following links.</summary>
    internal static long Size(DirectoryInfo folder)
    {
        long total = 0;
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null) continue;
            if (entry is FileInfo file) total += file.Length;
            else if (entry is DirectoryInfo child) total += Size(child);
        }
        return total;
    }

    private static void RemoveEmptyParents(string models, string target)
    {
        for (var folder = Path.GetDirectoryName(target); folder is not null && IsInside(models, folder); folder = Path.GetDirectoryName(folder))
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists || info.LinkTarget is not null || info.EnumerateFileSystemInfos().Any()) break;
            info.Delete();
        }
    }

    private static bool PathEquals(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), PathComparison);

    /// <summary>One plain file or folder name: no separators, no "." or "..", no rooted or drive-relative form.</summary>
    private static void CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Trim() != name
            || name.IndexOfAny(['/', '\\', ':', '\0']) >= 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw Refused(name);
    }

    private static LocalModelRemovalException Refused(string name) => new("Refusing to remove outside the model folder: " + name);
}
