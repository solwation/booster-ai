using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>Old Windows Terminal clients can outlive their WSL VM. Never target a window, process tree or Linux PID.</summary>
internal static class WslTabCleanup
{
    internal sealed record Client(int Id, long Created, int Child, long ChildCreated, string Header);
    internal sealed record Candidate(Client Client, string Name, string Session, string Tab, int Shell, bool Automatic, bool Exited = false);
    internal sealed record Linux(long Boot, HashSet<int> Pids);

    // Keep command bodies (which may contain prompts) out of the result. WSL from the Store
    // uses a System32 stub with one wsl.exe child. Both must belong to this desktop and user.
    internal const string Inventory = """
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$desktop = (Get-Process -Id $PID).SessionId
$all = @(Get-CimInstance Win32_Process -Filter "Name='wsl.exe' OR Name='WindowsTerminal.exe'")
$wt = @($all | Where-Object { $_.Name -eq 'WindowsTerminal.exe' -and $_.SessionId -eq $desktop })
$clients = @($all | Where-Object { $_.Name -eq 'wsl.exe' -and $_.SessionId -eq $desktop -and $_.CommandLine -like '*tab-lib.sh*' })
foreach ($p in $clients) {
    if ($p.ParentProcessId -notin $wt.ProcessId -or $p.ExecutablePath -ne "$env:SystemRoot\System32\wsl.exe") { continue }
    if ((Invoke-CimMethod -InputObject $p -MethodName GetOwnerSid).Sid -ne $me) { continue }
    $kids = @($all | Where-Object { $_.ParentProcessId -eq $p.ProcessId })
    $child = 0
    $time = 0
    if ($kids.Count -gt 0) {
        $k = $kids[0]
        if ($kids.Count -ne 1 -or $k.ExecutablePath -ne "$env:ProgramFiles\WSL\wsl.exe" -or $k.CommandLine -cne $p.CommandLine -or $k.SessionId -ne $desktop) { continue }
        if ((Invoke-CimMethod -InputObject $k -MethodName GetOwnerSid).Sid -ne $me) { continue }
        $child = $k.ProcessId
        $time = $k.CreationDate.ToFileTimeUtc()
    }
    $end = $p.CommandLine.IndexOf(' 2>/dev/null')
    if ($end -le 0) { continue }
    $header = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($p.CommandLine.Substring(0,$end)))
    '{0} {1} {2} {3} {4}' -f $p.ProcessId,$p.CreationDate.ToFileTimeUtc(),$child,$time,$header
}
'complete'
""";

    internal const string Snapshot = """
test -r /proc/1/stat || exit 1
grep '^btime ' /proc/stat || exit 1
for d in /proc/[0-9]*; do echo "${d##*/}"; done
echo complete
""";

    internal static Linux? ParseLinux(string text)
    {
        var lines = text.Split('\n');
        if (lines.Length < 3 || lines[^1] != "complete" || !lines[0].StartsWith("btime ", StringComparison.Ordinal)
            || !long.TryParse(lines[0].AsSpan(6), out var boot) || boot <= 0) return null;
        var ids = new HashSet<int>();
        foreach (var line in lines[1..^1])
            if (int.TryParse(line, out var pid) && pid > 0) ids.Add(pid);
            else return null;
        return ids.Contains(1) ? new(boot, ids) : null;
    }

    internal static Candidate? Match(Client client, TabSession.RunningTab tab, string distro, Linux linux, DateTime utc)
    {
        if (tab.ShellAlive || tab.Log.Pid is not > 1 || tab.Log.StartTime is not > 0 || linux.Pids.Contains(tab.Log.Pid.Value)
            || client.Id <= 0 || client.Created <= 0 || string.IsNullOrWhiteSpace(distro)) return null;
        var session = Path.GetFileName(tab.SessionDirectory);
        if (!DateTime.TryParseExact(session, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || !Regex.IsMatch(tab.Id, "^tab[1-9][0-9]*$")) return null;
        var dir = PathMapping.ToWslPath(tab.SessionDirectory);
        var source = $"if . {Launcher.Quote(dir + "/tab-lib.sh")} {Launcher.Quote(dir)} {Launcher.Quote(tab.Id)} {Launcher.Quote(tab.Tab.Name)}";
        var header = client.Header.Replace("\r", "");
        var match = Regex.Match(header, """^(?:"wsl\.exe"|wsl\.exe)(?: --cd "[^"\n]*")? -d (?<distro>"[^"]+"|[^ ]+) --exec bash -lic "(?:printf ready > '[^'\n]*/BoosterAI-placement-[a-f0-9]+/real-ready'\n)?""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !match.Groups["distro"].Value.Trim('"').Equals(distro, StringComparison.OrdinalIgnoreCase)
            || header[match.Length..] != source) return null;
        var created = DateTime.FromFileTimeUtc(client.Created);
        var boot = DateTimeOffset.FromUnixTimeSeconds(linux.Boot).UtcDateTime;
        if (boot > utc || utc - created < TimeSpan.FromMinutes(2)) return null;
        // A missing PID alone is ambiguous (e.g. fallback shell). Allow for startup and clock skew.
        var automatic = tab.Log.CliStartAt is > 0 && tab.Log.CliStartAt < (linux.Boot - 120) * 1000
            && created < boot.AddMinutes(-2) && (client.Child == 0 || DateTime.FromFileTimeUtc(client.ChildCreated) < boot.AddMinutes(-2));
        return new(client, tab.Tab.Name, session, tab.Id, tab.Log.Pid.Value, automatic, tab.Log.Exited);
    }

    private static string Run(string exe, params string[] args)
    {
        var r = WslHealth.Run(Prerequisites.Hidden(exe, args), TimeSpan.FromSeconds(10));
        return r.Started && !r.TimedOut && r.ExitCode == 0 ? WslHealth.Clean(r.Output) : "";
    }

    internal static List<Candidate> Scan(string distro, IReadOnlyList<TabSession.RunningTab> tabs)
    {
        var result = new List<Candidate>();
        if (!OperatingSystem.IsWindows() || Screenshot.Active || tabs.Count == 0) return result;
        var system = Environment.SystemDirectory;
        var lines = Run(Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile", "-NonInteractive",
            "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Inventory))).Split('\n');
        if (lines.Length < 2 || lines[^1] != "complete") return result;
        var wsl = Path.Combine(system, "wsl.exe");
        if (!Run(wsl, "--list", "--running", "--quiet").Split('\n').Any(line => line.Trim().Equals(distro, StringComparison.OrdinalIgnoreCase)))
            return result;
        if (ParseLinux(Run(wsl, "-d", distro, "--exec", "/bin/sh", "-c", Snapshot)) is not { } linux) return result;
        foreach (var line in lines[..^1])
        {
            var fields = line.Split(' ');
            if (fields.Length != 5 || !int.TryParse(fields[0], out var pid) || !long.TryParse(fields[1], out var time)
                || !int.TryParse(fields[2], out var child) || !long.TryParse(fields[3], out var childTime)) continue;
            var client = new Client(pid, time, child, childTime, Encoding.UTF8.GetString(Convert.FromBase64String(fields[4])));
            foreach (var tab in tabs)
                if (Match(client, tab, distro, linux, DateTime.UtcNow) is { } candidate) { result.Add(candidate); break; }
        }
        return result;
    }

    internal static bool Close(Client client)
    {
        if (!OperatingSystem.IsWindows() || Screenshot.Active) return false;
        // CIM provides microsecond precision. Pin both native handles before acting so a
        // recycled process ID cannot turn into a different target between check and kill.
        static bool Same(Process p, long created)
        {
            _ = p.Handle;
            return !p.HasExited && p.ProcessName.Equals("wsl", StringComparison.OrdinalIgnoreCase)
                && p.StartTime.ToUniversalTime().ToFileTimeUtc() / 10 == created / 10;
        }
        try
        {
            using var parent = Process.GetProcessById(client.Id);
            using var child = client.Child == 0 ? null : Process.GetProcessById(client.Child);
            if (!Same(parent, client.Created) || child is not null && !Same(child, client.ChildCreated)) return false;
            if (child is not null)
            {
                child.Kill();
                if (!child.WaitForExit(1500)) return false;
                if (parent.WaitForExit(500)) return true;
            }
            if (!parent.HasExited) parent.Kill();
            return parent.WaitForExit(1500);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

public sealed partial class MainViewModel
{
    private readonly Queue<WslTabCleanup.Candidate> _oldWslTabs = new();
    private string? _cleanupDistro;
    private int _cleanupRevision;
    public bool HasOldWslTab => _oldWslTabs.Count != 0;
    public string OldWslRisk => Loc.Get(_oldWslTabs.TryPeek(out var tab) && tab.Exited ? "oldWsl.likely" : "oldWsl.risk");
    public string OldWslTabTitle => _oldWslTabs.TryPeek(out var tab)
        ? Loc.Format("oldWsl.title", tab.Name, DateTime.ParseExact(tab.Session, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
            .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), tab.Tab[3..]) : "";

    private void RefreshOldWslTabs()
    {
        Raise(nameof(HasOldWslTab));
        Raise(nameof(OldWslTabTitle));
        Raise(nameof(OldWslRisk));
    }

    // Only on rejoin or after an explicit restart. No timer or PowerShell process per status poll.
    internal Func<string, IReadOnlyList<TabSession.RunningTab>?, Task<List<WslTabCleanup.Candidate>>>? OldWslScan { get; set; }
        = OperatingSystem.IsWindows() ? FindOldClients : null;
    internal Func<WslTabCleanup.Client, bool> CloseWslClient { get; set; } = WslTabCleanup.Close;

    internal async Task CheckOldWslTabs(string distro, IReadOnlyList<TabSession.RunningTab>? tabs = null)
    {
        if (OldWslScan is not { } scan || _disposed || distro != WslDistro
            || tabs?.All(t => t.ShellAlive) == true) return;
        var revision = ++_cleanupRevision;
        _cleanupDistro = distro;
        _oldWslTabs.Clear();
        RefreshOldWslTabs();
        var found = await scan(distro, tabs);
        if (_disposed || revision != _cleanupRevision || distro != WslDistro) return;
        foreach (var tab in found.Where(t => !t.Automatic)) _oldWslTabs.Enqueue(tab);
        RefreshOldWslTabs();
        if (found.Any(t => t.Automatic))
            await CloseOldClients(distro, revision, found.Where(t => t.Automatic).ToList());
    }

    private static Task<List<WslTabCleanup.Candidate>> FindOldClients(string distro, IReadOnlyList<TabSession.RunningTab>? tabs = null) =>
        Task.Run(() =>
        {
            try
            {
                // A fresh scan verifies every PID independently in the selected distribution.
                tabs ??= TabSession.FindRunning(TabSession.DefaultRoot, _ => null, includeEnded: true);
                return WslTabCleanup.Scan(distro, tabs);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or FormatException
                or InvalidOperationException or System.ComponentModel.Win32Exception) { return []; }
        });

    private async Task<bool> CloseOldClients(string distro, int revision, List<WslTabCleanup.Candidate> approved)
    {
        if (OldWslScan is not { } scan || distro != WslDistro || _disposed) return false;
        var current = await scan(distro, null);
        var closed = false;
        foreach (var tab in approved.Intersect(current))
        {
            if (_disposed || distro != WslDistro || revision != _cleanupRevision || MaintenanceRestart.IsBusy || WslDown.IsRestarting) break;
            closed |= await Task.Run(() => CloseWslClient(tab.Client));
        }
        return closed;
    }

    internal async Task DecideOldWslTab(bool close)
    {
        if (!_oldWslTabs.TryDequeue(out var tab)) return;
        if (!close || _cleanupDistro is not { } distro) { RefreshOldWslTabs(); return; }
        // Do not put another close button under the pointer while confirmation is being applied.
        var remaining = _oldWslTabs.ToArray();
        _oldWslTabs.Clear();
        RefreshOldWslTabs();
        var revision = _cleanupRevision;
        var closed = await CloseOldClients(distro, revision, [tab]);
        if (_disposed || revision != _cleanupRevision) return;
        foreach (var next in remaining) _oldWslTabs.Enqueue(next);
        RefreshOldWslTabs();
        if (!_disposed) ShowStatus(Loc.Get(closed ? "oldWsl.closed" : "oldWsl.skipped"));
    }

    internal void SampleOldWslTab()
    {
        _oldWslTabs.Enqueue(new(new(0, 0, 0, 0, ""), "Atlas", "20270101-090000", "tab2", 123, false));
        RefreshOldWslTabs();
    }
}

public partial class MainWindow
{
    private async void OnKeepOldWsl(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _vm.DecideOldWslTab(false);
    private async void OnCloseOldWsl(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _vm.DecideOldWslTab(true);
}
