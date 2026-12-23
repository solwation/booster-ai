namespace BoosterAI;

/// <summary>
/// The boost (#525): follows every running tab's load, offers or starts a boost, and keeps the priorities in WSL in step with the
/// boosted tabs. Everything here runs on the UI thread except the priority change itself (<see cref="SetPriorities"/>).
/// </summary>
public sealed partial class MainViewModel
{
    private static readonly TimeSpan BoostRepeat = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BoostExitWait = TimeSpan.FromSeconds(4);

    /// <summary>Sets the priorities (distribution, boosted shells, shells to take back); tests and screenshots replace it.</summary>
    internal Func<string, IReadOnlyList<BoostShell>, IReadOnlyList<BoostShell>, IReadOnlySet<int>?> SetPriorities { get; set; } = BoostRunner.Run;

    /// <summary>Whether this system can boost at all; the setting and the menu entries are hidden where it cannot.</summary>
    public bool BoostAvailable { get; internal set; } = BoostRunner.Available;

    internal string BoostFile { get; set; } = ConfigStore.FileNextToConfig(BoostRecord.FileName);

    private readonly Dictionary<TabViewModel, BoostShell> _boosted = [];
    private readonly HashSet<BoostShell> _boostEnded = [];
    private string? _boostDistro;
    private double? _machineBusy, _machineWaiting;
    private Task _boostWork = Task.CompletedTask;
    private bool _boostSyncing, _boostDirty, _boostClosed;
    /// <summary>The last attempt to only take boosts back failed (#544), as it always does for a distribution that is gone.</summary>
    private bool _boostStuck;
    private DateTime _boostSynced = DateTime.MinValue;

    /// <summary>The running priority change; tests wait for it.</summary>
    internal Task BoostTask { get; private set; } = Task.CompletedTask;

    public IReadOnlyList<BoostChoice> BoostChoices { get; } = [.. BoostMode.All.Select(m => new BoostChoice(m))];
    public string Boost => BoostMode.Normalize(_cfg.Boost);

    public BoostChoice SelectedBoost
    {
        get => BoostChoices.First(c => c.Id == Boost);
        set
        {
            if (value is null || value.Id == Boost) return;
            _cfg.Boost = value.Id;
            Raise();
            BoostModeChanged();
        }
    }

    /// <summary>How long a boost lasts at least (AppConfig.BoostMinutes, #529); it applies to the running ones too.</summary>
    public decimal? BoostMinutes
    {
        get => BoostPolicy.Minutes(_cfg.BoostMinutes);
        set
        {
            if (value is { } v) _cfg.BoostMinutes = BoostPolicy.Minutes((int)Math.Round(v));
            Raise();
            foreach (var tab in Tabs) tab.RaiseBoostTexts();
        }
    }

    /// <summary>What a boost does, what it costs the other tabs and how long it lasts; the question and the menus' tips say it.</summary>
    internal string BoostExplanation => Loc.Format("boost.what", BoostPolicy.Minutes(_cfg.BoostMinutes));

    /// <summary>The tab whose question the floating card shows (#527): one at a time, and it stays until it is answered or withdrawn.</summary>
    public TabViewModel? BoostOffer { get; private set; }

    /// <summary>The card is about to close; the main window takes the keyboard back from it.</summary>
    internal event Action? BoostOfferClosing;

    internal void UpdateBoostOffer()
    {
        if (BoostOffer is { HasBoostOffer: true } current && Tabs.Contains(current)) return;
        var next = Tabs.FirstOrDefault(t => t.HasBoostOffer);
        if (next == BoostOffer) return;
        if (next is null) BoostOfferClosing?.Invoke();
        BoostOffer = next;
        Raise(nameof(BoostOffer));
    }

    /// <summary>Off ends every boost and offer at once; Automatic turns the offers that wait into boosts.</summary>
    private void BoostModeChanged()
    {
        foreach (var tab in Tabs.ToList())
        {
            if (Boost == BoostMode.Off) { if (tab.IsBoosted || tab.HasBoostOffer) EndBoost(tab, pause: false); }
            else if (Boost == BoostMode.Auto && tab.HasBoostOffer) StartBoost(tab, automatic: true);
        }
    }

    /// <summary>The machine's load for the poll, smoothed like a tab's CPU share.</summary>
    private void UpdateMachineLoad(ProcSnapshot? before, ProcSnapshot? now)
    {
        if (BoostPolicy.Busy(before?.Machine, now?.Machine) is { } busy)
            _machineBusy = _machineBusy is { } last ? last + TabCpu.Smoothing * (busy - last) : busy;
        else if (now is null) _machineBusy = null;
        if (BoostPolicy.Waiting(before?.Wait, now?.Wait) is { } waiting)
            _machineWaiting = _machineWaiting is { } last ? last + TabCpu.Smoothing * (waiting - last) : waiting;
        else if (now?.Wait is null) _machineWaiting = null;
    }

    /// <summary>One poll's reading of a tab: offers, starts or ends its boost.</summary>
    private void UpdateBoost(TabViewModel tab, TabState state, TabLog? log, ProcSnapshot? procs, DateTime now)
    {
        if (!BoostAvailable) return;
        BoostShell? shell = state == TabState.Running && log is { Pid: { } pid, StartTime: { } start } ? new(pid, start) : null;
        tab.BoostShell = shell;
        if (_boosted.TryGetValue(tab, out var boosted) && (shell != boosted || _boostDistro != _cfg.WslDistro)
            || shell is null && tab.HasBoostOffer)
            EndBoost(tab, pause: false);
        if (shell is null || Boost == BoostMode.Off && !tab.IsBoosted) { tab.NoBoost = NoBoost.None; return; }

        var share = tab.Cpu.Smoothed ?? 0;
        var heavy = BoostPolicy.Heavy(tab.Cpu.Level, tab.Cpu.MemoryHigh, share);
        var why = NoBoost.None;
        if (_machineBusy is { } busy && procs?.Machine is { } machine)
        {
            var isShort = BoostPolicy.Short(_machineWaiting, busy, tab.BoostCrowded);
            tab.BoostCrowded = BoostPolicy.Crowded(_machineWaiting, busy, share, machine.Cores, tab.BoostCrowded);
            why = !isShort ? NoBoost.ProcessorFree : !tab.BoostCrowded ? NoBoost.Alone : NoBoost.None;
        }
        else tab.BoostCrowded = false;
        tab.NoBoost = !heavy || tab.IsBoosted || _boosted.ContainsKey(tab) || tab.HasBoostOffer ? NoBoost.None
            : why != NoBoost.None ? why : tab.BoostPolicy.Paused(now) ? NoBoost.Paused : _boosted.Count > 0 ? NoBoost.Full : NoBoost.None;
        tab.BoostPolicy.Least = TimeSpan.FromMinutes(BoostPolicy.Minutes(_cfg.BoostMinutes));
        switch (tab.BoostPolicy.Update(new(heavy, tab.BoostCrowded), now))
        {
            case BoostPolicy.Step.Offer when _boosted.Count > 0: tab.BoostPolicy.Stop(now, pause: false); break;
            case BoostPolicy.Step.Offer when Boost == BoostMode.Auto: StartBoost(tab, automatic: true); break;
            case BoostPolicy.Step.Offer: tab.HasBoostOffer = true; break;
            case BoostPolicy.Step.Withdraw: tab.HasBoostOffer = false; break;
            case BoostPolicy.Step.End: EndBoost(tab, pause: null); break;
        }
        // A process that slipped in at the normal priority (its parent had it when it started) gets the boost too.
        if (tab.IsBoosted && procs is not null && now - _boostSynced >= BoostRepeat
            && procs.Subtree(shell.Value.Pid).Any(p => procs.Processes[p].Nice == 0)) SyncBoosts();
        tab.RaiseBoostChoices();
    }

    /// <summary>For --screenshot --fake-boost: an offer and a boost, or just a boost on the first tab with active.</summary>
    internal void ShowSampleBoost(bool activeOnly = false)
    {
        BoostAvailable = true;
        Raise(nameof(BoostAvailable));
        var loads = new (CpuLevel Level, double Share, long Memory)[] { (CpuLevel.High, 3.4, 4L << 30), (CpuLevel.High, 2.8, 1L << 30), (CpuLevel.Medium, 1.2, 5L << 30), (CpuLevel.Low, 0.15, 1L << 29) };
        foreach (var (tab, i) in Tabs.Where(t => t.Enabled && t.IsAi).Take(loads.Length).Select((t, i) => (t, i)))
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetCpuLevel(loads[i].Level, loads[i].Share, loads[i].Memory, memoryHigh: loads[i].Memory >= TabCpu.MemoryUp);
            tab.SetState(TabState.Running, null, activity: Activity.Working);
            tab.BoostShell = new(100 + i, 1);
            tab.HasBoostOffer = !activeOnly && i == 0;
            tab.IsBoosted = i == (activeOnly ? 0 : 1);
            tab.RaiseBoostChoices();
        }
    }

    /// <summary>Only one tab has a boost at a time (#538), but the user can always move it: <see cref="StartBoost"/> ends the other tab's.</summary>
    internal bool CanStartBoost(TabViewModel tab) =>
        BoostAvailable && !_boosted.ContainsKey(tab) && tab.BoostShell is not null
        // Boosts of another distribution are taken back there first; when that was tried and failed, it does not stop this one (#544).
        && (_boostDistro == _cfg.WslDistro || _boosted.Count == 0 && (_boostEnded.Count == 0 || _boostStuck && !_boostSyncing));

    /// <summary>A tab that is no longer watched (closed, relaunched, removed) loses its boost and its question.</summary>
    private void EndLostBoosts()
    {
        foreach (var tab in Tabs.Concat(_boosted.Keys).Where(t => t.IsBoosted || t.HasBoostOffer || _boosted.ContainsKey(t)).Distinct().ToList())
            if (tab.TrackId is null || tab.Session is null || !Tabs.Contains(tab)) EndBoost(tab, pause: false);
        foreach (var tab in Tabs) if (tab.TrackId is null) tab.BoostShell = null;
        UpdateBoostOffer(); // a removed tab is not in the list any more
    }

    /// <summary>Boosts the tab; <paramref name="always"/> also makes boosts start by themselves from now on (the offer's check box);
    /// <paramref name="automatic"/>: nobody asked for this one, so it is announced when it is on (#530).</summary>
    internal void StartBoost(TabViewModel tab, bool always = false, bool automatic = false)
    {
        tab.HasBoostOffer = false;
        // One that starts by itself never takes over another tab's.
        if (CanStartBoost(tab) && tab.BoostShell is { } shell && !(automatic && _boosted.Count > 0))
        {
            foreach (var other in _boosted.Keys.ToList()) EndBoost(other, pause: false);
            tab.BoostPolicy.Start(DateTime.UtcNow);
            tab.AnnounceBoost = automatic;
            if (_boostDistro != _cfg.WslDistro) _boostEnded.Clear(); // given up (CanStartBoost); they mean nothing in this distribution
            _boostDistro = _cfg.WslDistro;
            _boosted[tab] = shell;
            _boostEnded.Remove(shell);
            SyncBoosts();
            // The boost is taken: the other tabs' questions go away.
            foreach (var other in Tabs.Where(t => t.HasBoostOffer)) { other.HasBoostOffer = false; other.BoostPolicy.Stop(DateTime.UtcNow, pause: false); }
        }
        else tab.BoostPolicy.Stop(DateTime.UtcNow, pause: false);
        if (always && Boost != BoostMode.Auto)
        {
            SelectedBoost = BoostChoices.First(c => c.Id == BoostMode.Auto);
            Save();
        }
        foreach (var t in Tabs) t.RaiseBoostChoices();
    }

    /// <summary>"Not now": the offer goes and stays away for a while.</summary>
    internal void DeclineBoost(TabViewModel tab) => EndBoost(tab, pause: true);

    /// <param name="pause">Whether the next offer waits (true: the user said no); null when the policy has decided already.</param>
    internal void EndBoost(TabViewModel tab, bool? pause)
    {
        tab.HasBoostOffer = false;
        tab.IsBoosted = false;
        if (pause is { } wait) tab.BoostPolicy.Stop(DateTime.UtcNow, wait);
        if (_boosted.Remove(tab, out var shell))
        {
            _boostEnded.Add(shell);
            SyncBoosts();
        }
        foreach (var t in Tabs) t.RaiseBoostChoices();
    }

    /// <summary>
    /// Brings the priorities in WSL in step with <see cref="_boosted"/>, one change at a time; a change asked for meanwhile follows.
    /// A tab shows its boost only when the script says that its processes have it.
    /// </summary>
    private void SyncBoosts()
    {
        if (_boostClosed) return;
        if (_boostSyncing) { _boostDirty = true; return; }
        if (_boostDistro is not { } distro) return;
        _boostSyncing = true;
        _boostDirty = false;
        _boostSynced = DateTime.UtcNow;
        var boosted = _boosted.ToDictionary(p => p.Key, p => p.Value);
        var ended = _boostEnded.ToList();
        var (file, set) = (BoostFile, SetPriorities);
        var work = Task.Run(() => ApplyBoosts(file, set, distro, [.. boosted.Values], ended));
        _boostWork = work;
        BoostTask = work.ContinueWith(t =>
        {
            _boostSyncing = false;
            if (_disposed || _boostClosed) return;
            var done = t.IsCompletedSuccessfully ? t.Result : null;
            if (done is not null) foreach (var shell in ended) _boostEnded.Remove(shell);
            _boostStuck = done is null && boosted.Count == 0;
            foreach (var (tab, shell) in boosted)
            {
                if (!_boosted.TryGetValue(tab, out var current) || current != shell) continue;
                if (done?.Contains(shell.Pid) == true)
                {
                    tab.IsBoosted = true;
                    if (tab.AnnounceBoost) AnnounceBoost(tab);
                    continue;
                }
                EndBoost(tab, pause: true);
                ShowStatus(Loc.Format("boost.failed", tab.Name.Trim()));
            }
            if (_boostDirty) SyncBoosts();
        }, SynchronizationContext.Current is not null ? TaskScheduler.FromCurrentSynchronizationContext() : TaskScheduler.Default);
    }

    /// <summary>
    /// An automatic boost is on (#530): a line in the status bar and a system notification. The notification comes also while the
    /// window is visible, unlike other information (#325): the user asked for both. The Notifications setting turns it off.
    /// </summary>
    private void AnnounceBoost(TabViewModel tab)
    {
        tab.AnnounceBoost = false;
        var name = tab.Name.Trim();
        ShowStatus(Loc.Format("boost.auto.started", name));
        if (_cfg.Notifications) ShowNotification(Loc.Format("notify.boost", name), Loc.Format("notify.boost.detail", BoostPolicy.Minutes(_cfg.BoostMinutes)), false);
    }

    /// <summary>The record first, then the priorities, and the record away when nothing is boosted any more.</summary>
    private static IReadOnlySet<int>? ApplyBoosts(string file, Func<string, IReadOnlyList<BoostShell>, IReadOnlyList<BoostShell>, IReadOnlySet<int>?> set,
        string distro, IReadOnlyList<BoostShell> boosted, IReadOnlyList<BoostShell> ended)
    {
        BoostRecord.Write(file, distro, [.. boosted, .. ended]);
        var done = set(distro, boosted, ended);
        if (done is not null && boosted.Count == 0) File.Delete(file);
        return done;
    }

    /// <summary>At start: a record from a run that ended without taking its boosts back (a crash) is put right in the background.</summary>
    internal void RecoverBoosts()
    {
        if (!BoostAvailable || BoostRecord.Read(BoostFile) is not { } left) return;
        _boostDistro = left.Distro;
        _boostEnded.UnionWith(left.Shells);
        SyncBoosts();
    }

    /// <summary>At exit: takes every boost back, also when the tabs live on (an update restart). Waits a few seconds at most.</summary>
    internal void ReleaseBoosts()
    {
        if (_boostClosed) return;
        _boostClosed = true;
        // The work itself: its continuation needs this thread, which waits here.
        var running = _boostWork;
        if (_boostDistro is not { } distro || _boosted.Count == 0 && _boostEnded.Count == 0 && !_boostSyncing) return;
        List<BoostShell> shells = [.. _boosted.Values, .. _boostEnded];
        var (file, set) = (BoostFile, SetPriorities);
        _boosted.Clear();
        // What does not finish in time stays in the record for the next start.
        var release = Task.Run(async () =>
        {
            try { await running.ConfigureAwait(false); } catch (Exception) { }
            ApplyBoosts(file, set, distro, [], shells);
        });
        try { release.Wait(BoostExitWait); } catch (AggregateException) { }
    }
}

public sealed partial class TabViewModel
{
    private bool _isBoosted, _hasBoostOffer;
    private NoBoost _noBoost;

    /// <summary>Why this hard-working tab has no boost (#536); told in the status tooltip.</summary>
    internal NoBoost NoBoost { get => _noBoost; set { if (_noBoost == value) return; _noBoost = value; Raise(nameof(StatusTip)); } }

    internal BoostPolicy BoostPolicy { get; } = new();
    internal BoostShell? BoostShell { get; set; }
    internal bool BoostCrowded { get; set; }
    /// <summary>The boost started by itself and has not been announced yet (#530).</summary>
    internal bool AnnounceBoost { get; set; }

    /// <summary>The tab's processes run ahead of the others' (#525); shown by the BoosterAI icon in place of the performance indicator.</summary>
    public bool IsBoosted
    {
        get => _isBoosted;
        internal set => SetBoosted(value, _owner.PollClock());
    }

    /// <summary>Records the confirmed transition before notifying open performance views.</summary>
    internal void SetBoosted(bool value, DateTime at)
    {
        if (_isBoosted == value) return;
        (ResourceHistory ??= new()).SetBoosted(value, at);
        _isBoosted = value;
        Raise(nameof(IsBoosted));
        Raise(nameof(BoostAnimates));
        Raise(nameof(StatusActionName));
        Raise(nameof(StatusTip));
        RaiseBoostChoices();
    }

    /// <summary>The question "Give it a boost?" waits for an answer; <see cref="MainViewModel.BoostOffer"/> shows one tab's at a time.</summary>
    public bool HasBoostOffer { get => _hasBoostOffer; internal set { if (Set(ref _hasBoostOffer, value)) _owner.UpdateBoostOffer(); } }

    public string BoostOfferTitle => Loc.Format("boost.offer", Name.Trim());
    public string BoostOfferText => BoostOfferTitle + " " + Loc.Get("boost.offer.detail") + " " + BoostExplanation;
    public string BoostExplanation => _owner.BoostExplanation;
    public string BoostStartTip => BoostExplanation + " " + Loc.Get("boost.one");
    /// <summary>The boost icon pulses when the system allows animations.</summary>
    public bool BoostAnimates => IsBoosted && SpinAnimates;
    private string BoostLine => IsBoosted ? "\n" + Loc.Get("boost.status") : _noBoost switch
    {
        NoBoost.ProcessorFree => "\n" + Loc.Get("boost.none.free"),
        NoBoost.Alone => "\n" + Loc.Get("boost.none.alone"),
        NoBoost.Paused => "\n" + Loc.Get("boost.none.paused"),
        NoBoost.Full => "\n" + Loc.Get("boost.none.full"),
        _ => "",
    };
    public string BoostStartName => Loc.Format("boost.start.name", Name.Trim());
    public string BoostStopName => Loc.Format("boost.stop.name", Name.Trim());
    public bool BoostOffered => _owner.BoostAvailable;
    public bool CanStartBoost => _owner.CanStartBoost(this);
    public bool CanToggleBoost => IsBoosted || CanStartBoost;
    public string BoostMenu => Loc.Get(IsBoosted ? "boost.stop" : "boost.start");

    internal void RaiseBoostTexts()
    {
        Raise(nameof(BoostOfferText));
        Raise(nameof(BoostExplanation));
        Raise(nameof(BoostStartTip));
    }

    internal void RaiseBoostChoices()
    {
        Raise(nameof(CanStartBoost));
        Raise(nameof(CanToggleBoost));
        Raise(nameof(BoostMenu));
    }

    internal void StartBoost(bool always = false) => _owner.StartBoost(this, always);
    internal void DeclineBoost() => _owner.DeclineBoost(this);
    internal void StopBoost() => _owner.EndBoost(this, pause: true);
    internal void ToggleBoost() { if (IsBoosted) StopBoost(); else StartBoost(); }
}
