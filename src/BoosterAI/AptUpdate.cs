using System.Globalization;

namespace BoosterAI;

/// <summary>Read-only discovery and explicitly approved apt servicing in exactly one configured distribution.</summary>
internal static class AptUpdateLogic
{
    internal const string Probe = "export LC_ALL=C; command -v apt-get >/dev/null && command -v dpkg >/dev/null || exit 42; printf 'BOOSTER_APT_STAMP='; stat -c %Y /var/lib/apt/periodic/update-success-stamp 2>/dev/null || printf '0\\n'; apt-get -s -o Debug::NoLocking=1 upgrade";
    internal const string Refresh = "export LC_ALL=C; command -v apt-get >/dev/null && command -v dpkg >/dev/null || exit 42; apt-get --error-on=any -o DPkg::Lock::Timeout=0 update";
    internal const string Upgrade = "export LC_ALL=C DEBIAN_FRONTEND=noninteractive UCF_FORCE_CONFFOLD=1 NEEDRESTART_MODE=l; apt-get -y --no-remove -o DPkg::Lock::Timeout=0 -o Dpkg::Options::=--force-confold upgrade && { test ! -f /var/run/reboot-required || printf '\\nBOOSTER_REBOOT_REQUIRED\\n'; }";
    internal static string[] Args(string distro, string script, bool root = false) => root
        ? ["--distribution", distro, "--user", "root", "--exec", "/usr/bin/timeout", "--kill-after=15s", script == Refresh ? "8m" : "25m", "/bin/sh", "-c", script]
        : ["--distribution", distro, "--exec", "/bin/sh", "-c", script];
    internal static bool TimedOut(WslCommandResult result) => result.TimedOut || result.ExitCode is 124 or 137;
    internal static bool Complete(WslCommandResult result) => Ok(result)
        && !System.Text.RegularExpressions.Regex.IsMatch(result.Output, @"(?im)^(W:|E:|Err:)");
    /// <summary>A probe whose result can be trusted to describe the packages; anything else is a failed check.</summary>
    internal static bool Recognized(WslCommandResult result) => Complete(result) && HasSummary(result.Output) && !result.Output.Contains(MaintenanceOutput.Truncated);
    /// <summary>A failed check or update is checked again after <see cref="FailedCheckInterval"/>, a trusted result after a day (#608).</summary>
    internal static readonly TimeSpan FailedCheckInterval = TimeSpan.FromMinutes(30);
    internal static bool CheckDue(string? status, DateTime? last, DateTime now) => status is "failed" or "checkfailed" or "checktimeout"
        ? last is null || now - last >= FailedCheckInterval || last > now + TimeSpan.FromMinutes(5)
        : WslUpdateLogic.Due(last, now);
    internal static bool Ok(WslCommandResult result) => result.Started && !result.TimedOut && result.ExitCode == 0;
    internal static DateTime? FreshAt(string output, DateTime now, DateTime? refreshed)
    {
        if (refreshed is { } own && !WslUpdateLogic.Due(own, now)) return own;
        var line = output.Split('\n').FirstOrDefault(l => l.StartsWith("BOOSTER_APT_STAMP="));
        if (!long.TryParse(line?[18..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0) return null;
        try { var at = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime; return at <= now && !WslUpdateLogic.Due(at, now) ? at : null; }
        catch (ArgumentOutOfRangeException) { return null; }
    }
    internal static int Count(string output) => output.Split('\n').Count(l => l.StartsWith("Inst ", StringComparison.Ordinal));
    internal static bool HasSummary(string output) => System.Text.RegularExpressions.Regex.IsMatch(output, @"(?m)^\d+ upgraded, \d+ newly installed, \d+ to remove and \d+ not upgraded\.");
    // PowerShell single quoting keeps user-selected distro names literal when copying the fallback command.
    internal static string Manual(string distro) => "wsl.exe --distribution '" + distro.Replace("'", "''") + "' --exec sh -c 'sudo apt-get --error-on=any update && sudo apt-get upgrade'";
}
