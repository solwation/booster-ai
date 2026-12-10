using Avalonia.Threading;

namespace BoosterAI;

public sealed partial class MainViewModel
{
    public WslUpdateViewModel WslUpdate { get; }
    public AptUpdateViewModel AptUpdate { get; }
    public bool CanInstallAptUpdate => !MaintenanceRestart.IsBusy && !Update.IsBusy && !WslUpdate.IsBusy;
    public bool CanInstallAppUpdate => !MaintenanceRestart.IsBusy && !WslUpdate.IsBusy && !AptUpdate.IsBusy;
    public bool CanInstallWslUpdate => !MaintenanceRestart.IsBusy && !Update.IsBusy && !AptUpdate.IsBusy;

    private void CoordinateUpdates()
    {
        InitializeMaintenanceRestart();
        AptUpdate.RestartRequired += distro => MaintenanceRestart.Offer(distro);
        WslUpdate.RestartRequired += () => MaintenanceRestart.Offer(_cfg.WslDistro);
        AptUpdate.MayInstall = () => CanInstallAptUpdate;
        AptUpdate.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AptUpdateViewModel.IsBusy)) { Raise(nameof(CanInstallAppUpdate)); Raise(nameof(CanInstallWslUpdate)); } };
        WslUpdate.MayInstall = () => CanInstallWslUpdate;
        Update.MayInstall = () => CanInstallAppUpdate;
        WslUpdate.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WslUpdateViewModel.IsBusy)) { Raise(nameof(CanInstallAppUpdate)); Raise(nameof(CanInstallAptUpdate)); }
        };
        Update.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UpdateViewModel.IsBusy)) { Raise(nameof(CanInstallWslUpdate)); Raise(nameof(CanInstallAptUpdate)); }
        };
    }
}

/// <summary>A once-daily, nonmodal offer; only an explicit confirmation may run the updater.</summary>
public sealed class WslUpdateViewModel : Observable, IDisposable
{
    private readonly AppConfig _cfg;
    private readonly Action _save;
    private readonly IWslUpdateSteps _steps;
    private readonly Func<DateTime> _now;
    private readonly CancellationTokenSource _lifetime = new();
    private DispatcherTimer? _timer;
    private bool _visible, _busy, _offer, _failed, _checking, _disposed;
    private string _text = "", _details = "";
    private Version? _latest;

    internal WslUpdateViewModel(AppConfig cfg, Action save, IWslUpdateSteps? steps = null, Func<DateTime>? now = null)
    {
        _cfg = cfg;
        _save = save;
        _steps = steps ?? new WslUpdateSteps();
        _now = now ?? (() => DateTime.UtcNow);
    }

    public MaintenanceProgress Progress { get; } = new();
    public bool IsVisible { get => _visible; private set => Set(ref _visible, value); }
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) { Raise(nameof(CanUpdate));
        Raise(nameof(DismissText)); Raise(nameof(CanDismiss)); } } }
    public bool CanUpdate => _offer && !IsBusy;
    public bool CanDismiss => !IsBusy;
    public string DismissText => Loc.Get(_offer ? "update.later" : "update.close");
    public bool Failed { get => _failed; private set => Set(ref _failed, value); }
    public string Text { get => _text; private set => Set(ref _text, value); }
    public string Details { get => _details; private set { if (Set(ref _details, value)) Raise(nameof(HasDetails)); } }
    public bool HasDetails => Details.Length > 0;
    public string ManualCommand => WslUpdateLogic.UpdateCommand;
    internal event Action? RestartRequired;
    internal Func<bool> MayInstall { get; set; } = () => true;

    public void Start()
    {
        if (!_steps.Supported || _timer is not null || _disposed) return;
        _ = CheckAsync();
        // Also runs while the app stays in the tray. CheckAsync enforces the persisted daily interval.
        _timer = new DispatcherTimer(TimeSpan.FromHours(1), DispatcherPriority.Background, (_, _) => _ = CheckAsync());
        _timer.Start();
    }

    internal async Task CheckAsync()
    {
        if (!_steps.Supported || _checking || IsBusy || _disposed) return;
        if (!WslUpdateLogic.Due(_cfg.LastWslUpdateCheck, _now())) { RestoreOffer(); return; }
        _checking = true;
        _offer = false;
        IsVisible = false;
        Raise(nameof(CanUpdate));
        Raise(nameof(DismissText));
        _cfg.LastWslUpdateCheck = _now(); // failures also back off; never hammer WSL/network each activation
        _cfg.WslUpdateInstalled = _cfg.WslUpdateLatest = null;
        _save();
        try
        {
            var installed = await _steps.RunAsync(["--version"], TimeSpan.FromSeconds(15), _lifetime.Token);
            if (_disposed) return;
            if (!installed.Started || installed.TimedOut || installed.ExitCode != 0 || WslUpdateLogic.Installed(installed.Output) is not { } current)
            {
                ShowResult("wslUpdate.unknown", true, installed.Output);
                return;
            }
            var latest = WslUpdateLogic.Stable(await _steps.LatestAsync(_lifetime.Token));
            if (_disposed) return;
            if (latest is null) { ShowResult("wslUpdate.checkFailed", true); return; }
            _cfg.WslUpdateInstalled = current.ToString();
            _cfg.WslUpdateLatest = latest.ToString();
            _save();
            IsVisible = false;
            RestoreOffer();
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or OperationCanceledException or IOException)
        {
            if (!_disposed) ShowResult("wslUpdate.checkFailed", true);
        }
        finally { _checking = false; }
    }

    private void RestoreOffer()
    {
        if (!WslUpdateLogic.Due(_cfg.WslUpdateLater, _now())) return;
        if (WslUpdateLogic.Version(_cfg.WslUpdateInstalled) is not { } current
            || WslUpdateLogic.Version(_cfg.WslUpdateLatest) is not { } latest || latest <= current) return;
        Progress.Reset();
        _latest = latest;
        _offer = true;
        Failed = false;
        Details = "";
        Text = Loc.Format("wslUpdate.offer", current, latest);
        Raise(nameof(CanUpdate));
        Raise(nameof(DismissText));
        IsVisible = true;
    }

    public void Later()
    {
        if (IsBusy) return;
        _cfg.WslUpdateLater = _now();
        _save();
        IsVisible = false;
    }

    /// <summary>The caller shows the confirmation first. False is a hard no-op, including after a dialog closes.</summary>
    internal async Task UpdateAsync(bool confirmed)
    {
        if (!confirmed || !CanUpdate || !MayInstall() || _disposed || !_steps.Supported) return;
        IsBusy = true;
        Failed = false;
        Details = "";
        Text = Loc.Get("wslUpdate.updating");
        Progress.Start(Text);
        try
        {
            var result = await _steps.RunAsync(["--update", "--web-download"], TimeSpan.FromMinutes(10), _lifetime.Token, Progress.Append);
            if (_disposed) return;
            Progress.SetPhase(Loc.Get("maintenance.verifying"));
            var installed = await _steps.RunAsync(["--version"], TimeSpan.FromSeconds(15), _lifetime.Token, Progress.Append);
            if (_disposed) return;
            var version = installed.Started && !installed.TimedOut && installed.ExitCode == 0 ? WslUpdateLogic.Installed(installed.Output) : null;
            if (result.Started && !result.TimedOut && result.ExitCode == 3010)
            {
                if (version is not null && _latest is not null && version >= _latest) { _cfg.WslUpdateInstalled = version.ToString(); _save(); }
                ShowResult("wslUpdate.windowsReboot", false); return;
            }
            if (result.Started && !result.TimedOut && result.ExitCode is 0 or 3010 && version is not null && _latest is not null && version >= _latest)
            {
                _cfg.WslUpdateInstalled = version.ToString();
                _cfg.LastWslUpdateCheck = _now();
                _save();
                ShowResult(result.ExitCode == 3010 ? "wslUpdate.windowsReboot" : "wslUpdate.done", false);
                if (result.ExitCode != 3010 && WslUpdateLogic.RequiresRestart(result.Output)) RestartRequired?.Invoke();
            }
            else ShowResult(result.TimedOut ? "wslUpdate.timeout" : "wslUpdate.failed", true, result.Output);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            if (!_disposed) ShowResult("wslUpdate.failed", true);
        }
        finally { Progress.Complete(); IsBusy = false; }
    }

    private void ShowResult(string key, bool failed, string details = "")
    {
        _offer = false;
        Failed = failed;
        Text = Loc.Get(key);
        Progress.SetPhase(Text);
        Details = details.Length <= 2000 ? details : details[..2000] + "…";
        Raise(nameof(CanUpdate));
        Raise(nameof(DismissText));
        IsVisible = true;
    }

    internal void ShowFake(string phase)
    {
        _cfg.WslUpdateInstalled = "2.5.0.0";
        _cfg.WslUpdateLatest = "2.6.1.0";
        _cfg.WslUpdateLater = null;
        RestoreOffer();
        if (phase == "failed") ShowResult("wslUpdate.failed", true, "The requested operation requires elevation.");
        else if (phase == "done") ShowResult("wslUpdate.done", false);
        else if (phase == "updating") { Text = Loc.Get("wslUpdate.updating"); IsBusy = true; Progress.Fake(Text, "Downloading Windows Subsystem for Linux\nInstalling Windows Subsystem for Linux\n[stderr] Network retry completed.\n"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Stop();
        Progress.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
