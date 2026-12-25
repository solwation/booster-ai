using System.Globalization;

namespace BoosterAI;

// The statistics dropdowns show these choices through ToString (the ComboBox's default item template), not a reflection
// DisplayMemberBinding: published builds are trimmed (TrimMode=full) and a reflection binding can lose its property (#470).
/// <summary>A period of the statistics: <see cref="Days"/> calendar days or 24 hours (1), or today since local midnight (0, #563).</summary>
public sealed record StatisticsPeriod(int Days, string Label)
{
    public bool IsToday => Days == 0;
    public override string ToString() => Label;
}
public sealed record StatisticsMetric(TokenMetric Metric, string Label) { public override string ToString() => Label; }
public sealed record StatisticsFilter<T>(T Value, string Label) { public override string ToString() => Label; }
public enum TokenMetric { Total, Input, Output }

public sealed record TokenBar(string Label, string Range, long? Input, long? Output,
    DateTimeOffset? Start = null, DateTimeOffset? End = null)
{
    public long Tokens => Input.GetValueOrDefault() + Output.GetValueOrDefault();
    public bool HasReading => Input.HasValue || Output.HasValue;
}

public sealed record TokenBreakdown(string Label, long Tokens, double Share)
{
    public string Count => AccountStatisticsViewModel.FormatTokens(Tokens);
    public string Summary => Loc.Format("stats.group.value", Label, Count);
}

/// <summary>Account statistics stays independent of running tabs and of each tab's quota detail view.</summary>
public sealed partial class AccountStatisticsViewModel : Observable
{
    private readonly MainViewModel _owner;
    private readonly ModelGaugeBox _card;
    private readonly IReadOnlyList<TokenTab> _tabs;
    private readonly Func<DateTimeOffset, Task<TokenReport>>? _read;
    private readonly StatisticsFilter<string?> _allModels = new(null, Loc.Get("stats.models.all"));
    private readonly StatisticsFilter<int> _allTabs = new(-2, Loc.Get("stats.tabs.all"));
    private StatisticsFilter<string?> _model;
    private StatisticsFilter<int> _tab;
    private StatisticsPeriod _period;
    private StatisticsMetric _metric;
    private DateTimeOffset _now;
    private TokenReport? _report;
    private readonly bool _sample;

    internal AccountStatisticsViewModel(MainViewModel owner, ModelGaugeBox card, string accountName,
        IReadOnlyList<TokenTab> tabs, Func<DateTimeOffset, Task<TokenReport>>? read, bool sample = false)
    {
        _owner = owner;
        _sample = sample;
        _card = card;
        _tabs = tabs;
        _read = read;
        _now = owner.LimitsClock();
        Account = accountName;
        Periods = ChartSpans.StatisticsDays.Select(days => new StatisticsPeriod(days, days switch
        {
            0 => Loc.Get("stats.period.today"),
            1 => Loc.Get("stats.period.hours"),
            _ => Loc.FormatCount("usage.detail.span.days", days),
        })).ToArray();
        Metrics = [new(TokenMetric.Total, Loc.Get("stats.tokens.total")), new(TokenMetric.Input, Loc.Get("stats.tokens.input")), new(TokenMetric.Output, Loc.Get("stats.tokens.output"))];
        // #658: the period last chosen on any account's or tab's statistics.
        var days = owner.StatisticsPeriodDays;
        _period = Periods.First(period => period.Days == days);
        _metric = Metrics[0];
        _model = _allModels;
        _tab = _allTabs;
        Models = [_allModels];
        Tabs = [_allTabs];
        RefreshToday();
    }

    public string Agent => _card.Agent;
    public string AgentName => _card.AgentName;
    public string Account { get; }
    public IReadOnlyList<StatisticsPeriod> Periods { get; }
    public IReadOnlyList<StatisticsMetric> Metrics { get; }
    public IReadOnlyList<StatisticsFilter<string?>> Models { get; private set; }
    public IReadOnlyList<StatisticsFilter<int>> Tabs { get; private set; }
    public IReadOnlyList<TokenBar> Bars { get; private set; } = [];
    public IReadOnlyList<TokenBreakdown> ModelBreakdown { get; private set; } = [];
    public IReadOnlyList<TokenBreakdown> TabBreakdown { get; private set; } = [];
    public bool HasFilters => _report?.Readings.Count > 0;
    public bool HasTokens => ModelBreakdown.Count > 0;
    public bool IsLoading { get; private set; }
    public bool HasTokenSource => TokenStatistics.Supports(Agent);
    /// <summary>#562: the latest report as read (already filtered to the model for a tab's page), for today's tokens; raised on each read.</summary>
    internal TokenReport? Report => _report;
    public bool CanRefresh => HasTokenSource && !IsLoading;
    public string Total { get; private set; } = "";
    public string Insight { get; private set; } = "";
    public bool HasInsight => Insight.Length > 0;
    public string DataNote => _report?.State switch
    {
        TokenReportState.Partial => Loc.Get("stats.source.partial"),
        TokenReportState.Shared => Loc.Get("stats.source.shared"),
        TokenReportState.Unavailable => Loc.Get("stats.source.unavailable"),
        TokenReportState.Unsupported => Loc.Get("stats.source.unsupported"),
        _ => "",
    };
    public bool HasDataNote => DataNote.Length > 0;
    public bool HasEmpty => !IsLoading && !HasTokens && _report?.State is TokenReportState.Available or TokenReportState.Partial;
    public string Empty => Loc.Get(HasFilters ? "stats.filtered.empty" : "stats.tokens.empty");

    public StatisticsPeriod SelectedPeriod
    {
        get => _period;
        set
        {
            if (value is null || !Set(ref _period, value)) return;
            Rebuild();
            RaiseQuota();
            if (!_sample) _owner.RememberStatisticsPeriodDays(value.Days);
        }
    }
    public StatisticsMetric SelectedMetric
    {
        get => _metric;
        set { if (value is not null && Set(ref _metric, value)) Rebuild(); }
    }
    public StatisticsFilter<string?> SelectedModel
    {
        get => _model;
        set { if (value is not null && Set(ref _model, value)) Rebuild(); }
    }
    public StatisticsFilter<int> SelectedTab
    {
        get => _tab;
        set { if (value is not null && Set(ref _tab, value)) Rebuild(); }
    }
    public UsageChartData? Quota => _owner.UsageChartOf(Agent, _card.Key, includeFable: true, Span(_owner.LimitsClock()));

    /// <summary>The selected period ending at <paramref name="now"/>: since local midnight for today (#563), else its days.</summary>
    private TimeSpan Span(DateTimeOffset now) => _period.IsToday ? now - TodayUsage.Midnight(now, Zone) : TimeSpan.FromDays(_period.Days);
    public bool HasQuota => Quota is not null;

    internal async Task RefreshAsync()
    {
        if (_read is null || IsLoading) return;
        if (!TokenStatistics.Supports(Agent))
        {
            SetReport(TokenReport.Without(TokenReportState.Unsupported), _owner.LimitsClock());
            return;
        }
        IsLoading = true;
        Raise(nameof(IsLoading));
        Raise(nameof(CanRefresh));
        Raise(nameof(HasEmpty));
        var now = _owner.LimitsClock();
        TokenReport result;
        try { result = await _read(now); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            result = TokenReport.Without(TokenReportState.Unavailable);
        }
        IsLoading = false;
        SetReport(result, now);
        Raise(nameof(IsLoading));
        Raise(nameof(CanRefresh));
    }

    internal void SetReport(TokenReport report, DateTimeOffset now)
    {
        _now = now;
        _report = report;
        Models = [_allModels, .. report.Readings.Select(r => r.Model).Distinct().Order(StringComparer.OrdinalIgnoreCase)
            .Select(model => new StatisticsFilter<string?>(model, ModelLabel(model)))];
        Tabs = [_allTabs, .. report.Readings.Select(r => r.Tab ?? -1).Distinct().OrderBy(i => i == -1).ThenBy(TabLabel, StringComparer.CurrentCultureIgnoreCase)
            .Select(i => new StatisticsFilter<int>(i, TabLabel(i)))];
        _model = Models.Skip(1).FirstOrDefault(choice => _model != _allModels && choice.Value == _model.Value) ?? _allModels;
        _tab = Tabs.FirstOrDefault(choice => choice.Value == _tab.Value) ?? _allTabs;
        foreach (var name in new[] { nameof(Models), nameof(Tabs), nameof(SelectedModel), nameof(SelectedTab), nameof(HasFilters), nameof(DataNote), nameof(HasDataNote), nameof(Report) }) Raise(name);
        Rebuild();
        RaiseQuota();
        RefreshToday();
    }

    internal static string FormatTokens(long count) => Loc.Language == "sv" ? count.ToString("N0", CultureInfo.InvariantCulture).Replace(',', '\u00a0')
            : count.ToString("N0", CultureInfo.InvariantCulture);
    private static string ModelLabel(string? model) => model ?? Loc.Get("stats.model.unknown");
    private string TabLabel(int tab) => tab >= 0 && tab < _tabs.Count ? _tabs[tab].Name : Loc.Get("stats.tab.unmapped");

    private void Rebuild()
    {
        var period = new TokenPeriod(_now, _period.Days, Zone);
        var recent = _report?.Readings ?? [];
        var readings = recent.Where(r => r.At <= _now && (_model == _allModels || r.Model == _model.Value)
            && (_tab == _allTabs || (r.Tab ?? -1) == _tab.Value))
            .Select(r => (Reading: r, Tokens: Tokens(r), Bucket: period.Index(r.At)))
            .Where(r => r.Bucket >= 0 && r.Bucket < period.Count).ToArray();
        var buckets = readings.ToLookup(r => r.Bucket, r => r.Reading);
        Bars = Enumerable.Range(0, period.Count).Select(i =>
        {
            long? input = buckets.Contains(i) && _metric.Metric != TokenMetric.Output ? buckets[i].Sum(r => r.Input) : null;
            long? output = buckets.Contains(i) && _metric.Metric != TokenMetric.Input ? buckets[i].Sum(r => r.Output) : null;
            return period.Bar(i, input, output);
        }).ToArray();
        readings = readings.Where(r => r.Tokens > 0).ToArray();
        var total = readings.Sum(r => r.Tokens);
        ModelBreakdown = Breakdown(readings.GroupBy(r => r.Reading.Model), ModelLabel, total);
        TabBreakdown = Breakdown(readings.GroupBy(r => r.Reading.Tab ?? -1), TabLabel, total);
        Total = total > 0 ? FormatTokens(total) : "";

        var known = readings.Where(r => r.Reading.Model is not null).GroupBy(r => r.Reading.Model!)
            .Select(group => (Name: group.Key, Tokens: group.Sum(r => r.Tokens))).OrderByDescending(rank => rank.Tokens).Take(2).ToArray();
        var unknown = readings.Where(r => r.Reading.Model is null).Sum(r => r.Tokens);
        Insight = known.Length == 2 && known[0].Tokens > Math.Max(known[1].Tokens, unknown)
            ? Loc.Format("stats.insight", known[0].Name, FormatTokens(known[0].Tokens)) : "";
        foreach (var name in new[] { nameof(Bars), nameof(ModelBreakdown), nameof(TabBreakdown), nameof(Total), nameof(HasTokens), nameof(HasEmpty), nameof(Empty), nameof(Insight), nameof(HasInsight) }) Raise(name);
    }

    private long Tokens(TokenReading reading) => _metric.Metric switch
    {
        TokenMetric.Input => reading.Input,
        TokenMetric.Output => reading.Output,
        _ => reading.Total,
    };

    private static TokenBreakdown[] Breakdown<T>(IEnumerable<IGrouping<T, (TokenReading Reading, long Tokens, int Bucket)>> groups, Func<T, string> label, long total) =>
        groups.Select(g => (Label: label(g.Key), Tokens: g.Sum(r => r.Tokens)))
            .OrderByDescending(g => g.Tokens).ThenBy(g => g.Label, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new TokenBreakdown(g.Label, g.Tokens, 100.0 * g.Tokens / total)).ToArray();

    private void RaiseQuota()
    {
        Raise(nameof(Quota));
        Raise(nameof(HasQuota));
    }

    internal readonly struct TokenPeriod
    {
        private readonly DateTimeOffset _firstHour;
        private readonly DateOnly _firstDay;
        private readonly bool _hourly;
        private readonly TimeZoneInfo _zone;

        public TokenPeriod(DateTimeOffset now, int days, TimeZoneInfo? zone = null)
        {
            _zone = zone ?? TimeZoneInfo.Local;
            var local = TimeZoneInfo.ConvertTime(now, _zone);
            _hourly = days <= 1;
            // #563: today counts hours from local midnight (TodayUsage's rule) up to the current one; 24 hours ends now.
            _firstHour = days == 0 ? TodayUsage.Midnight(now, _zone) : now.AddHours(-24);
            Count = days == 0 ? Math.Max(1, (int)Math.Floor((now - _firstHour).TotalHours) + 1) : _hourly ? 24 : days;
            _firstDay = DateOnly.FromDateTime(local.Date).AddDays(1 - days);
        }

        public int Count { get; }

        public int Index(DateTimeOffset at) => _hourly ? Math.Min(Count - 1, (int)Math.Floor((at - _firstHour).TotalHours))
            : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, _zone).Date).DayNumber - _firstDay.DayNumber;

        private DateTimeOffset Midnight(DateOnly date)
        {
            var time = date.ToDateTime(TimeOnly.MinValue);
            // When midnight repeats, the new date begins at its first occurrence.
            var offset = _zone.IsAmbiguousTime(time) ? _zone.GetAmbiguousTimeOffsets(time).Max() : _zone.GetUtcOffset(time);
            return new DateTimeOffset(time, offset);
        }

        public TokenBar Bar(int index, long? input, long? output)
        {
            if (!_hourly)
            {
                var date = _firstDay.AddDays(index);
                var label = date.Day + " " + Loc.Get("time.month." + date.Month);
                return new(label, Loc.Get("time.day." + (int)date.DayOfWeek) + " " + label, input, output,
                    Midnight(date), Midnight(date.AddDays(1)));
            }
            var start = _firstHour.AddHours(index);
            var end = start.AddHours(1);
            var hour = TimeZoneInfo.ConvertTime(start, _zone);
            var clock = hour.ToString("HH:mm", CultureInfo.InvariantCulture);
            var until = TimeZoneInfo.ConvertTime(end, _zone).ToString("HH:mm", CultureInfo.InvariantCulture);
            var range = $"{hour.Day} {Loc.Get("time.month." + hour.Month)} {clock}–{until}";
            return new(clock, range, input, output, start, end);
        }
    }
}

public sealed partial class MainViewModel
{
    internal static Func<string, string, string, IReadOnlyList<string>, IReadOnlyList<TokenTab>, DateTimeOffset, DateTimeOffset, Task<TokenReport>> DefaultReadTokenStatistics { get; set; } =
        (distro, agent, directory, others, tabs, now, since) => Task.Run(() => TokenStatistics.Read(distro, agent, directory, others, tabs, now, since));

    internal Func<string, string, string, IReadOnlyList<string>, IReadOnlyList<TokenTab>, DateTimeOffset, DateTimeOffset, Task<TokenReport>> ReadTokenStatistics { get; set; } = DefaultReadTokenStatistics;

    internal AccountStatisticsViewModel AccountStatistics(ModelGaugeBox card, bool sample = false)
    {
        var accounts = AccountsEditor(card.Agent)?.Rows;
        var name = accounts?.FirstOrDefault(r => r.Key == card.Key)?.Name;
        if (string.IsNullOrWhiteSpace(name)) name = card.ShowAccount ? card.Account : Loc.Get("account.default");
        var tabs = Tabs.Where(tab => tab.Llm == card.Agent && tab.QuotaAccountKey == card.Key)
            .Select(tab => new TokenTab(tab.Name.Trim(), PathMapping.ToWslPath(tab.Directory))).ToArray();
        return new(this, card, name, tabs, sample ? null : AccountTokenReader(card, tabs), sample);
    }

    // Snapshot the account boundaries once. The pane needs model totals only, so it passes no tab directories.
    // `since` gives the oldest time the caller needs from `now`; the default is the whole kept history.
    internal Func<DateTimeOffset, Task<TokenReport>> AccountTokenReader(ModelGaugeBox card, IReadOnlyList<TokenTab> tabs,
        Func<DateTimeOffset, DateTimeOffset>? since = null)
    {
        var accounts = AccountsEditor(card.Agent)?.Rows;
        var others = new List<string>();
        var selected = false;
        if (accounts is not null)
        {
            foreach (var account in accounts)
            {
                if (!selected && account.Key == card.Key) selected = true;
                else others.Add(account.Key);
            }
        }
        var distro = _cfg.WslDistro;
        return now => ReadTokenStatistics(distro, card.Agent, card.Key, others, tabs, now, since?.Invoke(now) ?? now - TokenStatistics.Keep);
    }
}
