using Avalonia.Threading;

namespace BoosterAI;

/// <summary>The Linux package part of the combined update prompt (<see cref="SystemUpdateViewModel"/>) for the selected distribution.</summary>
public sealed class AptUpdateViewModel : Observable, IDisposable
{
    private readonly AppConfig _cfg;
    private readonly Action _save;
    private readonly IWslUpdateSteps _steps;
    private readonly Func<DateTime> _now;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly bool _ownsProgress;
    private DispatcherTimer? _timer;
    private bool _visible, _busy, _failed, _checking, _offer, _disposed;
    private string _text = "", _details = "";
    internal event Action<string>? RestartRequired;
    internal Func<bool> MayInstall { get; set; } = () => true;
    internal AptUpdateViewModel(AppConfig cfg, Action save, IWslUpdateSteps? steps = null, Func<DateTime>? now = null, MaintenanceProgress? progress = null)
    {
        _cfg = cfg; _save = save; _steps = steps ?? new WslUpdateSteps(); _now = now ?? (() => DateTime.UtcNow);
        _ownsProgress = progress is null; Progress = progress ?? new();
    }
    /// <summary>Shared with the WSL part when combined; the owner of a shared instance resets and disposes it.</summary>
    public MaintenanceProgress Progress { get; }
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
    /// <summary>Delays between attempts of one check: a cold WSL start can fail the first probe (#608).</summary>
    internal static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60)];
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;
    internal async Task CheckAsync()
    {
        if (!_steps.Supported || _checking || IsBusy || _disposed || !MayInstall()) return;
        if (_cfg.AptDistro == Distro && !AptUpdateLogic.CheckDue(_cfg.AptStatus, _cfg.LastAptCheck, _now())) { Restore(); return; }
        _checking = true; IsVisible = false; _offer = false; Raise(nameof(CanUpdate));
        if (_cfg.AptDistro != Distro) { _cfg.AptRefreshed = null; _cfg.AptLater = null; }
        _cfg.AptDistro = Distro;
        _cfg.LastAptCheck = _now();
        _cfg.AptStatus = "checkfailed"; _cfg.AptDetails = null;
        _save();
        var distro = Distro;
        try
        {
            WslCommandResult result;
            for (var attempt = 0; ; attempt++)
            {
                result = await _steps.RunAsync(AptUpdateLogic.Args(distro, AptUpdateLogic.Probe), TimeSpan.FromSeconds(60), _lifetime.Token);
                if (_disposed || distro != Distro) return;
                if (result.ExitCode == 42 || AptUpdateLogic.Recognized(result) || attempt >= RetryDelays.Length) break;
                await Delay(RetryDelays[attempt], _lifetime.Token);
                if (_disposed || distro != Distro) return;
            }
            var recognized = AptUpdateLogic.Recognized(result);
            _cfg.AptRefreshed = AptUpdateLogic.Complete(result) ? AptUpdateLogic.FreshAt(result.Output, _now(), _cfg.AptRefreshed) : null;
            _cfg.AptStatus = result.ExitCode == 42 ? "unsupported" : !recognized ? (AptUpdateLogic.TimedOut(result) ? "checktimeout" : "checkfailed")
                : _cfg.AptRefreshed is null ? "stale"
                : AptUpdateLogic.Count(result.Output) > 0 ? "available" : "current";
            _cfg.AptCount = AptUpdateLogic.Count(result.Output);
            // Keep the evidence so a failure stays explained after a restart instead of blaming the network blindly.
            _cfg.AptDetails = !recognized && result.ExitCode != 42 ? Trim(Explain(result)) : null;
            _save();
            Restore();
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
        { if (!_disposed) { _cfg.AptDetails = Trim(e.Message); _save(); Restore(); } }
        finally { _checking = false; }
    }
    private static string Explain(WslCommandResult result)
    {
        var output = result.Output.Trim();
        if (output.Length > 0) return output;
        return !result.Started ? Loc.Get("apt.detail.notStarted") : result.TimedOut ? Loc.Get("apt.detail.timeout") : Loc.Format("apt.detail.exit", result.ExitCode);
    }
    private void Restore()
    {
        if (!WslUpdateLogic.Due(_cfg.AptLater, _now()) || _cfg.AptDistro != Distro) return;
        if (_ownsProgress) Progress.Reset();
        var status = _cfg.AptStatus ?? "failed";
        // A saved 'current' result becomes stale as soon as its freshness proof expires.
        if (status is "current" or "available" && WslUpdateLogic.Due(_cfg.AptRefreshed, _now())) status = "stale";
        _offer = status is "available" or "stale";
        Failed = status is "failed" or "unsupported" or "checkfailed" or "checktimeout";
        Text = status == "available" ? Loc.Format("apt.offer", Distro, Loc.FormatCount("apt.packages", _cfg.AptCount)) : Loc.Format("apt." + status, Distro);
        Details = Failed ? _cfg.AptDetails ?? "" : "";
        IsVisible = status != "current";
        Raise(nameof(CanUpdate)); Raise(nameof(ShowManual)); Raise(nameof(ManualCommand));
    }
    public void Later()
    { if (IsBusy) return; _cfg.AptLater = _now(); _save(); IsVisible = false; }
    internal async Task UpdateAsync(bool confirmed, string? confirmedDistro = null)
    {
        if (!confirmed || !CanUpdate || !MayInstall() || _disposed || !_steps.Supported || _cfg.AptDistro != Distro
            || confirmedDistro is not null && confirmedDistro != Distro) return;
        var distro = Distro;
        IsBusy = true; Failed = false; Details = "";
        // A failed refresh must invalidate every previous claim of freshness.
        _cfg.AptRefreshed = null; _cfg.AptStatus = "failed"; _cfg.AptDetails = null; _save();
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
            { _cfg.AptRefreshed = refreshedAt; _cfg.LastAptCheck = null; _cfg.AptDetails = null; _save(); }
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
        if (failed && _cfg.AptDistro == Distro) { _cfg.AptDetails = Details.Length > 0 ? Details : null; _save(); }
        IsVisible = true; Raise(nameof(CanUpdate)); Raise(nameof(ShowManual));
    }
    internal void ShowFake(string phase)
    { _cfg.AptDistro = Distro; _cfg.AptStatus = phase; _cfg.AptCount = 12; _cfg.AptRefreshed = phase == "available" ? _now() : null; _cfg.AptLater = null;
      _cfg.AptDetails = phase is "checkfailed" or "checktimeout" or "failed" ? Loc.Get("apt.detail.timeout") : null; Restore(); if (phase == "upgrading") { Text = Loc.Format("apt.upgrading", Distro); IsVisible = true; IsBusy = true; Progress.Fake(Text, "Hit:1 https://example.invalid stable InRelease\nReading package lists... Done\nGet:1 https://example.invalid stable sample 2.0 [128 kB]\nUnpacking sample (2.0) over (1.0) ...\nSetting up sample (2.0) ...\n", aptPackages: true); } }
    public void Dispose()
    { if (_disposed) return; _disposed = true; _timer?.Stop(); if (_ownsProgress) Progress.Dispose(); _lifetime.Cancel(); _lifetime.Dispose(); }
}
