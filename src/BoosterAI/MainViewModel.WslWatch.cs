namespace BoosterAI;

public sealed partial class MainViewModel
{
    private int _pollGeneration;
    private DateTime _nextAutomaticRestart;
    private readonly Dictionary<TabViewModel, (TabSession Session, TabTrack Track, long? Start, string Distro, string Id)> _conversations = [];
    internal Task IdentityCheck { get; private set; } = Task.CompletedTask;

    public bool AutoRecoverWsl
    {
        get => _cfg.AutoRecoverWsl;
        set
        {
            if (_cfg.AutoRecoverWsl == value) return;
            _cfg.AutoRecoverWsl = value;
            _conversations.Clear();
            Raise();
            Save();
        }
    }

    // A successful Windows file read is not proof that Linux can execute a command.
    private void CheckRuntimeHealth()
    {
        if (ProbeWsl is null || !RuntimeCheck.IsCompleted || PollClock() < _nextRuntimeCheck) return;
        var stalled = _polling && _pollDistro == WslDistro && PollClock() - _pollStarted >= WslHealth.ProbeLimit;
        if (Tabs.Any(t => t.HasOpenTerminal && t.IsRunning))
            RuntimeCheck = CheckRunningWslAsync(periodic: true);
        else if (stalled)
            RuntimeCheck = CheckRunningWslAsync(PollTask);
    }

    internal async Task CheckRunningWslAsync(Task? stalled = null, bool periodic = false)
    {
        bool Busy() => _disposed || IsStarting || IsClosingAll || WslDown.IsVisible || MaintenanceRestart.IsBusy
            || Update.IsBusy || SystemUpdate.IsBusy;
        if (Busy() || ProbeWsl is not { } probe) return;
        var distro = WslDistro;
        var active = periodic ? MaintenanceRestart.Current().Where(t => t.Row.IsRunning).ToList() : [];
        bool Current(MaintenanceTab t) => MaintenanceRestart.StillOpen(t) && t.Row.Session == t.Session
            && t.Row.Track == t.Track && t.Row.CliStartAt == t.CliStart && t.Row.IsRunning;
        bool Stale() => Busy() || distro != WslDistro || periodic && !active.Any(Current)
            || stalled is not null && (stalled.IsCompleted || stalled != PollTask || !_polling);
        _nextRuntimeCheck = PollClock().AddSeconds(30);
        var outcome = await RunWslWork(() => probe(distro));
        if (Stale()) return;
        if (outcome.Ok)
        {
            if (AutoRecoverWsl && periodic && IdentityCheck.IsCompleted)
                IdentityCheck = RememberConversations(active.Where(Current).ToList(), distro);
            return;
        }

        bool CanRecover() => periodic && AutoRecoverWsl && !MaintenanceRestart.IsVisible
            && PollClock() >= _nextAutomaticRestart && active.Any(Current);
        if (outcome.Kind == WslProbeKind.Timeout && CanRecover())
        {
            outcome = await RunWslWork(() => probe(distro));
            if (Stale() || outcome.Ok) return;
            if (outcome.Kind == WslProbeKind.Timeout && CanRecover())
            {
                var saved = MaintenanceRestart.Current().Where(t => t.Row.IsRunning).ToList();
                if (saved.Count == 0) return;
                foreach (var t in saved)
                    t.Config.ResumeSession = _conversations.TryGetValue(t.Row, out var c) && c.Distro == distro
                        && c.Session == t.Session && c.Track == t.Track && c.Start == t.CliStart ? c.Id : null;
                _nextAutomaticRestart = PollClock().AddMinutes(30);
                MaintenanceRestart.Offer(distro);
                // Discard any result from a /proc read that outlives the old VM.
                _pollGeneration++;
                _polling = false;
                await MaintenanceRestart.RestartAsync(true, recovery: saved);
                return;
            }
        }
        ShowWslDown(outcome, () => RuntimeCheck = CheckRunningWslAsync(), runtime: true);
    }

    // Snapshot IDs while WSL can still answer. Never resume the latest conversation
    // by directory: several subtabs may be using the same account and working tree.
    internal async Task RememberConversations(List<MaintenanceTab> tabs, string distro)
    {
        foreach (var row in _conversations.Keys.Where(r => !tabs.Any(t => t.Row == r)).ToList())
            _conversations.Remove(row);
        var candidates = tabs.Where(t => t.Config.Llm is "claude" or "codex" && t.Row.ShellPid > 0
            && t.CliStart is not null && !StartCommands.RunsOnce(t.Config)).ToList();
        if (candidates.Count == 0) return;
        var script = MaintenanceConversation.Batch(candidates);
        var result = await Task.Run(() => MaintenanceCommand(["-d", distro, "--exec", "/bin/sh", "-c", script], TimeSpan.FromSeconds(10)));
        if (_disposed || !AutoRecoverWsl || WslDistro != distro || result.TimedOut || !result.Started) return;
        var parts = result.Output.Replace("\r", "").Split("TAB=");
        foreach (var (t, index) in candidates.Select((t, i) => (t, i)))
        {
            if (t.Row.Session != t.Session || t.Row.Track != t.Track || t.Row.CliStartAt != t.CliStart) continue;
            _conversations.Remove(t.Row);
            if (index + 1 < parts.Length && parts[index + 1].StartsWith(index + "\n", StringComparison.Ordinal)
                && MaintenanceConversation.ReadId(parts[index + 1]) is { } id)
                _conversations[t.Row] = (t.Session, t.Track, t.CliStart, distro, id);
        }
    }
}
