using System.Diagnostics;

namespace BoosterAI;

/// <summary>
/// The PATH that tab scripts and shell checks get on macOS (#653). An app started from Dock or Finder inherits only
/// launchd's PATH (<c>/usr/bin:/bin:/usr/sbin:/sbin</c>), and <c>bash -l</c> reads <c>/etc/profile</c> and
/// <c>~/.bash_profile</c>, never the <c>~/.zprofile</c>/<c>~/.zshrc</c> where zsh users (the macOS default) and the
/// Homebrew and agent installers put their directories. So the login shell's PATH is read once, with a time limit,
/// merged with the app's own PATH and the usual tool directories, and passed to those children. A shell that fails or
/// is slow costs at most <see cref="Limit"/> once and leaves the app's PATH plus the usual directories.
/// Linux and Windows are unchanged. The PATH is never written to a log.
/// </summary>
internal static class MacShellPath
{
    /// <summary>Homebrew's bin directories on Apple silicon and Intel; a GUI app's PATH has neither.</summary>
    internal static readonly string[] HomebrewDirs = ["/opt/homebrew/bin", "/usr/local/bin"];

    /// <summary>How long the login shell may take to report its PATH (an interactive zsh with a framework loads plugins).</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>macOS's default login shell, used when SHELL is unset or not an absolute path.</summary>
    internal const string DefaultShell = "/bin/zsh";

    internal const string Begin = "<<BOOSTERAI-PATH:", End = ":BOOSTERAI-PATH>>";

    /// <summary>The usual directories a child gets even when the login shell cannot be read: Homebrew and <c>~/.local/bin</c>.</summary>
    internal static IEnumerable<string> KnownDirs(string? home) =>
        string.IsNullOrEmpty(home) ? HomebrewDirs : [.. HomebrewDirs, home.TrimEnd('/') + "/.local/bin"];

    /// <summary>
    /// The login shell's interactive startup prints PATH between markers, so greetings or plugin output around it do
    /// not matter. -l and -i: the PATH a Terminal window would have (.zprofile and .zshrc for zsh, config.fish for fish).
    /// </summary>
    internal static ProcessStartInfo ProbeStartInfo(string shell)
    {
        var psi = new ProcessStartInfo(shell)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
        };
        foreach (var a in new[] { "-l", "-i", "-c", $"printf '%s%s%s' '{Begin}' \"$PATH\" '{End}'" }) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>The shell to ask: SHELL when it is an absolute path, else <see cref="DefaultShell"/>.</summary>
    internal static string LoginShell(string? shell) => shell is { Length: > 1 } && shell[0] == '/' ? shell : DefaultShell;

    /// <summary>The PATH between the markers of <see cref="ProbeStartInfo"/>'s output, or null.</summary>
    internal static string? Parse(string? output)
    {
        if (output is null) return null;
        var start = output.LastIndexOf(Begin, StringComparison.Ordinal);
        if (start < 0) return null;
        start += Begin.Length;
        var end = output.IndexOf(End, start, StringComparison.Ordinal);
        return end < 0 ? null : output[start..end].Trim();
    }

    /// <summary>
    /// The login shell's PATH first (the user's order), then the app's own entries, then <see cref="KnownDirs"/>;
    /// each directory once, empty entries (the current directory) dropped.
    /// </summary>
    internal static string Merge(string? loginPath, string? ownPath, string? home) =>
        string.Join(':', (loginPath ?? "").Split(':').Concat((ownPath ?? "").Split(':')).Concat(KnownDirs(home))
            .Select(d => d.Trim()).Where(d => d != "").Distinct(StringComparer.Ordinal));

    /// <summary>Asks the login shell for its PATH through <paramref name="run"/> (a bounded runner that kills a slow shell); null when it fails.</summary>
    internal static string? Read(string shell, Func<ProcessStartInfo, TimeSpan, (bool Started, int ExitCode, string? Output)> run,
        TimeSpan? limit = null)
    {
        try
        {
            var (started, _, output) = run(ProbeStartInfo(shell), limit ?? Limit);
            // An interactive shell may end with a non-zero status from its startup files; the markers prove the PATH arrived.
            return started ? Parse(output) : null;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>The merged PATH for children: read once, on first use or by <see cref="Warm"/>.</summary>
    internal static string Resolve(string? shell, string? ownPath, string? home,
        Func<ProcessStartInfo, TimeSpan, (bool Started, int ExitCode, string? Output)> run) =>
        Merge(Read(LoginShell(shell), run), ownPath, home);

    private static readonly Lazy<string> Cached = new(() => Resolve(Environment.GetEnvironmentVariable("SHELL"),
        Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("HOME"), Prerequisites.Run));

    private static readonly AsyncLocal<string?> Overridden = new();

    /// <summary>Tests: the PATH children get in this async flow, as on macOS, on any platform.</summary>
    internal static IDisposable Override(string path)
    {
        var before = Overridden.Value;
        Overridden.Value = path;
        return new Restore(() => Overridden.Value = before);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>The PATH to give a child shell, or null to leave it the app's own (Linux, Windows).</summary>
    internal static string? ForChildren() => Overridden.Value ?? (OperatingSystem.IsMacOS() ? Cached.Value : null);

    /// <summary>Gives <paramref name="psi"/> the login shell's PATH on macOS; elsewhere it is left unchanged.</summary>
    internal static ProcessStartInfo Apply(ProcessStartInfo psi)
    {
        if (ForChildren() is { } path) psi.Environment["PATH"] = path;
        return psi;
    }

    /// <summary>macOS: reads the login shell's PATH in the background at startup, so no tab or check waits for it later.</summary>
    internal static void Warm()
    {
        if (OperatingSystem.IsMacOS()) _ = Task.Run(() => Cached.Value);
    }
}
