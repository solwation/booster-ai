using Avalonia.Threading;

namespace BoosterAI;

public sealed class AptUpdateViewModel : Observable, IDisposable
{
    private readonly AppConfig _cfg;
    private readonly Action _save;
    private readonly IWslUpdateSteps _steps;
    private readonly Func<DateTime> _now;
    private readonly CancellationTokenSource _lifetime = new();
    private DispatcherTimer? _timer;
    private bool _visible, _busy, _failed, _checking, _offer, _disposed;
    private string _text = "", _details = "";
    private string? _servicingDistro;
    internal event Action<string>? RestartRequired;
    internal Func<bool> MayInstall { get; set; } = () => true;
    internal AptUpdateViewModel(AppConfig cfg, Action save, IWslUpdateSteps? steps = null, Func<DateTime>? now = null)
    { _cfg = cfg; _save = save; _steps = steps ?? new WslUpdateSteps(); _now = now ?? (() => DateTime.UtcNow); }
    public MaintenanceProgress Progress { get; } = new();
    public bool IsVisible { get => _visible; private set => Set(ref _visible, value); }
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) { Raise(nameof(CanUpdate)); Raise(nameof(CanDismiss)); } } }
    public bool CanUpdate => _offer && !IsBusy;
    public bool CanDismiss => !IsBusy;
    public bool ShowManual => Failed && _cfg.AptStatus != "unsupported";
    public bool Failed { get => _failed; private set => Set(ref _failed, value); }
    public string Text { get => _text; private set => Set(ref _text, value); }
    public string Details { get => _details; private set { if (Set(ref _details, value)) Raise(nameof(HasDetails)); } }
    public bool HasDetails => Details.Length > 0;
    public string Distro => _cfg.WslDistro;
    public string ManualCommand => AptUpdateLogic.Manual(Distro);
    public string DismissText => Loc.Get(_offer ? "update.later" : "update.close");
    public void Start()
    {
        if (!_steps.Supported || _timer is not null || _disposed) return;
        _ = CheckAsync();
        _timer = new DispatcherTimer(TimeSpan.FromHours(1), DispatcherPriority.Background, (_, _) => _ = CheckAsync());
        _timer.Start();
    }
    internal void DistroChanged()
    {
        IsVisible = false; _offer = false; Raise(nameof(CanUpdate)); Raise(nameof(ManualCommand));
        // Check the final selection on the next timer tick/start rather than launching a shell on every edit.
    }
    internal async Task CheckAsync()
    {
        if (!_steps.Supported || _checking || IsBusy || _disposed || !MayInstall()) return;
        if (_cfg.AptDistro == Distro && !WslUpdateLogic.Due(_cfg.LastAptCheck, _now())) { Restore(); return; }
        _checking = true; IsVisible = false; _offer = false; Raise(nameof(CanUpdate));
        if (_cfg.AptDistro != Distro) { _cfg.AptRefreshed = null; _cfg.AptLater = null; }
        _cfg.AptDistro = Distro;
        _cfg.LastAptCheck = _now();
        _cfg.AptStatus = "failed";
        _save();
        var distro = Distro;
        try
        {
            var result = await _steps.RunAsync(AptUpdateLogic.Args(distro, AptUpdateLogic.Probe), TimeSpan.FromSeconds(30), _lifetime.Token);
            if (_disposed || distro != Distro) return;
            _cfg.AptRefreshed = AptUpdateLogic.Complete(result) ? AptUpdateLogic.FreshAt(result.Output, _now(), _cfg.AptRefreshed) : null;
            _cfg.AptStatus = result.ExitCode == 42 ? "unsupported" : !AptUpdateLogic.Complete(result) || !AptUpdateLogic.HasSummary(result.Output) || result.Output.Contains(MaintenanceOutput.Truncated) ? "failed"
                : _cfg.AptRefreshed is null ? "stale"
                : AptUpdateLogic.Count(result.Output) > 0 ? "available" : "current";
            _cfg.AptCount = AptUpdateLogic.Count(result.Output);
            _save();
            Restore();
            if (!AptUpdateLogic.Complete(result) && result.ExitCode != 42) Details = Trim(result.Output);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
        { if (!_disposed) { Restore(); Details = Trim(e.Message); } }
        finally { _checking = false; }
    }
    private void Restore()
    {
        if (!WslUpdateLogic.Due(_cfg.AptLater, _now()) || _cfg.AptDistro != Distro) return;
        Progress.Reset();
        var status = _cfg.AptStatus ?? "failed";
        // A saved 'current' result becomes stale as soon as its freshness proof expires.
        if (status is "current" or "available" && WslUpdateLogic.Due(_cfg.AptRefreshed, _now())) status = "stale";
        _offer = status is "available" or "stale";
        Failed = status is "failed" or "unsupported";
        Text = status == "available" ? Loc.Format("apt.offer", Distro, Loc.FormatCount("apt.packages", _cfg.AptCount)) : Loc.Format("apt." + status, Distro);
        Details = "";
        IsVisible = status != "current";
        Raise(nameof(CanUpdate)); Raise(nameof(ShowManual)); Raise(nameof(DismissText)); Raise(nameof(ManualCommand));
    }
    internal bool DeferClose(Avalonia.Controls.WindowCloseReason reason, bool programmatic, bool quitRequested) =>
        TrayPolicy.AsksOnClose(reason, programmatic, quitRequested) && DeferExit();
    internal bool DeferExit()
    {
        if (!IsBusy) return false;
        Text = Loc.Format("apt.closeBlocked", _servicingDistro ?? Distro); IsVisible = true;
        return true;
    }
    public void Later()
    { if (IsBusy) return; _cfg.AptLater = _now(); _save(); IsVisible = false; }
    internal async Task UpdateAsync(bool confirmed, string? confirmedDistro = null)
    {
        if (!confirmed || !CanUpdate || !MayInstall() || _disposed || !_steps.Supported || _cfg.AptDistro != Distro
            || confirmedDistro is not null && confirmedDistro != Distro) return;
        var distro = Distro;
        _servicingDistro = distro;
        IsBusy = true; Failed = false; Details = "";
        // A failed refresh must invalidate every previous claim of freshness.
        _cfg.AptRefreshed = null; _cfg.AptStatus = "failed"; _save();
        try
        {
            Text = Loc.Format("apt.refreshing", distro);
            Progress.Start(Text);
            var refresh = await _steps.RunAsync(AptUpdateLogic.Args(distro, AptUpdateLogic.Refresh, true), TimeSpan.FromMinutes(10), _lifetime.Token, Progress.Append);
            if (_disposed) return;
            if (!AptUpdateLogic.Complete(refresh)) { Result(AptUpdateLogic.TimedOut(refresh) ? "timeout" : "failed", true, refresh.Output); return; }
            var refreshedAt = _now();
            Text = Loc.Format("apt.upgrading", distro);
            Progress.SetPhase(Text, aptPackages: true);
            var upgrade = await _steps.RunAsync(AptUpdateLogic.Args(distro, AptUpdateLogic.Upgrade, true), TimeSpan.FromMinutes(30), _lifetime.Token, Progress.Append);
            if (_disposed) return;
            if (!AptUpdateLogic.Ok(upgrade)) { Result(AptUpdateLogic.TimedOut(upgrade) ? "timeout" : "failed", true, upgrade.Output); return; }
            if (distro == Distro && _cfg.AptDistro == distro)
            { _cfg.AptRefreshed = refreshedAt; _cfg.LastAptCheck = null; _save(); }
            var reboot = upgrade.Output.Contains("BOOSTER_REBOOT_REQUIRED");
            Result(reboot ? "reboot" : "done", false, upgrade.Output);
            if (reboot) RestartRequired?.Invoke(distro);
        }
        catch (OperationCanceledException) { if (!_disposed) Result("failed", true); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { Result("failed", true, e.Message); }
        finally { Progress.Complete(); IsBusy = false; if (distro != Distro) IsVisible = false; }
    }
    private static string Trim(string value) => value.Length > 2000 ? "…" + value[^2000..] : value;
    private void Result(string status, bool failed, string details = "")
    {
        if (_disposed) return;
        _offer = false; Failed = failed; Text = Loc.Format("apt." + status, Distro); Progress.SetPhase(Text); Details = Trim(details);
        IsVisible = true; Raise(nameof(CanUpdate)); Raise(nameof(ShowManual)); Raise(nameof(DismissText));
    }
    internal void ShowFake(string phase)
    { _cfg.AptDistro = Distro; _cfg.AptStatus = phase; _cfg.AptCount = 12; _cfg.AptRefreshed = phase == "available" ? _now() : null; _cfg.AptLater = null; Restore(); if (phase == "upgrading") { Text = Loc.Format("apt.upgrading", Distro); IsVisible = true; IsBusy = true; Progress.Fake(Text, "Hit:1 https://example.invalid stable InRelease\nReading package lists... Done\nGet:1 https://example.invalid stable sample 2.0 [128 kB]\nUnpacking sample (2.0) over (1.0) ...\nSetting up sample (2.0) ...\n", aptPackages: true); } }
    public void Dispose()
    { if (_disposed) return; _disposed = true; _timer?.Stop(); Progress.Dispose(); _lifetime.Cancel(); _lifetime.Dispose(); }
}
