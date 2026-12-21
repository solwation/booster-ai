namespace BoosterAI;

public sealed partial class MainViewModel
{
    private PaneStatistics? _statistics;

    internal PaneStatistics OpenPaneStatistics(bool sample)
    {
        var statistics = sample ? new PaneStatistics(this, true) : _statistics ??= new PaneStatistics(this, false);
        statistics.Acquire();
        return statistics;
    }
}

public sealed record PaneModelUsage(string Name, long? Tokens, double Share)
{
    public bool Measured => Tokens.HasValue;
    public string Count => Tokens is { } count ? AccountStatisticsViewModel.FormatTokens(count) : "—";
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
    }

    public PaneResource Cpu { get; } = new("cpu", "ResourceCpuBrush");
    public PaneResource Memory { get; } = new("memory", "ResourceMemoryBrush");
    public PaneResource Gpu { get; private set; } = new("gpu", "ResourceGpuBrush");
    private bool _wholeWsl;
    public string Orchestra { get; private set; } = "";
    public bool HasOrchestra => Orchestra.Length > 0;
    public string Status { get; private set; } = "";
    public IReadOnlyList<ModelGaugeBox> Accounts { get; private set; } = [];
    public IReadOnlyList<PaneModelGroup> Groups { get; private set; } = [];
    public bool HasAccounts => Accounts.Count > 0;
    public bool HasModels => Groups.Count > 0;
    public bool Loading => _reading;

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
        var tabs = _owner.Tabs;
        static bool Waiting(TabViewModel t) => t.AwaitingApproval || t.HasTerminalQuestions;
        var working = tabs.Count(t => t.IsRunning && !Waiting(t) && t.Activity is Activity.Busy or Activity.Working);
        Status = Loc.FormatCount("pane.stats.working", working) + "  ·  " + Loc.FormatCount("pane.stats.waiting", tabs.Count(Waiting));
        Raise(nameof(Status));
        // Two conductors may share a repository. A sum could count the same issue twice.
        var orchestra = string.Join("    ·    ", tabs.Where(t => t.ActiveIssues.HasValue && !t.AgentStatusStale)
            .Select(t => (t.Parent is { } parent ? parent.Name + " › " : "") + t.Name + "  " + t.IssueCountLabel));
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
        Accounts = ModelGauges.Build(sources.Select(s => s.Note is null
            ? s with { Note = new LimitNote(Loc.Get("account.limit.unknown"), "", false) } : s));
        Raise(nameof(Accounts));
        Raise(nameof(HasAccounts));
        BuildGroups();
        if (!_reading && now >= _nextTokens) _ = ReadTokens(now);
    }

    private async Task ReadTokens(DateTime now)
    {
        _reading = true;
        Raise(nameof(Loading));
        try
        {
            var distro = _distro;
            foreach (var account in Accounts.Where(a => TokenStatistics.Supports(a.Agent)))
            {
                if (_users == 0) return;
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
                try { report = await _owner.AccountTokenReader(account, [])(through); }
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
        }
    }

    private void BuildGroups()
    {
        var groups = new List<PaneModelGroup>();
        var status = _owner.Setup.Status;
        foreach (var agent in Catalog.Llms.Where(a => a != Catalog.ShellOnly && (!status.Checked || status.Cli(a)?.Installed == true)))
        {
            var catalog = Catalog.ModelsFor(agent).Where(m => m != Catalog.StandardModel)
                .Concat(_owner.Tabs.Where(t => t.Llm == agent && t.Model != Catalog.StandardModel).Select(t => t.Model))
                .Where(m => !string.IsNullOrWhiteSpace(m)).Distinct().ToList();
            if (catalog.Count == 0) catalog.Add(Catalog.StandardModel);
            var distro = _distro;
            foreach (var account in Accounts.Where(a => a.Agent == agent).DefaultIfEmpty())
            {
                var name = Loc.Display("llm", agent) + (account is { ShowAccount: true } ? " · " + account.Account : "");
                _reports.TryGetValue((agent, account?.Key ?? ""), out var report);
                var note = report?.State switch
                {
                    TokenReportState.Partial => Loc.Get("stats.source.partial"),
                    TokenReportState.Shared => Loc.Get("stats.source.shared"),
                    TokenReportState.Unavailable => Loc.Get("pane.stats.unavailable"),
                    _ => "",
                };
                var today = report?.Midnight == TodayUsage.Midnight(_owner.LimitsClock()) ? report.Values : [];
                groups.Add(new(name, ModelRows(catalog, today), note));
            }
        }
        Groups = groups;
        Raise(nameof(Groups));
        Raise(nameof(HasModels));
    }

    internal static DailyTotals Totals(TokenReport report, DateTimeOffset now)
    {
        var midnight = TodayUsage.Midnight(now);
        var totals = report.Readings.Where(r => r.At >= midnight && r.At <= now)
            .GroupBy(r => r.Model ?? Loc.Get("stats.model.unknown")).ToDictionary(g => g.Key, g => g.Sum(r => r.Total));
        return new(midnight, report.State, totals);
    }

    internal static IReadOnlyList<PaneModelUsage> ModelRows(IEnumerable<string> catalog, Dictionary<string, long> totals)
    {
        var peak = Math.Max(1L, totals.Values.DefaultIfEmpty().Max());
        return catalog.Union(totals.Keys).Select(m => totals.TryGetValue(m, out var tokens)
            ? new PaneModelUsage(m, tokens, 100d * tokens / peak) : new PaneModelUsage(m, null, 0))
            .OrderByDescending(row => row.Tokens).ToList();
    }
}
