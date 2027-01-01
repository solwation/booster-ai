using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>What the quick WSL check before a start found (#389).</summary>
public enum WslProbeKind
{
    /// <summary>The distribution answered.</summary>
    Ok,
    /// <summary>wsl.exe did not answer within the limit (a hung or crashed WSL).</summary>
    Timeout,
    /// <summary>The executable was not found.</summary>
    NotFound,
    /// <summary>WSL answered, but the configured distribution does not exist.</summary>
    DistroMissing,
    /// <summary>wsl.exe answered with an error (its error code when it printed one, otherwise the exit code).</summary>
    Error,
}

/// <summary>One finished command: whether it started, whether it ran past its limit, its exit code, output and time.</summary>
public sealed record WslCommandResult(bool Started, bool TimedOut, int ExitCode, string Output, TimeSpan Elapsed)
{
    public int? StartError { get; init; }
}

/// <summary>The outcome of the WSL check (#389); <see cref="Diagnostics"/> is the copyable report a failed check collects.</summary>
public sealed record WslProbeOutcome(WslProbeKind Kind, string Distro, TimeSpan Elapsed, int? ExitCode = null, string? Code = null)
{
    public bool Ok => Kind == WslProbeKind.Ok;
    public string? Command { get; init; }

    /// <summary>The short diagnostic: the check, <c>wsl --status</c>, <c>wsl -l -v</c> and the times; "" when none was collected.</summary>
    public string Diagnostics { get; init; } = "";

    /// <summary>A cause that replaces the one the kind gives, such as a <c>wsl --shutdown</c> that failed.</summary>
    public string? Reason { get; init; }

    public static WslProbeOutcome Answered(string distro, TimeSpan elapsed) => new(WslProbeKind.Ok, distro, elapsed, 0);

    /// <summary>The cause in one Swedish (or English) sentence.</summary>
    public string Cause => Reason ?? Kind switch
    {
        WslProbeKind.Ok => Loc.Get("wslDown.cause.ok"),
        WslProbeKind.Timeout => Loc.Format("wslDown.cause.timeout", WslHealth.Seconds(Elapsed)),
        WslProbeKind.NotFound => Loc.Get("wslDown.cause.notFound"),
        WslProbeKind.DistroMissing => Loc.Format("wslDown.cause.distroMissing", Distro),
        _ => Code is { } code ? Loc.Format("wslDown.cause.errorCode", code) : Loc.Format("wslDown.cause.exitCode", WslHealth.ExitCodeText(ExitCode ?? -1)),
    };
}

/// <summary>
/// The quick check before WSL tabs start (#389): one trivial command in the configured distribution with a time limit, and on
/// failure a short diagnostic. Windows only; every process runs hidden and is killed with its tree at the limit.
/// </summary>
public static partial class WslHealth
{
    /// <summary>How long the check waits for the distribution: a cold WSL boots first, which normally takes a few seconds.</summary>
    public static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(20);

    /// <summary>How long each diagnostic command may take; a hung WSL makes them hang too.</summary>
    public static readonly TimeSpan DiagnosticLimit = TimeSpan.FromSeconds(5);

    /// <summary>How long <c>wsl --shutdown</c> may take.</summary>
    public static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(60);

    /// <summary>The check's command line: a shell in the distribution that exits at once.</summary>
    public static string[] ProbeArgs(string distro) => ["-d", distro, "--exec", "/bin/sh", "-c", "exit 0"];

    [GeneratedRegex(@"(?:Error code|Felkod|Fehlercode|Code d'erreur|Código de error)\s*:\s*(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorCodeLine();

    [GeneratedRegex(@"\b(?:WSL_E_\w+|E_\w+|0x[0-9A-Fa-f]{8})\b")]
    private static partial Regex ErrorCodeToken();

    /// <summary>
    /// Classifies a finished check: file or path not found, other launch failure, timeout, or exit 0 for an answer. Otherwise the
    /// error code wsl.exe printed (its "Error code:" line, or a WSL_E_/0x token), with WSL_E_DISTRO_NOT_FOUND as a missing
    /// distribution; without one, the exit code.
    /// </summary>
    public static WslProbeOutcome Classify(WslCommandResult result, string distro)
    {
        if (!result.Started)
        {
            // Access denied and resource failures are not evidence that WSL is missing (#601).
            if (result.StartError is int error and not (2 or 3)) // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND
                return new(WslProbeKind.Error, distro, result.Elapsed, Code: $"Win32 {error}")
                {
                    Reason = $"wsl.exe (Win32 {error}) {new System.ComponentModel.Win32Exception(error).Message}",
                };
            return new(WslProbeKind.NotFound, distro, result.Elapsed);
        }
        if (result.TimedOut) return new(WslProbeKind.Timeout, distro, result.Elapsed);
        if (result.ExitCode == 0) return WslProbeOutcome.Answered(distro, result.Elapsed);
        var text = Clean(result.Output);
        var code = ErrorCodeLine().Match(text) is { Success: true } line ? line.Groups[1].Value.TrimEnd('.')
            : ErrorCodeToken().Match(text) is { Success: true } token ? token.Value : null;
        var missing = code?.Contains("DISTRO_NOT_FOUND", StringComparison.OrdinalIgnoreCase) == true
            || text.Contains("no distribution with the supplied name", StringComparison.OrdinalIgnoreCase);
        return new(missing ? WslProbeKind.DistroMissing : WslProbeKind.Error, distro, result.Elapsed, result.ExitCode, code);
    }

    /// <summary>The exit code as wsl.exe means it: negative codes are HRESULTs, shown in hex.</summary>
    public static string ExitCodeText(int code) => code < 0 ? "0x" + ((uint)code).ToString("X8", CultureInfo.InvariantCulture) : code.ToString(CultureInfo.InvariantCulture);

    /// <summary>Seconds with one decimal in the UI language's format.</summary>
    public static string Seconds(TimeSpan t) => Loc.Number(t.TotalSeconds, "0.0");

    /// <summary>wsl.exe output without NULs (UTF-16 read as UTF-8), BOMs, CRs and blank edges; a table's first indent stays.</summary>
    public static string Clean(string output) => output.Replace("\0", "").Replace("\uFEFF", "").Replace("\r", "").TrimEnd().TrimStart('\n');

    /// <summary>
    /// The copyable report: when, the distribution, the check's result and time, then each diagnostic command with its time,
    /// exit code and output (or that it did not answer). Lines end in \n on every platform, like the cleaned wsl.exe output.
    /// </summary>
    public static string Report(WslProbeOutcome probe, IEnumerable<(string Command, WslCommandResult Result)> commands, DateTime now)
    {
        var b = new StringBuilder();
        b.Append(Loc.Format("wslDown.report.title", now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append('\n');
        b.Append(Loc.Format("wslDown.report.distro", probe.Distro)).Append('\n');
        b.Append(Loc.Format("wslDown.report.check", probe.Command ?? "wsl.exe " + string.Join(' ', ProbeArgs(probe.Distro)), probe.Cause, Seconds(probe.Elapsed))).Append('\n');
        foreach (var (command, r) in commands)
        {
            b.Append('\n');
            var status = !r.Started ? Loc.Get("wslDown.report.notStarted")
                : r.TimedOut ? Loc.Format("wslDown.report.timedOut", Seconds(r.Elapsed))
                : Loc.Format("wslDown.report.exit", ExitCodeText(r.ExitCode), Seconds(r.Elapsed));
            b.Append($"$ {command} ({status})").Append('\n');
            var output = Clean(r.Output);
            if (output != "") b.Append(output.Length > 4000 ? output[..4000] + " …" : output).Append('\n');
        }
        return b.ToString().TrimEnd();
    }

    /// <summary>The check with its diagnostic on failure (Windows; runs for seconds, so never on the UI thread).</summary>
    public static WslProbeOutcome Check(string distro) => Check(distro, Run);

    internal static WslProbeOutcome Check(string distro, Func<ProcessStartInfo, TimeSpan, WslCommandResult> run)
    {
        var probe = Classify(RunWsl(ProbeArgs(distro), ProbeLimit, run), distro);
        return probe.Ok ? probe : WithDiagnostics(probe, run);
    }

    internal static WslProbeOutcome WithDiagnostics(WslProbeOutcome probe,
        Func<ProcessStartInfo, TimeSpan, WslCommandResult> run, IEnumerable<(string, WslCommandResult)>? initial = null)
    {
        var commands = initial?.ToList() ?? [];
        if (probe.Kind != WslProbeKind.NotFound)
        {
            commands.Add(("wsl --status", RunWsl(["--status"], DiagnosticLimit, run)));
            commands.Add(("wsl -l -v", RunWsl(["-l", "-v"], DiagnosticLimit, run)));
        }
        return probe with { Diagnostics = Report(probe, commands, DateTime.Now) };
    }

    /// <summary>Runs <c>wsl --shutdown</c> (Windows; it ends every WSL distribution); returns "" or the reason it failed.</summary>
    public static string Shutdown()
    {
        if (!OperatingSystem.IsWindows()) return "";
        var r = RunWsl(["--shutdown"], ShutdownLimit);
        return !r.Started ? Loc.Get("wslDown.cause.notFound")
            : r.TimedOut ? Loc.Format("wslDown.cause.timeout", Seconds(r.Elapsed))
            : r.ExitCode != 0 ? Loc.Format("wslDown.cause.exitCode", ExitCodeText(r.ExitCode))
            : "";
    }

    internal static WslCommandResult RunWsl(string[] args, TimeSpan limit, Func<ProcessStartInfo, TimeSpan, WslCommandResult>? run = null)
    {
        var psi = Prerequisites.Hidden("wsl.exe", args);
        psi.Environment["WSL_UTF8"] = "1";
        psi.StandardErrorEncoding = Encoding.UTF8;
        return (run ?? Run)(psi, limit);
    }

    /// <summary>Runs a hidden process with no input and collects stdout and stderr; at the limit it is killed with its whole tree.</summary>
    internal static WslCommandResult Run(ProcessStartInfo psi, TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        Process? p = null;
        var collected = new StringBuilder();
        try
        {
            try { p = Process.Start(psi); }
            catch (System.ComponentModel.Win32Exception e)
            {
                return new(false, false, -1, "", clock.Elapsed) { StartError = e.NativeErrorCode };
            }
            if (p is null) return new(false, false, -1, "", clock.Elapsed);
            p.StandardInput.Close();
            async Task Read(StreamReader reader)
            {
                var buf = new char[4096];
                int n;
                while ((n = await reader.ReadAsync(buf)) > 0) lock (collected) collected.Append(buf, 0, n);
            }
            var reads = Task.WhenAll(Read(p.StandardOutput), Read(p.StandardError));
            _ = reads.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (!p.WaitForExit(limit))
            {
                lock (collected) return new(true, true, -1, collected.ToString(), clock.Elapsed);
            }
            // A child that inherited the pipes may keep them open: use what has arrived after a short wait.
            try { reads.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
            lock (collected) return new(true, false, p.ExitCode, collected.ToString(), clock.Elapsed);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            lock (collected) return new(true, false, -1, collected.ToString() + e.Message, clock.Elapsed);
        }
        finally
        {
            try { if (p is { HasExited: false }) { p.Kill(entireProcessTree: true); p.WaitForExit(); } }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            p?.Dispose();
        }
    }
}

/// <summary>
/// The banner when WSL did not answer before a start (#389): no tab was started; the cause, Restart WSL (after confirmation),
/// Try again and the copyable diagnostic. While WSL restarts, its progress replaces the actions.
/// </summary>
public sealed class WslDownViewModel : Observable
{
    private bool _visible, _restarting, _showDiagnostics;
    private string _text = "", _diagnostics = "", _progress = "";
    private Action? _retry;

    public bool IsVisible { get => _visible; private set => Set(ref _visible, value); }
    /// <summary>The cause and that nothing started, in one or two sentences.</summary>
    public string Text { get => _text; private set => Set(ref _text, value); }
    public string Diagnostics { get => _diagnostics; private set { if (Set(ref _diagnostics, value)) Raise(nameof(HasDiagnostics)); } }
    public bool HasDiagnostics => Diagnostics != "";
    public bool ShowDiagnostics
    {
        get => _showDiagnostics;
        set { if (Set(ref _showDiagnostics, value)) Raise(nameof(DiagnosticsLabel)); }
    }
    public string DiagnosticsLabel => Loc.Get(ShowDiagnostics ? "wslDown.hideDetails" : "wslDown.details");
    /// <summary>WSL is shutting down or being checked again: the progress line shows and the actions are off.</summary>
    public bool IsRestarting
    {
        get => _restarting;
        private set { if (Set(ref _restarting, value)) Raise(nameof(CanAct)); }
    }
    public bool CanAct => !IsRestarting;
    public string Progress { get => _progress; private set => Set(ref _progress, value); }

    /// <summary>The outcome shown now; null when hidden.</summary>
    public WslProbeOutcome? Outcome { get; private set; }

    internal bool IsSetupCheck { get; private set; }
    internal bool IsRuntimeCheck { get; private set; }
    public string RetryTip => Loc.Get(IsRuntimeCheck ? "wslDown.runtimeRetry.tip" : IsSetupCheck ? "wslDown.setupRetry.tip" : "wslDown.retry.tip");

    internal void Show(WslProbeOutcome outcome, Action retry, bool setupCheck = false, bool runtime = false)
    {
        Outcome = outcome;
        IsRuntimeCheck = runtime;
        IsSetupCheck = setupCheck;
        Raise(nameof(RetryTip));
        _retry = retry;
        Text = Loc.Format(runtime ? "wslDown.runtimeText" : setupCheck ? "wslDown.setupText" : "wslDown.text", outcome.Cause);
        Diagnostics = outcome.Diagnostics;
        IsRestarting = false;
        Progress = "";
        IsVisible = true;
    }

    internal void Hide()
    {
        IsVisible = false;
        IsRestarting = false;
        ShowDiagnostics = false;
        Outcome = null;
        IsRuntimeCheck = false;
        IsSetupCheck = false;
        Raise(nameof(RetryTip));
        _retry = null;
    }

    internal void BeginRestart()
    {
        Progress = Loc.Get("wslDown.restarting");
        IsRestarting = true;
    }

    /// <summary>"Försök igen": hides the banner and repeats its environment check or blocked start.</summary>
    internal void Retry()
    {
        var retry = _retry;
        Hide();
        retry?.Invoke();
    }

    /// <summary>The blocked start, for a WSL restart that ends with WSL still down.</summary>
    internal Action? RetryAction => _retry;
}

public sealed partial class MainViewModel
{
    public WslDownViewModel WslDown { get; } = new();

    /// <summary>
    /// The check before WSL tabs start (#389): on Windows every tab runs in WSL; elsewhere no check (null). Tests replace it.
    /// </summary>
    internal Func<string, WslProbeOutcome>? ProbeWsl { get; set; } = DefaultProbeWsl;

    /// <summary>The check new view models get; the test assembly turns it off, so no test reaches a real wsl.exe.</summary>
    internal static Func<string, WslProbeOutcome>? DefaultProbeWsl = OperatingSystem.IsWindows() ? WslHealth.Check : null;

    /// <summary>Runs <c>wsl --shutdown</c> for Restart WSL; "" or the reason it failed. Tests replace it: never run it for real there.</summary>
    internal Func<string> ShutdownWsl { get; set; } = DefaultShutdownWsl;

    /// <summary>The shutdown new view models get; the test assembly replaces it with one that fails the test.</summary>
    internal static Func<string> DefaultShutdownWsl = WslHealth.Shutdown;

    /// <summary>Runs the check (and a WSL restart) off the UI thread; tests replace it to run inline.</summary>
    internal Func<Func<WslProbeOutcome>, Task<WslProbeOutcome>> RunWslWork { get; set; } = work => Task.Run(work);

    public bool WslDownPrimary => PrimaryBanner == PrimaryBanner.WslDown;

    private DateTime _pollStarted, _nextRuntimeCheck;
    private string? _pollDistro;
    internal Task RuntimeCheck { get; private set; } = Task.CompletedTask;

    // A single blocked /proc read stalls the shared poll. Confirm separately before
    // offering recovery. Never pile up probes or replace a launch or setup failure.
    private void CheckStalledPoll()
    {
        if (ProbeWsl is null || _pollDistro != _cfg.WslDistro || !RuntimeCheck.IsCompleted
            || PollClock() - _pollStarted < WslHealth.ProbeLimit || PollClock() < _nextRuntimeCheck) return;
        RuntimeCheck = CheckRunningWslAsync(PollTask);
    }

    internal async Task CheckRunningWslAsync(Task? stalled = null)
    {
        bool Busy() => _disposed || IsStarting || WslDown.IsVisible || MaintenanceRestart.IsBusy
            || Update.IsBusy || SystemUpdate.IsBusy;
        if (Busy() || ProbeWsl is not { } probe) return;
        var distro = _cfg.WslDistro;
        _nextRuntimeCheck = PollClock().AddMinutes(1);
        var outcome = await RunWslWork(() => probe(distro));
        if (Busy() || distro != _cfg.WslDistro || outcome.Ok) return;
        if (stalled is not null && (stalled.IsCompleted || stalled != PollTask || !_polling)) return;
        ShowWslDown(outcome, () => RuntimeCheck = CheckRunningWslAsync(), runtime: true);
    }

    /// <summary>The check for a start, or null when none is needed (not Windows, or nothing to start).</summary>
    private Func<WslProbeOutcome>? WslCheckFor(int tabs)
    {
        if (ProbeWsl is not { } probe || tabs == 0) return null;
        var distro = _cfg.WslDistro;
        return () => probe(distro);
    }

    /// <summary>
    /// A single start or reopen (#389): checks WSL off the UI thread first, with the progress line (#383) and further starts off,
    /// and runs <paramref name="start"/> only when WSL answered; otherwise shows the WSL banner and starts nothing.
    /// </summary>
    private void StartWhenWslAnswers(int tabs, Action start, Action retry)
    {
        if (WslCheckFor(tabs) is not { } check) start();
        else CheckThenStart(check, start, retry);
    }

    // async void like the UI handlers that call it: an exception from the start reaches the dispatcher, as before #389.
    private async void CheckThenStart(Func<WslProbeOutcome> check, Action start, Action retry)
    {
        if (IsStarting) { ShowError(ErrorKind.Launch, Loc.Get("err.launchBusy"), retry); return; }
        WslProbeOutcome outcome;
        IsStarting = true;
        try { outcome = await RunWslWork(check); }
        finally { IsStarting = false; }
        if (outcome.Ok) { WslDown.Hide(); start(); }
        else ShowWslDown(outcome, retry);
    }

    /// <summary>A start was blocked because WSL did not answer: the banner, and the notification and sound a failed start gives.</summary>
    private void ShowWslDown(WslProbeOutcome outcome, Action retry, bool runtime = false)
    {
        ShowStatus("");
        WslDown.Show(outcome, retry, runtime: runtime);
        if (_cfg.Notifications && AllowInfoNotification()) Notifier.Show("BoosterAI", WslDown.Text);
        if (AllowInfoNotification()) PlaySound(SoundEffect.Error);
    }

    /// <summary>
    /// Restart WSL from the banner, after the user confirmed (it ends every WSL tab): <c>wsl --shutdown</c>, then the check again.
    /// When WSL answers, the banner goes and tabs can be started again; otherwise it shows the new cause.
    /// </summary>
    internal async Task RestartWslAsync(bool confirmed)
    {
        if (_disposed || MaintenanceRestart.IsBusy || Update.IsBusy || SystemUpdate.IsBusy) return;
        if (!confirmed || !WslDown.IsVisible || WslDown.IsRestarting || IsStarting) return;
        if (WslDown.Outcome?.Distro != _cfg.WslDistro) { WslDown.Hide(); CheckSetup(); return; }
        var retry = WslDown.RetryAction ?? (() => { });
        var setupCheck = WslDown.IsSetupCheck;
        var distro = _cfg.WslDistro;
        var probe = ProbeWsl;
        var shutdown = ShutdownWsl;
        WslDown.BeginRestart();
        // Starts wait meanwhile, with the progress line (#383): a start now would race the shutdown.
        IsStarting = true;
        WslProbeOutcome outcome;
        try
        {
            outcome = await RunWslWork(() =>
            {
                var clock = Stopwatch.StartNew();
                var failed = shutdown();
                if (failed != "")
                {
                    var reason = Loc.Format("wslDown.shutdownFailed", failed);
                    return new WslProbeOutcome(WslProbeKind.Error, distro, clock.Elapsed) { Reason = reason, Diagnostics = reason };
                }
                return probe?.Invoke(distro) ?? WslProbeOutcome.Answered(distro, clock.Elapsed);
            });
        }
        finally { IsStarting = false; }
        if (_disposed) return;
        if (_cfg.WslDistro != distro)
        {
            if (WslDown.Outcome?.Distro == distro) WslDown.Hide();
            CheckSetup();
            return;
        }
        if (outcome.Ok)
        {
            WslDown.Hide();
            ShowStatus(Loc.Get("wslDown.recovered"));
            if (ProbeWsl == WslHealth.Check) _ = CheckOldWslTabs(distro);
            if (setupCheck) { CheckSetup(); await SetupCheckTask; }
        }
        else WslDown.Show(outcome, retry, setupCheck, WslDown.IsRuntimeCheck);
    }

    /// <summary>For --screenshot --fake-wsl-down (#389): Start all blocked by a WSL that did not answer, with an invented diagnostic.</summary>
    internal void ShowSampleWslDown(bool setupCheck = false, bool runtime = false)
    {
        if (setupCheck) foreach (var tab in Tabs) tab.ResetSampleState();
        var probe = new WslProbeOutcome(WslProbeKind.Timeout, _cfg.WslDistro, WslHealth.ProbeLimit);
        var report = WslHealth.Report(probe,
        [
            ("wsl --status", new WslCommandResult(true, true, -1, "", WslHealth.DiagnosticLimit)),
            ("wsl -l -v", new WslCommandResult(true, false, 0, "  NAME      STATE           VERSION\n* " + _cfg.WslDistro + "    Running         2", TimeSpan.FromSeconds(0.4))),
        ], new DateTime(2026, 12, 6, 10, 42, 7));
        WslDown.Show(probe with { Diagnostics = report }, () => { }, setupCheck, runtime);
        WslDown.ShowDiagnostics = true;
    }
}
