using System.ComponentModel;
using System.Diagnostics;

namespace BoosterAI;

/// <summary>
/// Local paths in a tab's terminal that Ctrl+click opens (#792). Only a path that exists is a link. Whether it does is asked in the
/// background, since a WSL file read from Windows can be slow; until the answer is there the text is no link, and
/// <see cref="Changed"/> tells the view when more of them are.
/// </summary>
internal sealed class TerminalPaths(Func<string, string?> local, Func<string, bool>? exists = null)
{
    /// <summary>Marks a link target as a local path. No web address starts so.</summary>
    public const string Prefix = "path:";
    private const int MaxKnown = 2000;
    private static readonly long RecheckAfter = 5 * Stopwatch.Frequency;

    private readonly Func<string, bool> _exists = exists ?? (p => File.Exists(p) || Directory.Exists(p));
    private readonly Dictionary<string, (string? Target, long At)> _known = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private bool _checking;

    public event Action? Changed;
    /// <summary>Raised by one each time an answer changes which texts are links.</summary>
    public int Version { get; private set; }
    /// <summary>The checks in progress (tests).</summary>
    internal Task Checking { get; private set; } = Task.CompletedTask;

    /// <summary>The link target of a path as printed, or null when it is none or not known yet. UI thread.</summary>
    public string? Target(string printed)
    {
        if (printed.Length is 0 or > 1000 || printed.Any(char.IsControl) || printed.All(c => c is '.' or '/' or '\\' or '~')) return null;
        var known = _known.TryGetValue(printed, out var k);
        if (!known || Stopwatch.GetTimestamp() - k.At > RecheckAfter)
        {
            _pending.Add(printed);
            if (!_checking) { _checking = true; Checking = CheckAsync(); }
        }
        return k.Target;
    }

    private async Task CheckAsync()
    {
        try
        {
            while (_pending.Count > 0)
            {
                var texts = _pending.ToList();
                _pending.Clear();
                var answers = await Task.Run(() => texts.Select(t => (Text: t, Target: Find(t))).ToList());
                if (_known.Count + answers.Count > MaxKnown) _known.Clear();
                var changed = false;
                foreach (var (text, target) in answers)
                {
                    changed |= _known.GetValueOrDefault(text).Target != target;
                    _known[text] = (target, Stopwatch.GetTimestamp());
                }
                if (!changed) continue;
                Version++;
                Changed?.Invoke();
            }
        }
        finally { _checking = false; }
    }

    private string? Find(string printed)
    {
        try { return local(printed) is { } path && _exists(path) ? Prefix + path : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// The path on this computer that <paramref name="printed"/> names for a tab in <paramref name="directory"/>, or null when it can
    /// name none. Never a network path: only asking whether one exists can send the user's credentials to its server.
    /// </summary>
    internal static string? ToLocal(string printed, string directory, string distro, string? wslHome)
    {
        if (printed.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(printed, UriKind.Absolute, out var uri) || !uri.IsFile) return null;
            if (uri.Host is not "" && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                && !uri.Host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return null;
            printed = Uri.UnescapeDataString(uri.AbsolutePath);
            // file:///C:/x has the path /C:/x.
            if (printed.Length > 2 && printed[0] == '/' && PathMapping.IsWindowsPath(printed[1..])) printed = printed[1..];
            if (printed.Any(char.IsControl)) return null;
        }
        string? path;
        if (PathMapping.IsWindowsPath(printed)) path = OperatingSystem.IsWindows() ? printed : PathMapping.ToWslPath(printed);
        else if (printed.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        else if (printed[0] == '/' || printed.StartsWith("~/", StringComparison.Ordinal)) path = PathMapping.ToLocalPath(printed, distro, wslHome);
        else if (printed[0] is '~' or '\\') return null;
        else
        {
            var root = PathMapping.ToLocalPath(directory, distro, wslHome);
            path = root is null ? null : Path.Combine(root, OperatingSystem.IsWindows() ? printed.Replace('/', '\\') : printed);
        }
        if (path is null) return null;
        path = Path.GetFullPath(path);
        return IsOnThisComputer(path, OperatingSystem.IsWindows()) ? path : null;
    }

    /// <summary>A full path on a drive or in WSL: no server, no device (\\?\, \\.\) and no alternate stream (a ':' in the name).</summary>
    internal static bool IsOnThisComputer(string path, bool windows)
    {
        if (!windows) return path.StartsWith('/');
        if (path.StartsWith(@"\\wsl.localhost\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\\wsl$\", StringComparison.OrdinalIgnoreCase))
            return !path.Contains(':');
        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' && path.IndexOf(':', 2) < 0;
    }

    // What the default program only shows. Everything else, above all scripts and programs, is shown in its folder and never started.
    private static readonly HashSet<string> Viewed = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".tif", ".tiff", ".svg", ".ico", ".avif", ".heic",
        ".pdf", ".txt", ".md", ".log", ".csv", ".tsv", ".json", ".xml", ".yml", ".yaml", ".html", ".htm",
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".mp4", ".webm", ".mov", ".mp3", ".wav", ".ogg",
    };

    internal enum PathAction { OpenFolder, OpenFile, ShowInFolder }

    /// <summary>What Ctrl+click does with an existing path. A macOS folder with an extension can be a program, so it is only shown.</summary>
    internal static PathAction ActionFor(string path, bool isDirectory, bool mac) =>
        isDirectory ? mac && Path.HasExtension(path) ? PathAction.ShowInFolder : PathAction.OpenFolder
        : Viewed.Contains(Path.GetExtension(path)) ? PathAction.OpenFile : PathAction.ShowInFolder;

    /// <summary>Opens <paramref name="path"/> as <see cref="ActionFor"/> says; false when that failed or the path is gone.</summary>
    internal static bool Open(string path, Func<ProcessStartInfo, Process?>? start = null)
    {
        if (start is null && Screenshot.Active) return true;
        start ??= Process.Start;
        var isDirectory = Directory.Exists(path);
        if (!isDirectory && !File.Exists(path)) return false;
        var action = ActionFor(path, isDirectory, OperatingSystem.IsMacOS());
        // A file without a program for its type is shown in its folder instead.
        return Start(action) || action == PathAction.OpenFile && Start(PathAction.ShowInFolder);

        bool Start(PathAction what)
        {
            if (what == PathAction.OpenFile) return ExternalLink.Open(path, start);
            try
            {
                start(Command(path, what))?.Dispose();
                return true;
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or PlatformNotSupportedException or IOException) { return false; }
        }
    }

    private static ProcessStartInfo Command(string path, PathAction what)
    {
        // Explorer reads /select,"path" itself, not as separate arguments; a Windows path cannot hold a quote.
        if (OperatingSystem.IsWindows() && what == PathAction.ShowInFolder)
            return new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false };
        var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "explorer.exe" : OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false };
        if (what == PathAction.ShowInFolder && OperatingSystem.IsMacOS()) psi.ArgumentList.Add("-R");
        psi.ArgumentList.Add(what == PathAction.ShowInFolder && !OperatingSystem.IsMacOS() ? Path.GetDirectoryName(path) ?? path : path);
        return psi;
    }
}

public sealed partial class MainViewModel
{
    /// <summary>The local paths <paramref name="tab"/>'s terminal can open (#792), relative ones from the tab's folder.</summary>
    internal TerminalPaths TerminalPathsFor(TabViewModel tab) =>
        new(printed => TerminalPaths.ToLocal(printed, tab.Directory, _cfg.WslDistro, _wslHome));
}
