namespace BoosterAI;

public sealed partial class MainViewModel
{
    public WslMaintenanceRestart MaintenanceRestart { get; } = new();
    internal static Func<string[], TimeSpan, WslCommandResult> DefaultMaintenanceCommand = (args, limit) =>
        WslHealth.Run(Prerequisites.Hidden("wsl.exe", args), limit);
    internal Func<string[], TimeSpan, WslCommandResult> MaintenanceCommand { get; set; } = DefaultMaintenanceCommand;
    internal Func<string, ProcSnapshot?> MaintenanceProcesses { get; set; } = d => ProcSnapshot.Read(ProcSnapshot.Root(d));
    internal Func<TimeSpan, Task> MaintenanceDelay { get; set; } = Task.Delay;

    private void InitializeMaintenanceRestart()
    {
        MaintenanceRestart.TargetUnchanged = distro => string.Equals(_cfg.WslDistro, distro, StringComparison.Ordinal);
        MaintenanceRestart.MayStart = () => !IsStarting && !IsClosingAll && !Update.IsBusy && !WslUpdate.IsBusy && !AptUpdate.IsBusy && !WslDown.IsRestarting;
        MaintenanceRestart.Current = () => Tabs.Where(t => t.HasOpenTerminal && !t.IsClosing && t.Session is not null && t.Track is not null && t.LaunchedAs is not null)
            .Select(t => new MaintenanceTab(t, CopyMaintenanceConfig(t.LaunchedAs!, t.Id), t.Session!, t.Track!, t.CliStartAt, CloseVersion: t.MaintenanceCloseVersion)).ToList();
        MaintenanceRestart.StillOpen = t => !_disposed && Tabs.Contains(t.Row)
            && t.Row.MaintenanceCloseVersion == t.CloseVersion && !t.Row.IsClosing;
        MaintenanceRestart.Idle = MaintenanceIdle;
        MaintenanceRestart.FinalIdle = async tabs =>
        {
            if (tabs.Count == 0) return true;
            var distro = MaintenanceRestart.Distro;
            var before = await Task.Run(() => MaintenanceProcesses(distro));
            await MaintenanceDelay(TimeSpan.FromMilliseconds(250));
            var after = await Task.Run(() => MaintenanceProcesses(distro));
            if (before is null || after is null) return false;
            return tabs.All(t => t.Row.ShellPid is { } pid && t.Session.ReadLog(t.Track.Id) is { } log
                && TabCpu.Measure(before, after, pid, log.StartTime) is { Share: <= TabCpu.Threshold });
        };
        MaintenanceRestart.Capture = CaptureMaintenance;
        MaintenanceRestart.LockStarts = value => IsStarting = value;
        MaintenanceRestart.Persist = Save;
        MaintenanceRestart.Stop = async () => await Task.Run(ShutdownWsl);
        MaintenanceRestart.Probe = async distro =>
        {
            var outcome = await RunWslWork(() => ProbeWsl?.Invoke(distro) ?? WslProbeOutcome.Answered(distro, TimeSpan.Zero));
            return outcome.Ok ? "" : outcome.Cause;
        };
        MaintenanceRestart.LeaveStopped = saved =>
        {
            var row = saved.Row;
            row.EndRestart();
            row.PendingContext = null;
            row.SetState(TabState.Closed, null);
            row.Track = null;
            row.Session = null;
            row.ShellPid = null;
            TabsChanged();
        };
        MaintenanceRestart.Reopen = ReopenMaintenance;
        MaintenanceRestart.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(WslMaintenanceRestart.IsBusy)) return;
            Raise(nameof(CanInstallAppUpdate)); Raise(nameof(CanInstallWslUpdate)); Raise(nameof(CanInstallAptUpdate));
        };
    }

    private static TabConfig CopyMaintenanceConfig(TabConfig tab, string? id = null)
    {
        var copy = ConfigStore.Copy(new AppConfig { Tabs = [tab] }).Tabs[0];
        copy.Id = id ?? tab.Id;
        copy.SubTabs = [];
        copy.Enabled = true;
        return copy;
    }

    private bool MaintenanceIdle(MaintenanceTab tab)
    {
        if (!Tabs.Contains(tab.Row) || tab.Row.IsClosing) return true;
        if (tab.Row.AwaitingApproval || tab.Row.HasTerminalQuestions || tab.Row.Restarting || tab.Row.PendingRestart || tab.Row.IsStarting) return false;
        try
        {
            var log = tab.Session.ReadLog(tab.Track.Id);
            var channel = tab.Session.ReadChannel(tab.Track.Id);
            if (log is not { Exited: false, CliStarted: true, CliStartAt: not null, ApprovalAt: null } || log.CliStartAt != tab.CliStart || channel.Open.Count != 0) return false;
            // A finished CLI's last Working/Blocked status is historical; fresh questions and CPU still gate the restart.
            if (log is { CliStarted: true, CliExit: not null }) return true;
            return tab.Row.IsRunning && tab.Row.Activity == Activity.Idle && log.Activity == Activity.Idle
                && channel.Status?.State is not (AgentState.Working or AgentState.Blocked);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private async Task<MaintenanceTab> CaptureMaintenance(MaintenanceTab tab)
    {
        var distro = MaintenanceRestart.Distro;
        tab.Session.SaveTab(tab.Track.Id, tab.Config);
        if (tab.Config.Llm == Catalog.ShellOnly || StartCommands.RunsOnce(tab.Config)) return tab;
        var native = tab.Config.Llm is "claude" or "codex";
        if (native && (tab.Row.ShellPid is not > 0 || tab.Row.Restarting || tab.Row.IsStarting))
            throw new IOException(Loc.Format("maintenanceRestart.noState", tab.Config.Name));
        var root = Path.Combine(tab.Session.Directory, "maintenance");
        var plan = native ? null : ResumeContext.Prepare(tab.Session, tab.Track, tab.Config, tab.CliStart, root, maintenance: true);
        if (plan is null && !native) throw new IOException(Loc.Format("maintenanceRestart.noState", tab.Config.Name));
        // Both readers run before shutdown. They never send a prompt or stop a foreground process.
        var script = native ? MaintenanceConversation.Command(tab) : "";
        if (plan is not null) script += "\n" + plan.Step;
        var result = await Task.Run(() => MaintenanceCommand(["-d", distro, "--exec", "bash", "-lc", script], TimeSpan.FromSeconds(75)));
        if (!result.Started || result.TimedOut || result.ExitCode != 0) throw new IOException(Loc.Format("maintenanceRestart.noState", tab.Config.Name));
        if (native)
        {
            var id = MaintenanceConversation.ReadId(result.Output);
            if (id is null) throw new IOException(Loc.Format("maintenanceRestart.noState", tab.Config.Name));
            tab.Config.ResumeSession = id;
            tab.Session.SaveTab(tab.Track.Id, tab.Config);
        }
        ResumeCandidate? context = null;
        if (ResumeContext.Saved(plan))
            context = new ResumeCandidate(tab.Config.Id, tab.Config.Name, Handoff.Label(tab.Config), DateTime.UtcNow,
                OperatingSystem.IsWindows() ? PathMapping.ToWslPath(plan!.LocalFile) : plan!.LocalFile) { LocalFile = plan!.LocalFile, Maintenance = true };
        if (!native && context is null) throw new IOException(Loc.Format("maintenanceRestart.noState", tab.Config.Name));
        return tab with { Context = context };
    }

    private async Task<string> ReopenMaintenance(MaintenanceTab saved)
    {
        // A failed previous attempt may still have a live starting/running shell: verify it, never launch a duplicate.
        var row = saved.Row;
        if (row.Track != saved.Track && row.Session is { } existing && row.Track is { } current)
        {
            var log = existing.ReadLog(current.Id);
            if (log is not { Exited: true } and not { CliExit: not null })
                return await VerifyMaintenance(row, existing, current);
        }
        if (!Tabs.Contains(row) || row.IsClosing) return "";
        var distro = MaintenanceRestart.Distro;
        var cfg = new AppConfig { WslDistro = distro, LinuxTerminal = _cfg.LinuxTerminal, ZoomPercent = _cfg.ZoomPercent, Tabs = [saved.Config] };
        var context = saved.Context is null ? null : new Dictionary<string, ResumeCandidate> { [saved.Config.Id] = saved.Context };
        var plan = PrepareStart(cfg, [(row, saved.Config)], _session?.WindowName,
            resume: saved.Config.ResumeSession is not null, context: context) with { Distro = distro };
        var outcome = await Task.Run(() => RunStart(plan));
        if (_disposed || !Tabs.Contains(row) || row.IsClosing) return Loc.Get("maintenanceRestart.noAnswer");
        var error = FinishStart(plan, outcome);
        if (error.Length > 0) return error;
        // The exact ID belongs to this launch only; a later Clear/new conversation must not be pinned to it.
        row.LaunchedAs = CopyMaintenanceConfig(saved.Config);
        row.LaunchedAs.ResumeSession = null;
        // Durable metadata retains the exact identity until VerifyMaintenance confirms startup.
        row.BeginRestart(TabViewModel.RestartReopenLimit, null, DateTime.UtcNow);
        return row.Session is { } session && row.Track is { } track ? await VerifyMaintenance(row, session, track) : Loc.Get("maintenanceRestart.noAnswer");
    }

    private async Task<string> VerifyMaintenance(TabViewModel row, TabSession session, TabTrack track)
    {
        var observedStart = false;
        for (var i = 0; i < 60 && !_disposed; i++)
        {
            if (!Tabs.Contains(row) || row.IsClosing) return "";
            if (row.Session != session || row.Track != track) return Loc.Get("maintenanceRestart.noAnswer");
            var log = await Task.Run(() => session.ReadLog(track.Id));
            if (log is { CliStartAt: not null, CliExit: null, Exited: false })
            {
                if (observedStart)
                {
                    row.EndRestart();
                    if (row.LaunchedAs is { } launched) session.SaveTab(track.Id, launched);
                    return "";
                }
                observedStart = true;
            }
            else observedStart = false;
            if (log is { Exited: true } or { CliExit: not null }) { row.EndRestart(); return Loc.Get("maintenanceRestart.noAnswer"); }
            await MaintenanceDelay(TimeSpan.FromSeconds(1));
        }
        row.EndRestart();
        return Loc.Get("maintenanceRestart.noAnswer");
    }
}
