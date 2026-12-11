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
/// #468: Now opens the update window over the main window (<see cref="IsWindowOpen"/>): the confirmation, then the run with its
/// phases, live output and outcome. While it is open the rest of the main window is locked; it closes only on Cancel before the
/// run or Close after it, never while a part runs.
/// </summary>
public sealed class SystemUpdateViewModel : Observable, IDisposable
{
    private bool _running, _visible, _failed, _disposed;
    private int _step, _steps;
    private string _heading = "", _text = "", _failureText = "", _details = "", _manual = "";
    private string? _notice, _restart;
    private WindowStage _window;
    private SystemUpdatePlan? _windowPlan;

    /// <summary>The update window (#468): closed, asking for confirmation, or showing the run and then its outcome.</summary>
    private enum WindowStage { Closed, Confirm, Run }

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
    public string ManualCommand { get => _manual; private set { if (Set(ref _manual, value)) { Raise(nameof(ShowManual)); Raise(nameof(ManualLabel)); } } }
    public bool ShowManual => ManualCommand.Length > 0 && !IsBusy;
    public string ManualLabel => Loc.Get(ManualCommand.Contains('\n') ? "systemUpdate.window.manuals" : "systemUpdate.window.manual");
    public bool ShowHelp => Wsl.IsVisible && Wsl.Failed && !IsBusy;

    /// <summary>The nonmodal prompt; hidden while the update window shows the same update (#468).</summary>
    public bool ShowPrompt => IsVisible && !IsWindowOpen;
    /// <summary>The update window over the main window (#468); the rest of the main window is locked while it is open.</summary>
    public bool IsWindowOpen => _window != WindowStage.Closed;
    public bool IsConfirming => _window == WindowStage.Confirm;
    public bool IsRunView => _window == WindowStage.Run;
    /// <summary>Cancel before the run, Close after it; nothing closes the window while a part runs.</summary>
    public bool CanCloseWindow => IsWindowOpen && !IsBusy;
    public bool ShowWindowClose => IsRunView && !IsBusy;
    public string WindowTitle => Loc.Get(IsConfirming ? "systemUpdate.confirm.heading" : "systemUpdate.window.title");
    /// <summary>The confirmation's commands, one per approved part, and what each part does.</summary>
    public string ConfirmCodeLabel => Loc.Get(_windowPlan?.Count > 1 ? "systemUpdate.confirm.codes" : "systemUpdate.confirm.code");
    public string ConfirmCommands => _windowPlan is { } plan ? string.Join("\n", Commands(plan)) : "";
    public string ConfirmDetails => _windowPlan is { } plan ? string.Join("\n\n", ConfirmLines(plan)) : "";

    internal static IEnumerable<string> Commands(SystemUpdatePlan plan)
    {
        if (plan.Wsl) yield return WslUpdateLogic.UpdateCommand;
        if (plan.AptDistro is { } distro) yield return AptUpdateLogic.Manual(distro);
    }

    private static IEnumerable<string> ConfirmLines(SystemUpdatePlan plan)
    {
        if (plan.Wsl) yield return Loc.Get("systemUpdate.confirm.wsl");
        if (plan.AptDistro is { } distro) yield return Loc.Format("systemUpdate.confirm.apt", distro);
    }

    /// <summary>Now (#468): opens the update window with the confirmation of what Now would run. False when nothing may run.</summary>
    internal bool OpenWindow()
    {
        if (IsWindowOpen || !CanUpdate || !MayInstall() || _disposed) return false;
        _windowPlan = Plan();
        SetWindow(WindowStage.Confirm);
        return true;
    }

    /// <summary>The window's Update: runs the plan confirmed there. A plan that can no longer run closes the window unchanged.</summary>
    internal async Task ConfirmWindowAsync()
    {
        if (!IsConfirming || _windowPlan is not { } plan) return;
        SetWindow(WindowStage.Run);
        if (!await UpdateAsync(true, plan)) SetWindow(WindowStage.Closed);
    }

    /// <summary>
    /// Cancel keeps the prompt as it was; Close after the run dismisses the outcome it showed, as the prompt's Close did.
    /// False while a part runs: the window cannot be closed then.
    /// </summary>
    internal bool CloseWindow()
    {
        if (!CanCloseWindow) return false;
        var ran = IsRunView;
        SetWindow(WindowStage.Closed);
        if (ran) Later();
        return true;
    }

    private void SetWindow(WindowStage stage)
    {
        if (_window == stage) return;
        _window = stage;
        if (stage == WindowStage.Closed) _windowPlan = null;
        foreach (var name in new[] { nameof(IsWindowOpen), nameof(IsConfirming), nameof(IsRunView), nameof(CanCloseWindow), nameof(ShowWindowClose),
            nameof(WindowTitle), nameof(ConfirmCodeLabel), nameof(ConfirmCommands), nameof(ConfirmDetails), nameof(ShowPrompt) }) Raise(name);
    }

    public void Start() { Wsl.Start(); Apt.Start(); }

    /// <summary>The parts that Now would run, captured before the confirmation so a later change cannot widen it.</summary>
    internal SystemUpdatePlan Plan() => new(Wsl.CanUpdate, Apt.CanUpdate ? Apt.Distro : null);

    /// <summary>The caller shows the confirmation of <paramref name="plan"/> first. False is a hard no-op. True when a part ran.</summary>
    internal async Task<bool> UpdateAsync(bool confirmed, SystemUpdatePlan plan)
    {
        if (!confirmed || IsBusy || _disposed || plan.Count == 0 || !MayInstall()) return false;
        var wsl = plan.Wsl && Wsl.CanUpdate;
        var apt = plan.AptDistro is not null && Apt.CanUpdate && Apt.Distro == plan.AptDistro;
        if (!wsl && !apt) return false;
        _steps = (wsl ? 1 : 0) + (apt ? 1 : 0);
        _step = 0;
        _notice = _restart = null;
        Progress.Reset();
        Progress.Chained = true;
        _running = true; // each step below refreshes the prompt with its number
        try
        {
            // WSL first: the package step runs inside WSL, and a runtime that will not update still leaves the old one working.
            if (wsl) { _step++; Refresh(); var run = Wsl.UpdateAsync(true); ShowOutput(IsRunView); await run; }
            if (apt && !_disposed) { _step++; Refresh(); var open = Progress.IsOpen; var run = Apt.UpdateAsync(true, plan.AptDistro); ShowOutput(IsRunView && (open || !wsl)); await run; }
        }
        finally
        {
            Progress.Chained = false;
            Progress.SetPhase(""); // the outcome is the prompt's text; the output button keeps only its label
            _notice = null;
            SetRunning(false);
            if (_restart is { } distro && !_disposed) { _restart = null; RestartRequired?.Invoke(distro); }
        }
        return true;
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

    /// <summary>The update window shows the live output from the start of a part (#468); a part's start may have closed it.</summary>
    private void ShowOutput(bool open)
    {
        if (!open || Progress.IsOpen) return;
        Progress.IsOpen = true;
        Progress.IsPinned = true;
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
        Raise(nameof(ShowManual)); Raise(nameof(ShowHelp)); Raise(nameof(ShowPrompt)); Raise(nameof(CanCloseWindow)); Raise(nameof(ShowWindowClose));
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

    /// <summary>Screenshots (#468): the update window over the faked state, asking for confirmation or showing the run or its outcome.</summary>
    internal void ShowFakeWindow(string stage)
    {
        if (stage is not ("confirm" or "run")) throw new ArgumentException("Unknown --fake-system-update-window: " + stage + " (confirm or run)");
        _windowPlan = stage == "confirm" ? Plan() : null;
        SetWindow(stage == "confirm" ? WindowStage.Confirm : WindowStage.Run);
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
