using System.Diagnostics;

namespace BoosterAI;

/// <summary>Refreshes only verified managed PTYs, including shells recovered after an app restart.</summary>
internal static class TabTitles
{
    internal sealed record Target(int Pid, long StartTime, string Name);
    // Tests record requests instead of writing to the user's open terminals.
    internal static Action<IReadOnlyList<Target>, string> Restore { get; set; } = RestoreCore;

    /// <summary>
    /// How often an unchanged tab's title is written again (#492). A restore starts a process (wsl.exe on Windows), so the
    /// status poll does not send one every 2 seconds; an agent that overwrote the title (#281) gets the tab name back within this.
    /// </summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(45);

    /// <summary>
    /// What the status poll last sent to each tab (#492): a tab is restored again when its shell, track, name or CLI
    /// start changes (rename, rejoin, agent start, new tab pid), and otherwise once per <see cref="RefreshInterval"/>.
    /// </summary>
    internal sealed class Refresher
    {
        private readonly record struct Sent(int Pid, long StartTime, string Name, int CliGeneration, DateTime At);
        private readonly Dictionary<string, Sent> _sent = new(StringComparer.Ordinal);
        private readonly Lock _lock = new();

        /// <summary>
        /// The targets due now, by each tab's track (session directory and track id); remembers them as sent and forgets
        /// tracks that are no longer polled.
        /// </summary>
        internal List<Target> Due(IReadOnlyList<(Target Target, string Track, int CliGeneration)> live, DateTime now)
        {
            lock (_lock)
            {
                var due = new List<Target>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (target, track, generation) in live)
                {
                    if (!seen.Add(track)) continue;
                    if (_sent.TryGetValue(track, out var last) && last.Pid == target.Pid && last.StartTime == target.StartTime
                        && last.Name == target.Name && last.CliGeneration == generation && now >= last.At && now - last.At < RefreshInterval)
                        continue;
                    _sent[track] = new Sent(target.Pid, target.StartTime, target.Name, generation, now);
                    due.Add(target);
                }
                foreach (var gone in _sent.Keys.Where(k => !seen.Contains(k)).ToList()) _sent.Remove(gone);
                return due;
            }
        }
    }

    internal static ProcessStartInfo Command(IReadOnlyList<Target> tabs, string distro)
    {
        var windows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo(windows ? "wsl.exe" : "bash")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        if (windows)
            foreach (var arg in new[] { "-d", distro, "--exec", "bash" }) psi.ArgumentList.Add(arg);
        foreach (var arg in new[] { "-c", Script, "booster-titles" }) psi.ArgumentList.Add(arg);
        foreach (var tab in tabs)
        {
            psi.ArgumentList.Add(tab.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(tab.StartTime.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(new string(tab.Name.Where(c => !char.IsControl(c)).ToArray()));
        }
        return psi;
    }

    private static void RestoreCore(IReadOnlyList<Target> tabs, string distro)
    {
        if (tabs.Count == 0) return;
        try
        {
            using var process = Process.Start(Command(tabs, distro));
            if (process is null) return;
            try
            {
                _ = process.StandardOutput.ReadToEndAsync();
                _ = process.StandardError.ReadToEndAsync();
                process.WaitForExit(3000);
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { /* A closed PTY or unavailable distro is retried at the next refresh. */ }
    }

    // No input is read or injected. Open the exact live shell's output PTY and recheck identity after opening it.
    internal const string Script = """
        same_process() {
          local stat fields
          stat=$(cat "/proc/$pid/stat" 2>/dev/null) || return 1
          read -ra fields <<< "${stat##*) }"
          [[ ${fields[0]} != Z && ${fields[19]} == "$started" ]]
        }
        while [ "$#" -ge 3 ]; do
          pid=$1 started=$2 name=$3
          shift 3
          [[ $pid =~ ^[1-9][0-9]*$ && $started =~ ^[0-9]+$ && -n $name ]] || continue
          same_process || continue
          tty=$(readlink "/proc/$pid/fd/1" 2>/dev/null) || continue
          [[ $tty =~ ^/dev/pts/[0-9]+$ && -c $tty ]] || continue
          if { exec {out}>"$tty"; } 2>/dev/null; then
            if same_process && [ "$(readlink "/proc/$pid/fd/1" 2>/dev/null)" = "$tty" ]; then
              printf '\033]0;%s\007' "$name" >&$out 2>/dev/null
            fi
            exec {out}>&-
          fi
        done
        """;
}
