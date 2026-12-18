using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>Whether WSL can run the tabs (Windows only).</summary>
public enum WslState { Ok, Missing, DistroMissing, Unknown }

/// <summary>One CLI as the tab's login shell sees it: what <c>type -t</c> says and the file <c>type -P</c> finds.</summary>
public sealed record CliStatus(string Cli, string Kind, string? Path)
{
    public string? Version { get; init; }
    /// <summary>A newer version is known (#158 shows "Needs update"); nothing sets it until a check supplies the fact.</summary>
    public bool Outdated { get; init; }
    public string Help { get; init; } = "";
    public string? AliasDefinition { get; init; }
    public string? ManagedAlias { get; init; }
    public string? FunctionDefinition { get; init; }
    public bool HasPermissionOverride { get; init; }
    /// <summary>An executable is on PATH; an alias or function alone does not make a CLI installed.</summary>
    public bool Installed => Path is not null;
    /// <summary>The user's shell already defines the name as an alias or function: BoosterAI never adds one then.</summary>
    public bool HasAlias => Kind is "alias" or "function";
}

/// <summary>What the setup check found: WSL (Windows), the CLIs and npm in the tab's login shell, and BoosterAI's alias block.</summary>
public sealed record SetupStatus(WslState Wsl, IReadOnlyList<string> Distros, IReadOnlyList<CliStatus> Clis, bool NpmFound, bool HasAliasBlock)
{
    /// <summary>A verified WSL failure, distinct from an incomplete CLI check.</summary>
    public WslProbeOutcome? WslProblem { get; init; }
    public static readonly SetupStatus Empty = new(WslState.Unknown, [], [], false, false);
    /// <summary>The shell check ran (false when WSL is missing or the check failed or timed out).</summary>
    public bool Checked => Clis.Count > 0;
    public CliStatus? Cli(string name) => Clis.FirstOrDefault(c => c.Cli == name);
}

/// <summary>
/// Finds out whether WSL and the AI CLIs are installed where the tabs run, and the commands that install them (#74):
/// each CLI's official installer, run in a visible tab, and an optional full-auto alias in a marked ~/.bashrc block.
/// </summary>
public static partial class Prerequisites
{
    public static readonly IReadOnlyList<string> Clis = ["claude", "codex", "agy", "aider", "interpreter", "openhands"];

    /// <summary>Lines of the detection output start with this; everything else (login banners, .bashrc output) is ignored.</summary>
    private const string Marker = "bsdetect";

    public const string BlockStart = "# >>> BoosterAI full-auto aliases >>>";
    public const string BlockEnd = "# <<< BoosterAI full-auto aliases <<<";

    /// <summary>The bash a check runs in an interactive login shell (<c>bash -lic</c>), so aliases, functions and PATH match a tab's.
    /// The help probe merges stderr into stdout because some CLIs (agy, a Go flag usage) print <c>--help</c> to stderr (#125).</summary>
    public static readonly string DetectScript = """
for c in claude codex agy aider interpreter openhands npm
do
  t=$(type -t "$c" 2>/dev/null | head -n1)
  p=$(type -P "$c" 2>/dev/null)
  printf 'bsdetect %s %s %s\n' "$c" "${t:-none}" "${p:--}"
  [ "$c" != npm ] || continue
  if [ -n "$p" ] && command -v timeout >/dev/null
  then
    v=$(set -o pipefail; timeout -k 0.2 2 "$p" --version </dev/null 2>/dev/null | head -c 512 | base64 -w0) || v=
    printf 'bsdetect-version %s %s\n' "$c" "$v"
    h=$(set -o pipefail; timeout -k 0.2 2 "$p" --help </dev/null 2>&1 | head -c 64000 | base64 -w0) || h=
    printf 'bsdetect-help %s %s\n' "$c" "$h"
  fi
  if [ "$t" = alias ]
  then
    a=$(alias "$c" 2>/dev/null | base64 -w0)
    printf 'bsdetect-alias %s %s\n' "$c" "$a"
  elif [ "$t" = function ]
  then
    f=$(declare -f "$c" 2>/dev/null | head -c 8192 | base64 -w0)
    printf 'bsdetect-function %s %s\n' "$c" "$f"
  fi
done
if [ -f ~/.bashrc ]
then
  grep -qF '# >>> BoosterAI full-auto aliases >>>' ~/.bashrc && echo 'bsdetect-block yes'
  b=$(sed -n '/^# >>> BoosterAI full-auto aliases >>>$/,/^# <<< BoosterAI full-auto aliases <<<$/{p;}' ~/.bashrc | head -c 20000 | base64 -w0)
  printf 'bsdetect-managed %s\n' "$b"
  o=$(sed -n '/^# >>> BoosterAI permissions for /,/^# <<< BoosterAI permissions for /{p;}' ~/.bashrc | head -c 20000 | base64 -w0)
  printf 'bsdetect-overrides %s\n' "$o"
fi
true
""";

    /// <summary>Reads the detection output; lines without the marker are noise from the user's shell startup.</summary>
    public static (IReadOnlyList<CliStatus> Clis, bool NpmFound, bool HasBlock) ParseDetect(string output)
    {
        var clis = new List<CliStatus>();
        var npm = false;
        var block = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line == Marker + "-block yes") { block = true; continue; }
            if (!line.StartsWith(Marker + " ")) continue;
            var parts = line.Split(' ', 4);
            if (parts.Length < 4) continue;
            var (name, kind, path) = (parts[1], parts[2], parts[3].Trim());
            var file = path is "" or "-" ? null : path;
            if (name == "npm") npm = file is not null;
            else if (Clis.Contains(name) && clis.All(c => c.Cli != name)) clis.Add(new CliStatus(name, kind, file));
        }
        string Decode(string value, bool trim = true)
        {
            try { var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(value)); return trim ? decoded.TrimEnd('\r', '\n') : decoded; }
            catch (FormatException) { return ""; }
        }
        var metadata = output.Split('\n').Select(l => l.TrimEnd('\r').Split(' ', 3))
            .Where(p => p.Length == 3 && p[0].StartsWith(Marker + "-", StringComparison.Ordinal))
            .GroupBy(p => (p[0], p[1])).ToDictionary(g => g.Key, g => Decode(g.First()[2], trim: g.Key.Item1 != Marker + "-function"));
        var managed = output.Split('\n').FirstOrDefault(l => l.StartsWith(Marker + "-managed ", StringComparison.Ordinal));
        var managedText = managed is null ? "" : Decode(managed[(Marker.Length + 9)..]);
        var overrides = output.Split('\n').FirstOrDefault(l => l.StartsWith(Marker + "-overrides ", StringComparison.Ordinal));
        var overrideText = overrides is null ? "" : Decode(overrides[(Marker.Length + 11)..]);
        for (var i = 0; i < clis.Count; i++)
        {
            var cli = clis[i];
            string? Meta(string type) => metadata.GetValueOrDefault((Marker + "-" + type, cli.Cli));
            var definitions = managedText.Split('\n').Where(l => Defined(l).Contains(cli.Cli)).ToArray();
            var hasOverride = PermissionOverrides.TryRead(overrideText, cli.Cli, out var preset);
            clis[i] = cli with
            {
                Version = ParseVersion(Meta("version")), Help = Meta("help") ?? "",
                AliasDefinition = Meta("alias"), FunctionDefinition = Meta("function"), HasPermissionOverride = hasOverride,
                ManagedAlias = hasOverride ? preset!.Mode == AgentMode.Standard ? null : AgentModes.AliasLine(cli.Cli, preset)
                    : definitions.Length == 1 ? definitions[0] : definitions.Length > 1 ? "custom" : null,
            };
        }
        return (clis, npm, block);
    }

    /// <summary>Only a CLI version token, never a model ID, build date or an entire diagnostic line.</summary>
    public static string? ParseVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var clean = Regex.Replace(output, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
        var match = Regex.Match(clean, @"^\s*(?:(?:claude(?: code)?|codex(?:-cli)?|agy|antigravity(?: cli)?|aider|open interpreter|openinterpreter|interpreter|openhands(?: cli)?)\s*(?:version)?\s*:?\s+)?v?(\d+\.\d+\.\d+(?:[-+][A-Za-z0-9.-]+)?)(?=\s|$)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>The distribution names from <c>wsl.exe -l -q</c> (UTF-16 or UTF-8, with stray NULs, CRs and blank lines).</summary>
    public static IReadOnlyList<string> ParseDistros(string output) =>
        output.Replace("\0", "").Split('\n').Select(l => l.Trim().TrimStart('﻿')).Where(l => l != "").ToList();

    /// <summary>
    /// Initial assessment only. Detect confirms an absent distribution before offering installation (#601).
    /// Another distribution than the configured one means the setting is wrong, which an install would not fix.
    /// </summary>
    public static WslState Wsl(bool exeFound, int exitCode, IReadOnlyList<string> distros, string configured)
    {
        if (!exeFound) return WslState.Missing;
        if (exitCode != 0) return WslState.Unknown;
        if (distros.Count == 0) return WslState.Missing;
        if (distros.Any(d => string.Equals(d, configured.Trim(), StringComparison.OrdinalIgnoreCase))) return WslState.Ok;
        return WslState.DistroMissing;
    }

    /// <summary>
    /// The CLIs to offer an install for: missing ones that a project row uses. When no AI CLI is installed at all
    /// (a new user), all three, so there is always a way to get started.
    /// </summary>
    public static IReadOnlyList<string> MissingToOffer(SetupStatus s, IEnumerable<string> rowLlms)
    {
        if (!s.Checked) return [];
        var missing = Clis.Where(c => s.Cli(c) is { Installed: false }).ToList();
        if (missing.Count == Clis.Count) return missing;
        var used = rowLlms.ToHashSet();
        return missing.Where(used.Contains).ToList();
    }

    /// <summary>Installed CLIs without an alias or function of their name: those can get the full-auto alias.</summary>
    public static IReadOnlyList<string> AliasesToOffer(SetupStatus s, IEnumerable<string> dismissed)
    {
        var skip = dismissed.ToHashSet();
        return s.Clis.Where(c => c.Installed && c.Cli != "interpreter" && !c.HasAlias && !skip.Contains(c.Cli)).Select(c => c.Cli).ToList();
    }

    /// <summary>The full-auto alias for a CLI: it then runs commands and edits files without asking.</summary>
    public static string AliasLine(string cli) => cli switch
    {
        "claude" => "alias claude='claude --dangerously-skip-permissions'",
        "codex" => "alias codex='codex --dangerously-bypass-approvals-and-sandbox'",
        "agy" => "alias agy='agy --dangerously-skip-permissions'",
        "aider" => "alias aider='aider --yes-always'",
        "openhands" => "alias openhands='openhands --always-approve'",
        _ => throw new ArgumentException("No alias for " + cli, nameof(cli)),
    };

    [GeneratedRegex(@"^\s*(?:alias\s+(?:-\S+\s+)*([A-Za-z0-9_.-]+)=|(?:function\s+)?([A-Za-z0-9_.-]+)\s*\(\s*\)|function\s+([A-Za-z0-9_.-]+))", RegexOptions.Multiline)]
    private static partial Regex Definition();

    /// <summary>The names .bashrc text defines as an alias or function (anywhere, also inside BoosterAI's block).</summary>
    public static IReadOnlySet<string> Defined(string? bashrc) =>
        Definition().Matches(bashrc ?? "").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value).ToHashSet();

    /// <summary>
    /// ~/.bashrc with a full-auto alias for each CLI added to BoosterAI's marked block (created at the end when missing).
    /// A CLI the file already defines as an alias or function is skipped, so nothing is overwritten or added twice;
    /// the rest of the file is kept byte for byte.
    /// </summary>
    public static string AddAliases(string? bashrc, IEnumerable<string> clis)
    {
        var text = bashrc ?? "";
        var defined = Defined(text);
        var lines = clis.Distinct().Where(c => Clis.Contains(c) && c != "interpreter" && !defined.Contains(c)).Select(AliasLine).ToList();
        if (lines.Count == 0) return text;
        var end = text.IndexOf(BlockEnd, StringComparison.Ordinal);
        if (text.Contains(BlockStart, StringComparison.Ordinal) && end >= 0)
            return text[..end] + string.Concat(lines.Select(l => l + "\n")) + text[end..];
        var sep = text == "" || text.EndsWith('\n') ? "" : "\n";
        return text + sep + (text == "" ? "" : "\n") + BlockStart + "\n"
            + "# Added by BoosterAI: these CLIs run commands and edit files without asking. Delete this block to undo.\n"
            + string.Concat(lines.Select(l => l + "\n")) + BlockEnd + "\n";
    }

    /// <summary>
    /// The bash a visible install tab runs for a CLI (same on Windows, inside WSL, and Linux): the official installer,
    /// a line on the next step (log in) or on the failure, then a login shell, which has the new PATH.
    /// No ';' (Windows Terminal splits on it).
    /// </summary>
    public static string InstallScript(string cli)
    {
        var (intro, body, failHint) = cli switch
        {
            // https://code.claude.com/docs/en/setup (native install: macOS, Linux, WSL)
            "claude" => ("installing Claude Code with the official script", "set -o pipefail && curl -fsSL https://claude.ai/install.sh | bash", ""),
            // The npm package from the Codex README; npm comes with Node.js.
            "codex" => ("installing Codex with npm install -g @openai/codex",
                "(command -v npm >/dev/null || ! echo 'BoosterAI: npm was not found. Codex is installed with npm, which comes with Node.js. "
                + "Install Node.js first, for example with nvm (https://github.com/nvm-sh/nvm, then nvm install --lts), and press Install again.') "
                + "&& npm install -g @openai/codex",
                " If npm reported EACCES, its global folder needs root: use a Node.js from nvm instead of sudo."),
            // https://antigravity.google/docs/getting-started?tab=cli (macOS and Linux; installs ~/.local/bin/agy)
            "agy" => ("installing the Antigravity CLI with the official script", "set -o pipefail && curl -fsSL https://antigravity.google/cli/install.sh | bash", ""),
            // https://aider.chat/docs/install.html (standalone installer; installs ~/.local/bin/aider)
            "aider" => ("installing Aider with the official script", "set -o pipefail && curl -LsSf https://aider.chat/install.sh | bash", ""),
            // https://github.com/OpenHands/OpenHands-CLI (standalone CLI, not the GUI server)
            "openhands" => ("installing OpenHands CLI with the official script", "set -o pipefail && curl -fsSL https://install.openhands.dev/install.sh | sh", ""),
            // The current standalone CLI replaces the legacy Python package.
            "interpreter" => ("installing Open Interpreter with the official script", "set -o pipefail && curl -fsSL https://www.openinterpreter.com/install | sh", ""),
            _ => throw new ArgumentException("No installer for " + cli, nameof(cli)),
        };
        return $"cd ~ && echo 'BoosterAI: {intro}' && echo && {body}"
            + $" && echo && echo 'BoosterAI: done. Start a new BoosterAI tab, or run {LoginCommand(cli)} here to log in.'"
            + $" || (echo && echo 'BoosterAI: the install did not finish, see the output above.{failHint} BoosterAI keeps working.')"
            + " && exec bash -l";
    }

    /// <summary>How each CLI logs in after the install.</summary>
    public static string LoginCommand(string cli) => cli == "codex" ? "codex login" : cli;

    /// <summary>The visible, elevated command that installs WSL on Windows (after the user confirmed; a restart usually follows).</summary>
    public static readonly (string Exe, string[] Args) WslInstall = ("powershell.exe", ["-NoExit", "-Command", "wsl.exe --install"]);

    /// <summary>Runs the whole check off the UI thread. Never shows a window; gives up after <paramref name="timeout"/>.</summary>
    public static SetupStatus Detect(string distro, TimeSpan? timeout = null) =>
        Detect(distro, OperatingSystem.IsWindows(), WslHealth.Run, timeout);

    /// <summary>Injects the platform and bounded process runner; tests never touch a real WSL installation.</summary>
    internal static SetupStatus Detect(string distro, bool windows, Func<ProcessStartInfo, TimeSpan, WslCommandResult> run, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        IReadOnlyList<string> distros = [];
        SetupStatus Failed(WslProbeOutcome problem) => new(problem.Kind switch
        {
            WslProbeKind.NotFound => WslState.Missing,
            WslProbeKind.DistroMissing => WslState.DistroMissing,
            _ => WslState.Unknown,
        }, distros, [], false, false) { WslProblem = problem };
        ProcessStartInfo shell;
        if (windows)
        {
            var list = WslHealth.RunWsl(["-l", "-q"], TimeSpan.FromSeconds(15), run);
            if (!list.Started || list.TimedOut || list.ExitCode != 0)
            {
                var problem = WslHealth.Classify(list, distro) with { Command = "wsl.exe -l -q" };
                return Failed(WslHealth.WithDiagnostics(problem, run, [("wsl -l -q", list)]));
            }
            distros = ParseDistros(list.Output);
            var wsl = Wsl(true, 0, distros, distro);
            if (wsl != WslState.Ok)
            {
                // Even a successful list can arrive empty or incomplete at startup (#601).
                // Ask the configured distribution directly before suggesting an elevated install.
                var probe = WslHealth.Classify(WslHealth.RunWsl(WslHealth.ProbeArgs(distro), WslHealth.ProbeLimit, run), distro);
                if (probe.Kind == WslProbeKind.DistroMissing) return new(wsl, distros, [], false, false);
                if (!probe.Ok) return Failed(WslHealth.WithDiagnostics(probe, run, [("wsl -l -q", list)]));
                distros = [.. distros, distro.Trim()];
            }
            shell = Hidden("wsl.exe", ["-d", distro, "--exec", "bash", "-lic", DetectScript]);
        }
        else shell = Hidden("bash", ["-lic", DetectScript]);
        var result = run(shell, limit);
        var (clis, npm, block) = ParseDetect(result.Output);
        if (!result.Started || result.TimedOut || result.ExitCode != 0 || clis.Count == 0)
        {
            // A login script or one CLI can fail while WSL itself is healthy. Only the independent shell probe
            // may turn that failure into a WSL recovery offer; partial CLI output is not proof of missing agents.
            if (windows)
            {
                var health = WslHealth.Check(distro, run);
                if (!health.Ok) return Failed(health);
            }
            return new(WslState.Ok, distros, [], false, false);
        }
        return new(WslState.Ok, distros, clis, npm, block);
    }

    internal static ProcessStartInfo Hidden(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // macOS (#653): a bash -lic check sees the login shell's PATH, like a tab's script; elsewhere nothing changes.
        return exe == "bash" ? MacShellPath.Apply(psi) : psi;
    }

    /// <summary>
    /// Starts the process with no input, collects its output and always leaves nothing behind: a shell that is still
    /// running at the limit (a .bashrc waiting for something) is killed with its whole tree.
    /// Returns (started, exit code or -1, output or null).
    /// </summary>
    internal static (bool Started, int ExitCode, string? Output) Run(ProcessStartInfo psi, TimeSpan limit)
    {
        Process? p = null;
        try
        {
            try { p = Process.Start(psi); }
            catch (System.ComponentModel.Win32Exception) { return (false, -1, null); }
            if (p is null) return (false, -1, null);
            p.StandardInput.Close();
            var deadline = DateTime.UtcNow + limit;
            var collected = new StringBuilder();
            var output = Task.Run(async () =>
            {
                var buf = new char[4096];
                int n;
                while ((n = await p.StandardOutput.ReadAsync(buf)) > 0) lock (collected) collected.Append(buf, 0, n);
            });
            var errors = Task.Run(() => p.StandardError.ReadToEndAsync());
            _ = output.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = errors.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (!p.WaitForExit(limit)) return (true, -1, null);
            // The shell has exited, but a background job it started (a .bashrc's `daemon &`) may still hold the pipe
            // open, so the read ends only when that job does: wait for it no longer than the remaining time and
            // use what has arrived. Such an orphan is not part of the shell's tree and cannot be killed from here;
            // it gets SIGPIPE at its next write once the pipe is disposed below.
            var remaining = deadline - DateTime.UtcNow;
            var drained = remaining > TimeSpan.Zero && output.Wait(remaining);
            string text;
            lock (collected) text = collected.ToString();
            return (true, p.ExitCode, drained || text.Length > 0 ? text : null);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { return (true, -1, null); }
        finally
        {
            try { if (p is { HasExited: false }) { p.Kill(entireProcessTree: true); p.WaitForExit(); } }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            p?.Dispose();
        }
    }
}
