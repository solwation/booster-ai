using System.ComponentModel;

namespace BoosterAI;

public sealed partial class MainViewModel
{
    public SystemUpdateViewModel SystemUpdate { get; }
    public bool CanInstallSystemUpdate => !MaintenanceRestart.IsBusy && !Update.IsBusy && !SystemUpdate.IsBusy;
    public bool CanInstallAppUpdate => !MaintenanceRestart.IsBusy && !SystemUpdate.IsBusy;

    private void CoordinateUpdates()
    {
        InitializeMaintenanceRestart();
        SystemUpdate.RestartRequired += distro => MaintenanceRestart.Offer(distro);
        SystemUpdate.MayInstall = () => !MaintenanceRestart.IsBusy && !Update.IsBusy;
        Update.MayInstall = () => CanInstallAppUpdate;
        SystemUpdate.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemUpdateViewModel.IsBusy)) { Raise(nameof(CanInstallAppUpdate)); Raise(nameof(CanInstallSystemUpdate)); }
        };
        Update.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UpdateViewModel.IsBusy)) Raise(nameof(CanInstallSystemUpdate));
        };
    }
}

/// <summary>What one confirmation approved: the WSL runtime, the packages of one distribution, or both.</summary>
internal sealed record SystemUpdatePlan(bool Wsl, string? AptDistro)
{
    internal int Count => (Wsl ? 1 : 0) + (AptDistro is null ? 0 : 1);
}

/// <summary>
/// One update prompt for the WSL runtime and the Linux packages of the selected distribution (#467): lists what needs
/// updating with Now/Later, runs every approved part in turn (WSL first, since packages run inside it) with one progress
/// and one outcome. The parts keep their own daily checks, pauses and commands; this view model only combines them, so a
/// later modal window can bind to it unchanged. Nonmodal and never automatic: only a confirmed plan runs.
/// </summary>
public sealed class SystemUpdateViewModel : Observable, IDisposable
{
    private bool _running, _visible, _failed, _disposed;
    private int _step, _steps;
    private string _heading = "", _text = "", _failureText = "", _details = "", _manual = "";
    private string? _notice, _restart;

    internal SystemUpdateViewModel(AppConfig cfg, Action save, IWslUpdateSteps? steps = null, Func<DateTime>? now = null)
        : this(p => new WslUpdateViewModel(cfg, save, steps, now, p), p => new AptUpdateViewModel(cfg, save, steps, now, p)) { }

    internal SystemUpdateViewModel(Func<MaintenanceProgress, WslUpdateViewModel> wsl, Func<MaintenanceProgress, AptUpdateViewModel> apt)
    {
        Wsl = wsl(Progress);
        Apt = apt(Progress);
        Wsl.MayInstall = () => MayInstall() && !Apt.IsBusy;
        Apt.MayInstall = () => MayInstall() && !Wsl.IsBusy;
        Wsl.RestartRequired += () => RequestRestart(null);
        Apt.RestartRequired += RequestRestart;
        Wsl.PropertyChanged += PartChanged;
        Apt.PropertyChanged += PartChanged;
    }

    public WslUpdateViewModel Wsl { get; }
    public AptUpdateViewModel Apt { get; }
    /// <summary>Shared by both parts, so one confirmed run shows one output.</summary>
    public MaintenanceProgress Progress { get; } = new();
    internal Func<bool> MayInstall { get; set; } = () => true;
    /// <summary>A WSL restart requested by any part, offered once after the whole run.</summary>
    internal event Action<string>? RestartRequired;

    public bool IsBusy => _running || Wsl.IsBusy || Apt.IsBusy;
    public bool IsVisible { get => _visible; private set => Set(ref _visible, value); }
    public bool CanUpdate => !IsBusy && (Wsl.CanUpdate || Apt.CanUpdate);
    public bool CanDismiss => !IsBusy;
    public string DismissText => Loc.Get(CanUpdate ? "update.later" : "update.close");
    /// <summary>"Updates available:", the step of a run, or why an exit waits.</summary>
    public string Heading { get => _heading; private set { if (Set(ref _heading, value)) Raise(nameof(HasHeading)); } }
    public bool HasHeading => Heading.Length > 0;
    /// <summary>What needs updating (one line per part), the running step, or the parts' successful outcomes.</summary>
    public string Text { get => _text; private set { if (Set(ref _text, value)) Raise(nameof(HasText)); } }
    public bool HasText => Text.Length > 0;
    /// <summary>The parts that failed (a check or the update), shown as errors.</summary>
    public string FailureText { get => _failureText; private set => Set(ref _failureText, value); }
    public bool Failed { get => _failed; private set => Set(ref _failed, value); }
    public string Details { get => _details; private set { if (Set(ref _details, value)) Raise(nameof(HasDetails)); } }
    public bool HasDetails => Details.Length > 0;
    /// <summary>The manual fallback command of every failed part, one per line.</summary>
    public string ManualCommand { get => _manual; private set { if (Set(ref _manual, value)) Raise(nameof(ShowManual)); } }
    public bool ShowManual => ManualCommand.Length > 0 && !IsBusy;
    public bool ShowHelp => Wsl.IsVisible && Wsl.Failed && !IsBusy;

    public void Start() { Wsl.Start(); Apt.Start(); }

    /// <summary>The parts that Now would run, captured before the confirmation so a later change cannot widen it.</summary>
    internal SystemUpdatePlan Plan() => new(Wsl.CanUpdate, Apt.CanUpdate ? Apt.Distro : null);

    /// <summary>The caller shows the confirmation of <paramref name="plan"/> first. False is a hard no-op.</summary>
    internal async Task UpdateAsync(bool confirmed, SystemUpdatePlan plan)
    {
        if (!confirmed || IsBusy || _disposed || plan.Count == 0 || !MayInstall()) return;
        var wsl = plan.Wsl && Wsl.CanUpdate;
        var apt = plan.AptDistro is not null && Apt.CanUpdate && Apt.Distro == plan.AptDistro;
        if (!wsl && !apt) return;
        _steps = (wsl ? 1 : 0) + (apt ? 1 : 0);
        _step = 0;
        _notice = _restart = null;
        Progress.Reset();
        Progress.Chained = true;
        _running = true; // each step below refreshes the prompt with its number
        try
        {
            // WSL first: the package step runs inside WSL, and a runtime that will not update still leaves the old one working.
            if (wsl) { _step++; Refresh(); await Wsl.UpdateAsync(true); }
            if (apt && !_disposed) { _step++; Refresh(); await Apt.UpdateAsync(true, plan.AptDistro); }
        }
        finally
        {
            Progress.Chained = false;
            Progress.SetPhase(""); // the outcome is the prompt's text; the output button keeps only its label
            _notice = null;
            SetRunning(false);
            if (_restart is { } distro && !_disposed) { _restart = null; RestartRequired?.Invoke(distro); }
        }
    }

    public void Later()
    {
        if (IsBusy) return;
        if (Wsl.IsVisible) Wsl.Later();
        if (Apt.IsVisible) Apt.Later();
    }

    internal bool DeferClose(Avalonia.Controls.WindowCloseReason reason, bool programmatic, bool quitRequested) =>
        TrayPolicy.AsksOnClose(reason, programmatic, quitRequested) && DeferExit();

    /// <summary>A normal close or tray Quit waits while servicing runs; minimizing keeps it running.</summary>
    internal bool DeferExit()
    {
        if (!IsBusy) return false;
        _notice = Loc.Get("systemUpdate.closeBlocked");
        Refresh();
        return true;
    }

    internal void DistroChanged() => Apt.DistroChanged();

    // The package part names the distribution it serviced; the WSL runtime part restarts the selected one.
    private void RequestRestart(string? distro)
    {
        if (!_running) { RestartRequired?.Invoke(distro ?? Apt.Distro); return; }
        if (distro is not null || _restart is null) _restart = distro ?? Apt.Distro;
    }

    private void SetRunning(bool value)
    {
        if (_running == value) return;
        _running = value;
        Refresh();
    }

    private void PartChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (_disposed) return;
        var busy = IsBusy;
        var parts = new (bool Visible, bool Offer, bool Failed, bool Busy, string Text, string Details, string Manual)[]
        {
            (Wsl.IsVisible, Wsl.CanUpdate, Wsl.Failed, Wsl.IsBusy, Wsl.Text, Wsl.Details, Wsl.Failed ? Wsl.ManualCommand : ""),
            (Apt.IsVisible, Apt.CanUpdate, Apt.Failed, Apt.IsBusy, Apt.Text, Apt.Details, Apt.ShowManual ? Apt.ManualCommand : ""),
        };
        var shown = parts.Where(p => p.Visible || p.Busy).ToList();
        var offers = shown.Where(p => p.Offer && !busy).ToList();
        if (busy)
        {
            Heading = _notice ?? (_steps > 1 ? Loc.Format("systemUpdate.step", _step, _steps) : "");
            // The running part's phase is the progress label; the text only keeps earlier parts' outcomes, so nothing repeats.
            Text = string.Join("\n", shown.Where(p => !p.Busy && !p.Failed && !p.Offer).Select(p => p.Text));
        }
        else
        {
            Heading = offers.Count > 0 ? Loc.Get("systemUpdate.heading") : "";
            Text = string.Join("\n", shown.Where(p => !p.Failed).Select(p => p.Offer ? "• " + p.Text : p.Text));
        }
        var failed = shown.Where(p => p.Failed && !p.Busy).ToList();
        FailureText = string.Join("\n", failed.Select(p => p.Text));
        Failed = failed.Count > 0;
        Details = string.Join("\n\n", shown.Where(p => !p.Busy && p.Details.Length > 0).Select(p => p.Details));
        ManualCommand = string.Join("\n", failed.Where(p => p.Manual.Length > 0).Select(p => p.Manual));
        var visible = busy || shown.Count > 0;
        if (!visible && IsVisible) Progress.Reset(); // a dismissed or replaced outcome does not keep stale output
        IsVisible = visible;
        Raise(nameof(IsBusy)); Raise(nameof(CanUpdate)); Raise(nameof(CanDismiss)); Raise(nameof(DismissText));
        Raise(nameof(ShowManual)); Raise(nameof(ShowHelp));
    }

    /// <summary>Screenshot states without any WSL command: each phase as the part's own fake, combined as a run would show it.</summary>
    internal void ShowFake(string? wslPhase, string? aptPhase)
    {
        if (aptPhase is not null) Apt.ShowFake(aptPhase);
        if (wslPhase is not null) Wsl.ShowFake(wslPhase);
        if (wslPhase == "updating" || aptPhase == "upgrading")
        {
            _steps = (wslPhase is null ? 0 : 1) + (aptPhase is null ? 0 : 1);
            _step = wslPhase == "updating" ? 1 : _steps;
            _running = true;
        }
        Refresh();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Wsl.Dispose();
        Apt.Dispose();
        Progress.Dispose();
    }
}
