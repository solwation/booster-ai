using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>
/// Which github.com repository a project folder works in (#767), read from its git configuration's <c>origin</c>. Files only, git is
/// never started: the folder or a parent holds <c>.git</c>, a directory or (in a worktree) a file that points at one.
/// </summary>
internal static partial class GitRepository
{
    [GeneratedRegex(@"^(?:https?://(?:[^@/\s]+@)?(?:www\.)?github\.com/|(?:ssh://)?git@(?:ssh\.)?github\.com(?::\d+/|[:/])/?)(?<owner>[A-Za-z0-9_-][A-Za-z0-9_.-]{0,99})/(?<name>[A-Za-z0-9_.-]{1,100}?)(?:\.git)?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitHubUrl();

    /// <summary>"owner/name" of a github.com remote, over HTTPS or SSH; null for any other address. A credential in the address is dropped.</summary>
    internal static string? FromUrl(string url) =>
        GitHubUrl().Match(url.Trim()) is { Success: true } m && m.Groups["name"].Value is not ("." or "..") and var name
            ? m.Groups["owner"].Value + "/" + name : null;

    /// <summary>The <c>url</c> of <c>[remote "origin"]</c> in a git config file's text; the first one, as git fetches from it.</summary>
    internal static string? OriginUrl(string config)
    {
        var inOrigin = false;
        foreach (var raw in config.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) inOrigin = line.StartsWith("[remote \"origin\"]", StringComparison.Ordinal);
            else if (inOrigin && line.Split('=', 2) is [var key, var value] && key.Trim().Equals("url", StringComparison.OrdinalIgnoreCase))
                return value.Trim().Trim('"');
        }
        return null;
    }

    /// <summary>
    /// The repository of <paramref name="folder"/>, or null. <paramref name="local"/> turns an absolute path found in a worktree's files
    /// (a Linux path inside WSL) into one this process can read. Reads files: call it off the UI thread.
    /// </summary>
    internal static string? Find(string folder, Func<string, string?> local)
    {
        try
        {
            for (var at = new DirectoryInfo(folder); at is not null; at = at.Parent)
            {
                var git = Path.Combine(at.FullName, ".git");
                if (Directory.Exists(git)) return FromGitDirectory(git);
                if (File.Exists(git)) return Pointed(at.FullName, File.ReadAllText(git), "gitdir:", local) is { } dir ? FromWorktree(dir, local) : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return null;
    }

    // A worktree's own directory names the shared one, which holds the config, in "commondir". A submodule has its own config.
    private static string? FromWorktree(string dir, Func<string, string?> local)
    {
        var common = Path.Combine(dir, "commondir");
        return FromGitDirectory(File.Exists(common) && Pointed(dir, File.ReadAllText(common), "", local) is { } shared ? shared : dir);
    }

    private static string? FromGitDirectory(string dir) =>
        Path.Combine(dir, "config") is var config && File.Exists(config) && OriginUrl(File.ReadAllText(config)) is { } url ? FromUrl(url) : null;

    private static string? Pointed(string from, string text, string prefix, Func<string, string?> local)
    {
        var path = text.Split('\n')[0].Trim();
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return null;
        path = path[prefix.Length..].Trim();
        if (path.Length == 0) return null;
        // git writes C:/… on Windows, and a Linux path when it runs in WSL.
        var absolute = path[0] == '/' || path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\';
        if (!absolute) return Path.GetFullPath(Path.Combine(from, path));
        return local(path[0] == '/' ? path : path.Replace('/', '\\'));
    }
}
