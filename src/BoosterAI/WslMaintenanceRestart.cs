using Avalonia.Threading;

namespace BoosterAI;

/// <summary>Explicit maintenance restart, with a cancellable idle queue and a retryable recovery ledger.</summary>
public sealed class WslMaintenanceRestart : Observable, IDisposable
{
    private bool _visible, _busy, _waiting, _disposed, _stopped, _retry;
    private string _text = "", _details = "";
    private DispatcherTimer? _timer;
    private IReadOnlyList<MaintenanceTab> _saved = [];
    private readonly List<string> _manual = [];
    internal Func<string, bool> TargetUnchanged { get; set; } = _ => true;
    internal Func<bool> MayStart { get; set; } = () => true;
    internal Func<IReadOnlyList<MaintenanceTab>> Current { get; set; } = () => [];
    internal Func<MaintenanceTab, bool> StillOpen { get; set; } = _ => true;
    internal Func<MaintenanceTab, bool> Idle { get; set; } = _ => false;
    internal Func<IReadOnlyList<MaintenanceTab>, Task<bool>> FinalIdle { get; set; } = _ => Task.FromResult(true);
    internal Func<MaintenanceTab, Task<MaintenanceTab>> Capture { get; set; } = t => Task.FromResult(t);
    internal Func<Task<string>> Stop { get; set; } = () => Task.FromResult("");
    internal Func<string, Task<string>> Probe { get; set; } = _ => Task.FromResult("");
    internal Action<MaintenanceTab> LeaveStopped { get; set; } = _ => { };
    internal Func<MaintenanceTab, Task<string>> Reopen { get; set; } = _ => Task.FromResult("");
    internal Action<bool> LockStarts { get; set; } = _ => { };
    internal Func<bool> ExternalIdle { get; set; } = () => true;
    internal Func<string> RestoreShells { get; set; } = () => "";
    internal Func<string> ShellNames { get; set; } = () => "";
    internal Action Persist { get; set; } = () => { };
    internal string Distro { get; private set; } = "";
    public bool IsVisible { get => _visible; private set => Set(ref _visible, value); }
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) { Raise(nameof(CanAct)); Raise(nameof(CanRetry)); Raise(nameof(CanClose)); } } }
    public bool IsWaiting { get => _waiting; private set { if (Set(ref _waiting, value)) { Raise(nameof(CanAct)); Raise(nameof(CanClose)); } } }
    public bool CanClose => !IsBusy && !IsWaiting;
    public void Dismiss()
    {
        if (!CanClose) return;
        IsVisible = false;
        _retry = _stopped = false;
        _saved = [];
        _manual.Clear();
        Raise(nameof(CanRetry)); Raise(nameof(CanAct));
    }
    private bool CheckTarget()
    {
        if (TargetUnchanged(Distro)) return true;
        Failure(Loc.Format("maintenanceRestart.targetChanged", Distro));
        return false;
    }
    public bool CanAct => !IsBusy && !IsWaiting && !_stopped;
    public bool CanRetry => !IsBusy && _retry;
    public string Text { get => _text; private set => Set(ref _text, value); }
    public string Details { get => _details; private set => Set(ref _details, value); }

    internal void Offer(string distro)
    {
        if (_disposed || IsBusy || IsWaiting || _retry) return;
        _stopped = false;
        _saved = [];
        _manual.Clear();
        Raise(nameof(CanAct));
        Distro = distro;
        Text = Loc.Format("maintenanceRestart.offer", distro);
        Details = "";
        IsVisible = true;
    }

    internal string Affected => string.Join("\n", Current().Select(t => t.Config.Name).Concat(ShellNames().Length > 0 ? new[] { ShellNames() } : Array.Empty<string>()));
    internal void Wait(bool confirmed)
    {
        if (!confirmed || !IsVisible || !CanAct || !MayStart() || _disposed) return;
        if (!CheckTarget()) return;
        IsWaiting = true;
        Text = Loc.Get("maintenanceRestart.waiting");
        _timer ??= new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => _ = TickAsync());
        _timer.Start();
        _ = TickAsync();
    }
    public void CancelWait()
    {
        if (!IsWaiting) return;
        _timer?.Stop();
        IsWaiting = false;
        Text = Loc.Format("maintenanceRestart.offer", Distro);
    }
    internal Task TickAsync()
    {
        if (IsWaiting && !IsBusy && !CheckTarget()) return Task.CompletedTask;
        return IsWaiting && !IsBusy && MayStart() && ExternalIdle() && Current().All(Idle) ? RestartAsync(true, true) : Task.CompletedTask;
    }

    private bool _emergency;

    internal async Task RestartAsync(bool confirmed, bool whenIdle = false, IReadOnlyList<MaintenanceTab>? recovery = null)
    {
        if (!confirmed || !IsVisible || IsBusy || _disposed || !MayStart() || _stopped || whenIdle && !IsWaiting) return;
        if (!CheckTarget()) return;
        IsBusy = true;
        LockStarts(true);
        try
        {
            _emergency = recovery is not null;
            var current = recovery ?? Current();
            if (whenIdle && (!ExternalIdle() || !current.All(Idle))) return;
            Text = Loc.Get("maintenanceRestart.saving");
            var saved = new List<MaintenanceTab>();
            foreach (var tab in current)
            {
                if (!StillOpen(tab)) continue;
                saved.Add(_emergency ? tab : await Capture(tab));
                if (_disposed || whenIdle && !IsWaiting || !CheckTarget()) return;
            }
            var finalIdle = !whenIdle || await FinalIdle(saved.Where(StillOpen).ToList());
            if (_disposed || whenIdle && !IsWaiting || !CheckTarget()) return;
            if (!finalIdle) { Text = Loc.Get("maintenanceRestart.waiting"); return; }
            // Capture can block. Never rely on the idle state that originally released the queue.
            if (whenIdle && (!ExternalIdle() || !Current().All(Idle) || Current().Any(t => !saved.Any(s => s.Row == t.Row))))
            { Text = Loc.Get("maintenanceRestart.waiting"); return; }
            _saved = saved.Where(StillOpen).ToList();
            Persist(); // configurations, pane identities/layout and focus are durable before the destructive step
            if (!CheckTarget()) return; // Save can import changed settings from another instance.
            _timer?.Stop();
            IsWaiting = false;
            Text = Loc.Get("maintenanceRestart.stopping");
            var error = await Stop();
            if (_disposed) return;
            if (error.Length > 0) { Failure(error); return; }
            _stopped = true;
            await RecoverAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        { if (!_disposed) Failure(e.Message); }
        finally { LockStarts(false); IsBusy = false; Raise(nameof(CanAct)); }
    }

    internal async Task RetryAsync()
    {
        if (!CanRetry || _disposed || !MayStart()) return;
        if (!_stopped) { _retry = false; await RestartAsync(true); return; }
        IsBusy = true;
        LockStarts(true);
        try { await RecoverAsync(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        { if (!_disposed) Failure(e.Message); }
        finally { LockStarts(false); IsBusy = false; }
    }

    private async Task RecoverAsync()
    {
        Text = Loc.Get("maintenanceRestart.starting");
        var error = await Probe(Distro);
        if (_disposed) return;
        if (error.Length > 0) { Failure(error); return; }
        var shellError = RestoreShells();
        var pending = new List<MaintenanceTab>();
        var errors = new List<string>();
        if (shellError.Length > 0) errors.Add(shellError);
        foreach (var saved in _saved)
        {
            if (!StillOpen(saved)) continue;
            // A maintenance restart never reruns a one-shot command, even when the terminal was still open.
            if (_emergency && saved.Config.Llm != Catalog.ShellOnly && saved.Config.ResumeSession is null && !StartCommands.RunsOnce(saved.Config))
            {
                LeaveStopped(saved);
                _manual.Add(saved.Config.Name + ": " + Loc.Get("maintenanceRestart.missingId"));
                continue;
            }
            if (StartCommands.RunsOnce(saved.Config))
            {
                LeaveStopped(saved);
                _manual.Add(saved.Config.Name + ": " + Loc.Get("maintenanceRestart.oneShot"));
                continue;
            }
            try { error = await Reopen(saved); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { error = e.Message; }
            if (_disposed) return;
            if (error.Length > 0) { pending.Add(saved); errors.Add(saved.Config.Name + ": " + error); }
        }
        _saved = pending;
        _retry = pending.Count > 0 || shellError.Length > 0;
        Details = string.Join("\n", errors.Concat(_manual));
        Text = Loc.Get(_retry ? "maintenanceRestart.partial" : _manual.Count > 0 ? (_emergency ? "maintenanceRestart.recoveryManual" : "maintenanceRestart.manual") : "maintenanceRestart.done");
        Raise(nameof(CanRetry));
    }
    private void Failure(string error)
    {
        _timer?.Stop();
        IsWaiting = false;
        _retry = true;
        Text = Loc.Get("maintenanceRestart.failed");
        Details = error;
        Raise(nameof(CanRetry));
    }
    internal void ShowFake(string phase)
    {
        Offer("Ubuntu");
        if (phase == "waiting") { IsWaiting = true; Text = Loc.Get("maintenanceRestart.waiting"); }
        else if (phase == "done") { _stopped = true; Text = Loc.Get("maintenanceRestart.done"); Raise(nameof(CanAct)); }
        else if (phase == "partial") { _stopped = true; Failure("Atlas: " + Loc.Get("maintenanceRestart.noAnswer")); Text = Loc.Get("maintenanceRestart.partial"); }
    }
    public void Dispose() { _disposed = true; _timer?.Stop(); }
}

/// <summary>The same row is retained; no reconstruction of project/subtab identities or pane assignments.</summary>
internal sealed record MaintenanceTab(TabViewModel Row, TabConfig Config, TabSession Session, TabTrack Track, long? CliStart,
    ResumeCandidate? Context = null, long CloseVersion = 0);
