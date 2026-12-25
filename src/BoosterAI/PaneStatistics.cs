namespace BoosterAI;

public sealed partial class MainViewModel
{
    private PaneStatistics? _statistics;

    /// <summary>Whether a statistics overview is on screen (#754); the main window sets it. Unset, it counts as shown.</summary>
    internal Func<PaneStatistics, bool>? PaneStatisticsShown { get; set; }

    internal PaneStatistics OpenPaneStatistics(bool sample)
    {
        var statistics = sample ? new PaneStatistics(this, true) : _statistics ??= new PaneStatistics(this, false);
        statistics.Acquire();
        return statistics;
    }

    /// <summary>The statistics pane's remembered chart choices (#775); a missing or unknown value reads as the default.</summary>
    internal PaneQuotaChoices PaneQuotaChoices => new(ChartSpans.Usage(_cfg.PaneQuotaHours), _cfg.PaneQuotaAgent, _cfg.PaneQuotaModel, _cfg.PaneQuotaTab,
        _cfg.PaneQuotaFilters, (_cfg.PaneQuotaHiddenSeries ?? []).Select(name => Enum.TryParse<UsageKind>(name, out var kind) && Enum.IsDefined(kind) ? kind : (UsageKind?)null)
            .OfType<UsageKind>().Distinct().ToList());

    /// <summary>Remembers the statistics pane's choices for every pane (#775); saves config.json only when they changed.</summary>
    internal void RememberPaneQuotaChoices(PaneQuotaChoices choices)
    {
        var hidden = choices.Hidden?.Select(kind => kind.ToString()).ToList() ?? [];
        if (_cfg.PaneQuotaHours == choices.Hours && _cfg.PaneQuotaAgent == choices.Agent && _cfg.PaneQuotaModel == choices.Model &&
            _cfg.PaneQuotaTab == choices.Tab && _cfg.PaneQuotaFilters == choices.FiltersOpen && (_cfg.PaneQuotaHiddenSeries ?? []).SequenceEqual(hidden))
            return;
        (_cfg.PaneQuotaHours, _cfg.PaneQuotaAgent, _cfg.PaneQuotaModel, _cfg.PaneQuotaTab, _cfg.PaneQuotaFilters, _cfg.PaneQuotaHiddenSeries) =
            (choices.Hours, choices.Agent, choices.Model, choices.Tab, choices.FiltersOpen, hidden);
        Save();
    }

    /// <summary>The tabs with a quota account for the statistics pane's chart (#725), named with their project for a subtab.</summary>
    internal IReadOnlyList<QuotaTrendTab> QuotaTrendTabs() => Tabs.Where(t => AccountLimitsProbe.Supports(t.Llm) && t.QuotaAccountKey is not null)
        .Select(t => new QuotaTrendTab(t.Id, (t.Parent is { } parent ? parent.Name + " › " : "") + t.Name, t.Llm, t.QuotaAccountKey!, t.AccountLabel, t.Model)).ToList();

    /// <summary>
    /// A quota's known size (#725): only a spend limit reports one, its cap in USD (#294). Plan windows report shares only, so several
    /// accounts' plan windows never combine into one share.
    /// </summary>
    internal QuotaCapacity? QuotaCapacityOf(string cli, string key, UsageKind kind)
    {
        if (kind != UsageKind.Spend) return null;
        var limits = Accounts.Supports(cli) && AccountsEditor(cli) is { } editor ? editor.LimitsOf(key) : AgentLimitsOf(cli);
        return limits.Spend?.LimitUsd is { } cap && cap > 0 ? new QuotaCapacity((double)cap, "USD") : null;
    }
}

public sealed record PaneModelUsage(string Name, long Tokens, double Share)
{
    public string Count => AccountStatisticsViewModel.FormatTokens(Tokens);
}

public sealed record PaneModelGroup(string Name, IReadOnlyList<PaneModelUsage> Models, string Note)
{
    public bool HasNote => Note.Length > 0;
}

public sealed class PaneResource(string key, string brush) : Observable
{
    public string Name => Loc.Get("pane.stats." + key);
    public string BrushKey => brush;
    public IReadOnlyList<double?> Values { get; private set; } = [];
    public IReadOnlyList<SparkReading> Readings { get; private set; } = [];
    public string Current { get; private set; } = "—";

    internal void Update(DateTime now, ResourceSample[] samples, Func<ResourceSample, double?> select, string unit)
    {
        string Format(double value) => ChartHover.Measure(value, unit);
        // Three minutes of peaks, with gaps for missing polls. The number above the plot is the latest reading.
        var peaks = new double?[Sparkline.Capacity];
        foreach (var sample in samples)
        {
            var index = peaks.Length - 1 - (int)((now - sample.At).TotalSeconds / 2);
            if (index >= 0 && index < peaks.Length && select(sample) is { } value)
                peaks[index] = Math.Max(peaks[index] ?? 0, value);
        }
        var scale = Math.Max(unit == "%" ? 100 : 1, peaks.Max() ?? 0);
        Values = peaks.Select(p => p / scale).ToArray();
        Readings = peaks.Select((p, i) => new SparkReading(now.AddSeconds(-2 * (peaks.Length - 1 - i)), p is { } v ? Format(v) : "")).ToArray();
        Current = samples.Length > 0 && (now - samples[^1].At).TotalSeconds < 10 && select(samples[^1]) is { } current ? Format(current) : "—";
        Raise(nameof(Values));
        Raise(nameof(Readings));
        Raise(nameof(Current));
    }
}

/// <summary>One live overview shared by the window's statistics panes. No terminal session or additional hardware probes.</summary>
public sealed class PaneStatistics : Observable
{
    private readonly MainViewModel _owner;
    private readonly bool _sample;
    private int _users;
    private bool _reading;
    private string? _distro;
    private DateTime _nextTokens;
    private DateTime _nextQuotas;
    // Retain today's per-model totals only, never the underlying history of individual responses.
    internal sealed record DailyTotals(DateTimeOffset Midnight, TokenReportState State, Dictionary<string, long> Values);
    private readonly Dictionary<(string Agent, string Key), DailyTotals> _reports = [];

    internal PaneStatistics(MainViewModel owner, bool sample)
    {
        _owner = owner;
        _sample = sample;
        Quota = new PaneQuotaTrend(owner.QuotaTrendTabs, (cli, key) => owner.UsageHistory.Series(cli, key), owner.QuotaCapacityOf,
            () => owner.LimitsClock(), owner.SessionLabelOf, owner.PaneQuotaChoices, sample ? null : owner.RememberPaneQuotaChoices);
    }

    /// <summary>Quota usage over time (#725), below the resources: all tabs together until a filter is chosen.</summary>
    public PaneQuotaTrend Quota { get; }

    public PaneResource Cpu { get; } = new("cpu", "ResourceCpuBrush");
    public PaneResource Memory { get; } = new("memory", "ResourceMemoryBrush");
    public PaneResource Gpu { get; private set; } = new("gpu", "ResourceGpuBrush");
    private bool _wholeWsl;
    public string Orchestra { get; private set; } = "";
    public bool HasOrchestra => Orchestra.Length > 0;
    public string Status { get; private set; } = "";
    public IReadOnlyList<ModelGaugeBox> Accounts { get; private set; } = [];
    public IReadOnlyList<PaneModelGroup> Groups { get; private set; } = [];
    public string Empty { get; private set; } = "";
    public string Missing { get; private set; } = "";
    public bool HasAccounts => Accounts.Count > 0;
    public bool HasModels => Groups.Count > 0;
    public bool HasEmpty => Empty.Length > 0;
    public bool HasMissing => Missing.Length > 0;
    public bool Loading => _reading;
    public bool ShowLoading => Loading && !HasModels && !HasEmpty && !HasMissing;

    /// <summary>False while nobody can see this overview (#754): the window hidden or minimised, or no pane showing it.</summary>
    private bool Shown => _owner.PaneStatisticsShown?.Invoke(this) != false;

    /// <summary>A pane or the window changed what is visible: catch up at once with whatever went stale while unseen.</summary>
    internal void Refresh()
    {
        if (_users > 0) Update(_owner.PollClock());
    }

    internal void Acquire()
    {
        if (++_users != 1) return;
        _owner.ResourceHistoryTick += Update;
        _nextQuotas = default;
        Update(DateTime.UtcNow);
    }

    internal void Release()
    {
        if (--_users == 0) _owner.ResourceHistoryTick -= Update;
    }

    internal static ResourceSample[] Aggregate(IEnumerable<ResourceSample> readings) =>
        readings.GroupBy(s => s.At).OrderBy(g => g.Key).Select(group =>
        {
            // The Windows GPU counter is shared by all WSL tabs. Else show the busiest measured tab engine.
            var gpu = group.Select(s => s.Gpu).OfType<GpuReading>().OrderByDescending(g => g.WholeWsl).ThenByDescending(g => g.Share).FirstOrDefault();
            return new ResourceSample(group.Key, group.Sum(s => s.CpuShare), group.Sum(s => s.MemoryBytes), gpu);
        }).ToArray();

    internal void Update(DateTime now)
    {
        if (!Shown) return;
        var tabs = _owner.Tabs;
        static bool Waiting(TabViewModel t) => t.AwaitingApproval || t.HasTerminalQuestions;
        var working = tabs.Count(t => t.IsRunning && !Waiting(t) && t.Activity is Activity.Busy or Activity.Working);
        Status = Loc.FormatCount("pane.stats.working", working) + "  ·  " + Loc.FormatCount("pane.stats.waiting", tabs.Count(Waiting));
        Raise(nameof(Status));
        var orchestra = _owner.OrchestraCounts();
        if (orchestra != Orchestra)
        {
            Orchestra = orchestra;
            Raise(nameof(Orchestra));
            Raise(nameof(HasOrchestra));
        }
        var samples = Aggregate(tabs.SelectMany(t => t.ResourceHistory?.Recent(now, TimeSpan.FromMinutes(3)) ?? []));
        var whole = samples.LastOrDefault(s => s.Gpu is not null).Gpu?.WholeWsl ?? OperatingSystem.IsWindows();
        if (whole != _wholeWsl)
        {
            _wholeWsl = whole;
            Gpu = new(whole ? "wsl" : "gpu", "ResourceGpuBrush");
            Raise(nameof(Gpu));
        }
        Cpu.Update(now, samples, s => s.CpuShare * 100, "%");
        Memory.Update(now, samples, s => s.MemoryBytes / (double)(1L << 30), "GiB");
        Gpu.Update(now, samples, s => s.Gpu?.WholeWsl == whole ? s.Gpu.Share * 100 : null, "%");
        if (now < _nextQuotas) return;
        _nextQuotas = now.AddSeconds(30);
        if (_owner.WslDistro != _distro)
        {
            _distro = _owner.WslDistro;
            _reports.Clear();
            _nextTokens = default;
        }
        var sources = _owner.ModelGaugeSources();
        var accounts = ModelGauges.Build(sources.Select(s => s.Note is null
            ? s with { Note = new LimitNote(Loc.Get("account.limit.unknown"), "", false) } : s));
        // Preserve the actual meters and their open tooltips when the same accounts report new values.
        if (Accounts.Count == accounts.Count && Accounts.Zip(accounts).All(p => p.First.Agent == p.Second.Agent && p.First.Key == p.Second.Key))
        {
            foreach (var (box, fresh) in Accounts.Zip(accounts)) box.Take(fresh);
        }
        else
        {
            Accounts = accounts;
            Raise(nameof(Accounts));
            Raise(nameof(HasAccounts));
        }
        Quota.Refresh();
        BuildGroups();
        // Read again soon after midnight: yesterday's totals must not wait out the five minutes.
        var midnight = TodayUsage.Midnight(_owner.LimitsClock());
        if (_reports.Values.Any(r => r.Midnight != midnight)) _nextTokens = default;
        if (!_reading && now >= _nextTokens) _ = ReadTokens(now);
    }

    private async Task ReadTokens(DateTime now)
    {
        _reading = true;
        Raise(nameof(Loading));
        Raise(nameof(ShowLoading));
        try
        {
            var distro = _distro;
            foreach (var account in Accounts.Where(a => TokenStatistics.Supports(a.Agent)))
            {
                if (_users == 0 || !Shown) return; // unseen: the next shown update reads again
                if (_sample)
                {
                    var at = _owner.LimitsClock();
                    var models = Catalog.ModelsFor(account.Agent).Skip(1).Take(3);
                    var factor = account.Key.Length > 0 ? 3 : account.Agent == "codex" ? 2 : 1;
                    _reports[(account.Agent, account.Key)] = new(TodayUsage.Midnight(at), TokenReportState.Available,
                        models.Select((m, i) => (m, Used: 90535L / (1 + i * 2) / factor)).ToDictionary(x => x.m, x => x.Used));
                    continue;
                }
                var through = _owner.LimitsClock();
                TokenReport report;
                try { report = await _owner.AccountTokenReader(account, [], TodayUsage.Midnight)(through); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    report = TokenReport.Without(TokenReportState.Unavailable);
                }
                if (_owner.WslDistro != distro) return;
                _reports[(account.Agent, account.Key)] = Totals(report, through);
            }
            _nextTokens = now.AddMinutes(5);
            if (_users > 0) BuildGroups();
        }
        finally
        {
            _reading = false;
            Raise(nameof(Loading));
            Raise(nameof(ShowLoading));
        }
    }

    private void BuildGroups()
    {
        var status = _owner.Setup.Status;
        var list = ModelList(Catalog.Llms.Where(a => a != Catalog.ShellOnly && (!status.Checked || status.Cli(a)?.Installed == true))
            .SelectMany(agent => Accounts.Where(a => a.Agent == agent))
            .Select(a => new PaneModelSource(Loc.Display("llm", a.Agent) + (a.ShowAccount ? " · " + a.Account : ""),
                TokenStatistics.Supports(a.Agent), _reports.GetValueOrDefault((a.Agent, a.Key)))),
            TodayUsage.Midnight(_owner.LimitsClock()));
        if (Groups.Count == list.Groups.Count && Empty == list.Empty && Missing == list.Missing &&
            Groups.Zip(list.Groups).All(p => p.First.Name == p.Second.Name && p.First.Note == p.Second.Note && p.First.Models.SequenceEqual(p.Second.Models)))
            return;
        Groups = list.Groups;
        Empty = list.Empty;
        Missing = list.Missing;
        Raise(nameof(Groups));
        Raise(nameof(HasModels));
        Raise(nameof(ShowLoading));
        Raise(nameof(Empty));
        Raise(nameof(HasEmpty));
        Raise(nameof(Missing));
        Raise(nameof(HasMissing));
    }

    internal sealed record PaneModelSource(string Name, bool Measurable, DailyTotals? Report);
    internal sealed record PaneModelList(IReadOnlyList<PaneModelGroup> Groups, string Empty, string Missing);

    /// <summary>Only accounts with models used today get a group. The empty state tells no usage apart from missing data.</summary>
    internal static PaneModelList ModelList(IEnumerable<PaneModelSource> sources, DateTimeOffset midnight)
    {
        var groups = new List<PaneModelGroup>();
        var missing = new List<string>();
        bool read = false, pending = false;
        foreach (var source in sources.Where(s => s.Measurable))
        {
            // Totals from before midnight belong to yesterday. The next read replaces them.
            if (source.Report is not { } report || report.Midnight != midnight) pending = true;
            else if (report.State is not (TokenReportState.Available or TokenReportState.Partial)) missing.Add(source.Name);
            else
            {
                read = true;
                var rows = ModelRows(report.Values);
                if (rows.Count > 0) groups.Add(new(source.Name, rows, report.State == TokenReportState.Partial ? Loc.Get("stats.source.partial") : ""));
            }
        }
        var empty = groups.Count > 0 ? "" : read ? Loc.Get("pane.stats.idle") : missing.Count > 0 || pending ? "" : Loc.Get("pane.stats.none");
        return new(groups, empty, missing.Count > 0 ? Loc.Format("pane.stats.missing", string.Join(", ", missing)) : "");
    }

    internal static DailyTotals Totals(TokenReport report, DateTimeOffset now)
    {
        var midnight = TodayUsage.Midnight(now);
        var totals = report.Readings.Where(r => r.At >= midnight && r.At <= now)
            .GroupBy(r => r.Model ?? Loc.Get("stats.model.unknown")).ToDictionary(g => g.Key, g => g.Sum(r => r.Total));
        return new(midnight, report.State, totals);
    }

    /// <summary>Models with measured tokens today, largest first. Zero totals and models without readings are left out.</summary>
    internal static IReadOnlyList<PaneModelUsage> ModelRows(IReadOnlyDictionary<string, long> totals)
    {
        var peak = Math.Max(1L, totals.Values.DefaultIfEmpty().Max());
        return totals.Where(t => t.Value > 0).Select(t => new PaneModelUsage(t.Key, t.Value, 100d * t.Value / peak))
            .OrderByDescending(row => row.Tokens).ThenBy(row => row.Name, StringComparer.Ordinal).ToList();
    }
}
