namespace BoosterAI;

/// <summary>
/// A tab as the statistics pane's quota trend sees it (#725): its id, display name (<c>Atlas › Atlas-api</c>), agent, the quota account
/// key the usage history is kept under (<see cref="UsageHistory.Key"/>), the account's display label ("" for an unnamed default
/// account) and the model ("" for the agent's default).
/// </summary>
public sealed record QuotaTrendTab(string Id, string Name, string Agent, string Key, string Account, string Model)
{
    /// <summary>Claude's Fable window is the one model-specific quota: it applies only to tabs that run a Fable model.</summary>
    public bool UsesFable => Agent == "claude" && ClaudeFableUsage.IsFableModel(Model);

    /// <summary>The model filter's value: the agent and the model, since two agents' default models are different models.</summary>
    public string ModelKey => Agent + "|" + (Model is "" or Catalog.StandardModel ? "" : Model);
}

/// <summary>A quota's known size in a unit (USD for a spend limit, #294). Quotas combine only with a known size in the same unit.</summary>
public readonly record struct QuotaCapacity(double Amount, string Unit);

/// <summary>The pane chart's filters (#725); null is "all". <see cref="Model"/> holds <see cref="QuotaTrendTab.ModelKey"/>.</summary>
public sealed record QuotaTrendFilter(string? Agent = null, string? Model = null, string? Tab = null)
{
    public static readonly QuotaTrendFilter All = new();
    public bool IsAll => Agent is null && Model is null && Tab is null;

    /// <summary>A model or tab is chosen: an account-wide curve then reaches beyond the selection and is labelled shared.</summary>
    public bool Narrowed => Model is not null || Tab is not null;
}

/// <summary>What the pane draws (#725): the chart (null for the empty state), notes about shared and partial values, and the empty text.</summary>
public sealed record QuotaTrendData(UsageChartData? Chart, IReadOnlyList<string> Notes, string Empty);

/// <summary>
/// The statistics pane's quota usage over time (#725), from the per agent and account <see cref="UsageHistory"/>. Pure: the caller passes
/// the tabs, the history, the known capacities and the clock.
/// <list type="bullet">
/// <item>The selection is the tabs matching every filter; their distinct accounts are the quotas, so tabs sharing an account count once.</item>
/// <item>Windows (5 h, week, Fable, spend limit) are never mixed. Fable is included only for accounts that a selected tab runs a Fable model on.</item>
/// <item>One account: its own curve per window. Several accounts with a known capacity in the same unit: one total per window,
/// sum(used × capacity) / sum(capacity) at every reading of any of them, never percentages added. Otherwise each account's curve,
/// labelled with the account, and a note that no common share can be computed. Token counts are never used to estimate shares.</item>
/// </list>
/// </summary>
public static class QuotaTrend
{
    public static readonly UsageKind[] Kinds = [UsageKind.Session, UsageKind.Week, UsageKind.Fable, UsageKind.Spend];

    /// <summary>The tabs that match every filter.</summary>
    public static IReadOnlyList<QuotaTrendTab> Select(IEnumerable<QuotaTrendTab> tabs, QuotaTrendFilter filter) => tabs.Where(t =>
        (filter.Agent is null || t.Agent == filter.Agent) && (filter.Model is null || t.ModelKey == filter.Model) && (filter.Tab is null || t.Id == filter.Tab)).ToList();

    /// <summary>"claude" or "claude Privat": the agent with the account's name when it has one.</summary>
    public static string AccountName(QuotaTrendTab tab) => Loc.Display("llm", tab.Agent) + (tab.Account.Length > 0 ? " " + tab.Account : "");

    /// <param name="sessionLabel">The 5 h window's label per agent and key ("5 h"); null uses "5 h". Windows of other lengths stay apart.</param>
    /// <param name="span">A fixed range ending now; null fits the range to the selection's history like the status popup.</param>
    public static QuotaTrendData Build(IReadOnlyList<QuotaTrendTab> tabs, QuotaTrendFilter filter, Func<string, string, UsageSeries?> history,
        Func<string, string, UsageKind, QuotaCapacity?> capacity, DateTimeOffset now, TimeSpan? span = null, Func<string, string, string>? sessionLabel = null)
    {
        var selected = Select(tabs, filter);
        if (selected.Count == 0) return new(null, [], Loc.Get(tabs.Count == 0 ? "pane.quota.empty.tabs" : "pane.quota.empty.selection"));
        var accounts = selected.GroupBy(t => (t.Agent, t.Key)).Select(g => (Tab: g.First(), Fable: g.Any(t => t.UsesFable), Series: history(g.Key.Agent, g.Key.Key))).ToList();
        var notes = new List<string>();
        var missing = accounts.Where(a => a.Series is not { Samples.Count: >= 2 }).Select(a => AccountName(a.Tab)).ToList();
        var known = accounts.Where(a => a.Series is { Samples.Count: >= 2 }).ToList();
        if (known.Count == 0) return new(null, [], Loc.Get("pane.quota.empty.history"));
        var end = now;
        var start = span is { } fixedSpan ? end - fixedSpan : end - UsageChartModel.ChooseSpan(end - known.Min(a => a.Series!.Samples[0].At));
        var several = known.Count > 1;
        var lines = new List<UsageLine>();
        var apart = new List<string>();
        var dash = known.Select((a, i) => (a.Tab.Agent, a.Tab.Key, i)).ToDictionary(x => (x.Agent, x.Key), x => x.i);
        foreach (var kind in Kinds)
        {
            // Windows of other lengths (a 5 h and a 3 h window) are different periods: each length is its own group.
            var curves = known.Where(a => kind != UsageKind.Fable || a.Fable)
                .Select(a => (a.Tab, Window: Label(kind, a.Tab, sessionLabel), Points: UsageChartModel.Curve(a.Series!.Samples, kind, end)))
                .Where(c => c.Points.Count > 0).ToList();
            foreach (var group in curves.GroupBy(c => c.Window))
            {
                var members = group.ToList();
                var shared = filter.Narrowed && kind != UsageKind.Fable ? " · " + Loc.Get("pane.quota.shared") : "";
                if (members.Count == 1)
                {
                    var only = members[0];
                    var label = only.Window + (several ? " · " + AccountName(only.Tab) : "") + shared;
                    Add(new UsageLine(kind, label, UsageChartModel.Clip(only.Points, start, end)) { Window = only.Window, Dash = dash[(only.Tab.Agent, only.Tab.Key)] });
                    continue;
                }
                var sizes = members.Select(m => capacity(m.Tab.Agent, m.Tab.Key, kind)).ToList();
                if (sizes.All(s => s is { Amount: > 0 }) && sizes.Select(s => s!.Value.Unit).Distinct().Count() == 1)
                {
                    var total = Combine(members.Zip(sizes, (m, s) => ((IReadOnlyList<UsagePoint>)m.Points, s!.Value.Amount)).ToList());
                    Add(new UsageLine(kind, group.Key + " · " + Loc.Get("pane.quota.total") + shared, UsageChartModel.Clip(total, start, end)) { Window = group.Key });
                    continue;
                }
                apart.Add(group.Key);
                foreach (var m in members)
                    Add(new UsageLine(kind, m.Window + " · " + AccountName(m.Tab) + shared, UsageChartModel.Clip(m.Points, start, end))
                    { Window = m.Window, Dash = dash[(m.Tab.Agent, m.Tab.Key)] });
            }
        }
        if (lines.Count == 0) return new(null, [], Loc.Get("pane.quota.empty.history"));
        if (filter.Narrowed) notes.Add(Loc.Get("pane.quota.note.shared"));
        if (apart.Count > 0) notes.Add(Loc.Format("pane.quota.note.apart", string.Join(", ", apart)));
        if (missing.Count > 0) notes.Add(Loc.Format("pane.quota.note.missing", string.Join(", ", missing)));
        var starts = known.SelectMany(a => a.Series!.Starts).Distinct().Order().Select(DateTimeOffset.FromUnixTimeSeconds).Where(t => t >= start && t <= end).ToList();
        return new(new UsageChartData(start, end, lines, starts, null), notes, "");

        void Add(UsageLine line)
        {
            if (line.Points.Count > 0) lines.Add(line);
        }
    }

    private static string Label(UsageKind kind, QuotaTrendTab tab, Func<string, string, string>? sessionLabel) => kind switch
    {
        UsageKind.Session => sessionLabel?.Invoke(tab.Agent, tab.Key) ?? Loc.Format("account.limit.hours", "5"),
        UsageKind.Week => Loc.Get("account.limit.week"),
        UsageKind.Fable => Loc.Get("account.limit.fable"),
        _ => Loc.Get("account.limit.spend"),
    };

    /// <summary>
    /// The combined share of several quotas of one window (#725): at every point time of any curve, the sum of each curve's value in
    /// force (a step, <see cref="UsageChartModel.ValueAt"/>) times its capacity, divided by the sum of the capacities. Percentages are
    /// never added. A reset (two points at one time) stays a drop. Before every curve has a reading there is no total, so the line starts
    /// when the last quota's history starts.
    /// </summary>
    public static List<UsagePoint> Combine(IReadOnlyList<(IReadOnlyList<UsagePoint> Points, double Capacity)> curves)
    {
        var result = new List<UsagePoint>();
        var size = curves.Sum(c => c.Capacity);
        if (curves.Count == 0 || size <= 0) return result;
        foreach (var t in curves.SelectMany(c => c.Points.Select(p => p.At)).Distinct().Order())
        {
            double before = 0, after = 0;
            var complete = true;
            foreach (var (points, capacity) in curves)
            {
                if (Around(points, t) is not ({ } b, { } a)) { complete = false; break; }
                before += b * capacity;
                after += a * capacity;
            }
            if (!complete) continue;
            result.Add(new(t, before / size));
            if (Math.Abs(after - before) > 1e-9) result.Add(new(t, after / size));
        }
        return result;
    }

    /// <summary>A curve's value as a time is reached and as it is left: different only where the curve drops at that time (a reset).</summary>
    private static (double? Before, double? After) Around(IReadOnlyList<UsagePoint> points, DateTimeOffset t)
    {
        var at = -1;
        for (var i = 0; i < points.Count && points[i].At <= t; i++)
            if (points[i].At == t) { at = i; break; }
        var after = UsageChartModel.ValueAt(points, t);
        return (at >= 0 ? points[at].Used : after, after);
    }
}

/// <summary>
/// The statistics pane's remembered choices (#775): the period in hours (0 fitted), the Agent, Model and Tab filters (null for all),
/// whether the filters are expanded and the hidden quota windows. Saved in config.json and shared by every statistics pane.
/// </summary>
public sealed record PaneQuotaChoices(int Hours = 0, string? Agent = null, string? Model = null, string? Tab = null, bool FiltersOpen = false,
    IReadOnlyList<UsageKind>? Hidden = null)
{
    public static readonly PaneQuotaChoices Default = new();
}

/// <summary>
/// Which quota windows a chart hides (#775), shared by the charts that show it (every statistics pane). A window is shown until hidden,
/// so a window that appears later is shown.
/// </summary>
public sealed class QuotaSeriesSelection(IEnumerable<UsageKind>? hidden = null)
{
    private readonly HashSet<UsageKind> _hidden = [.. hidden ?? []];

    /// <summary>A window was shown or hidden, in any chart that shows this selection.</summary>
    public event Action? Changed;

    public IReadOnlyList<UsageKind> Hidden => _hidden.Order().ToList();

    public bool Includes(UsageKind kind) => !_hidden.Contains(kind);

    public void Include(UsageKind kind, bool included)
    {
        if (included ? _hidden.Remove(kind) : _hidden.Add(kind)) Changed?.Invoke();
    }
}

/// <summary>
/// The statistics pane's chart state (#725): the filter choices, the period and the chart. It opens on all tabs together; changing a
/// filter or the period rebuilds the chart at once, and new readings rebuild it with the filters kept. Shared by the window's panes.
/// The choices start as remembered (#775) and every choice the user makes is passed to <c>remember</c>; a remembered filter value
/// that is not among the tabs shows as all without being forgotten, so it applies once its tab is known (accounts resolve after
/// start), until the user chooses again.
/// </summary>
public sealed class PaneQuotaTrend : Observable
{
    private readonly Func<IReadOnlyList<QuotaTrendTab>> _tabs;
    private readonly Func<string, string, UsageSeries?> _history;
    private readonly Func<string, string, UsageKind, QuotaCapacity?> _capacity;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string, string, string>? _sessionLabel;
    private readonly StatisticsFilter<string?> _allAgents = new(null, Loc.Get("pane.quota.agents.all"));
    private readonly StatisticsFilter<string?> _allModels = new(null, Loc.Get("stats.models.all"));
    private readonly StatisticsFilter<string?> _allTabs = new(null, Loc.Get("stats.tabs.all"));
    private StatisticsFilter<string?> _agent, _model, _tab;
    private string? _wantedAgent, _wantedModel, _wantedTab;
    private UsageSpanChoice _span;
    private bool _filtersOpen;
    private readonly Action<PaneQuotaChoices>? _remember;
    private QuotaTrendData _data = new(null, [], "");

    public PaneQuotaTrend(Func<IReadOnlyList<QuotaTrendTab>> tabs, Func<string, string, UsageSeries?> history,
        Func<string, string, UsageKind, QuotaCapacity?> capacity, Func<DateTimeOffset> clock, Func<string, string, string>? sessionLabel = null,
        PaneQuotaChoices? choices = null, Action<PaneQuotaChoices>? remember = null)
    {
        choices ??= PaneQuotaChoices.Default;
        _tabs = tabs;
        _history = history;
        _capacity = capacity;
        _clock = clock;
        _sessionLabel = sessionLabel;
        _agent = _allAgents;
        _model = _allModels;
        _tab = _allTabs;
        Spans =
        [
            new(null, Loc.Get("usage.detail.span.auto"), Loc.Get("usage.detail.span.auto.name")),
            .. ChartSpans.UsageHours.Where(h => h > 0).Select(h =>
            {
                var span = TimeSpan.FromHours(h);
                return new UsageSpanChoice(span, h < 24 ? Loc.Format("usage.detail.span.hours", h) : Loc.FormatCount("usage.detail.span.days", h / 24), UsageChartModel.SpanText(span));
            }),
        ];
        var hours = ChartSpans.Usage(choices.Hours);
        _span = Spans.FirstOrDefault(s => (int)(s.Span?.TotalHours ?? 0) == hours) ?? Spans[0];
        (_wantedAgent, _wantedModel, _wantedTab) = (choices.Agent, choices.Model, choices.Tab);
        _filtersOpen = choices.FiltersOpen;
        Series = new QuotaSeriesSelection(choices.Hidden);
        Series.Changed += Remember;
        Refresh();
        _remember = remember;
    }

    /// <summary>The quota windows shown in the chart (#775), shared by every pane's chart.</summary>
    public QuotaSeriesSelection Series { get; }

    /// <summary>The filter row is expanded (#775), in every pane at once.</summary>
    public bool FiltersOpen
    {
        get => _filtersOpen;
        set
        {
            if (Set(ref _filtersOpen, value)) Remember();
        }
    }

    /// <summary>The choices as they are remembered: the filters as wanted, also one whose tab is not known yet.</summary>
    public PaneQuotaChoices Choices => new((int)(_span.Span?.TotalHours ?? 0), _wantedAgent, _wantedModel, _wantedTab, _filtersOpen, Series.Hidden);

    private void Remember() => _remember?.Invoke(Choices);

    public IReadOnlyList<StatisticsFilter<string?>> Agents { get; private set; } = [];
    public IReadOnlyList<StatisticsFilter<string?>> Models { get; private set; } = [];
    public IReadOnlyList<StatisticsFilter<string?>> Tabs { get; private set; } = [];
    public IReadOnlyList<UsageSpanChoice> Spans { get; }

    public StatisticsFilter<string?> SelectedAgent { get => _agent; set => Choose(ref _agent, value); }
    public StatisticsFilter<string?> SelectedModel { get => _model; set => Choose(ref _model, value); }
    public StatisticsFilter<string?> SelectedTab { get => _tab; set => Choose(ref _tab, value); }

    public UsageSpanChoice SelectedSpan
    {
        get => _span;
        set
        {
            if (value is null || !Set(ref _span, value)) return;
            Rebuild();
            Remember();
        }
    }

    public QuotaTrendFilter Filter => new(_agent.Value, _model.Value, _tab.Value);
    public bool CanReset => !Filter.IsAll;
    public string Selection => string.Join("  ·  ", new[] { _agent, _model, _tab }
        .Where(choice => choice.Value is not null).Select(choice => choice.Label));

    public UsageChartData? Chart => _data.Chart;
    public bool HasChart => Chart is not null;
    public string Notes => string.Join("\n", _data.Notes);
    public bool HasNotes => _data.Notes.Count > 0;
    public string Empty => _data.Empty;
    public bool HasEmpty => !HasChart;
    public string SpanText => Chart?.SpanText ?? "";

    /// <summary>Back to every tab together, the view the pane opens with; the period stays.</summary>
    public void Reset()
    {
        _agent = _allAgents;
        _model = _allModels;
        _tab = _allTabs;
        (_wantedAgent, _wantedModel, _wantedTab) = (null, null, null);
        foreach (var n in new[] { nameof(SelectedAgent), nameof(SelectedModel), nameof(SelectedTab) }) Raise(n);
        Rebuild();
        Remember();
    }

    /// <summary>New readings or changed tabs: the choices follow the tabs and the chart the history, with the chosen filters kept.</summary>
    public void Refresh()
    {
        var tabs = _tabs();
        var agents = tabs.Select(t => t.Agent).Distinct().ToList();
        Replace(nameof(Agents), Agents, [_allAgents, .. agents.Select(a => new StatisticsFilter<string?>(a, Loc.Display("llm", a)))], list => Agents = list);
        Replace(nameof(Models), Models, [_allModels, .. tabs.DistinctBy(t => t.ModelKey).Select(t => new StatisticsFilter<string?>(t.ModelKey,
            (agents.Count > 1 ? Loc.Display("llm", t.Agent) + " · " : "") + (t.ModelKey.EndsWith('|') ? Loc.Get("restart.standardModel") : t.Model)))], list => Models = list);
        Replace(nameof(Tabs), Tabs, [_allTabs, .. tabs.Select(t => new StatisticsFilter<string?>(t.Id, t.Name))], list => Tabs = list);
        // A chosen value keeps its place while it exists; one that does not exist (a removed tab, or a remembered one whose account is
        // not known yet) shows as all and comes back if it appears before the user chooses again.
        _agent = Agents.FirstOrDefault(f => f.Value == _wantedAgent) ?? _allAgents;
        _model = Models.FirstOrDefault(f => f.Value == _wantedModel) ?? _allModels;
        _tab = Tabs.FirstOrDefault(f => f.Value == _wantedTab) ?? _allTabs;
        foreach (var n in new[] { nameof(SelectedAgent), nameof(SelectedModel), nameof(SelectedTab) }) Raise(n);
        Rebuild();
    }

    private void Replace(string name, IReadOnlyList<StatisticsFilter<string?>> current, IReadOnlyList<StatisticsFilter<string?>> fresh, Action<IReadOnlyList<StatisticsFilter<string?>>> set)
    {
        if (current.SequenceEqual(fresh)) return;
        set(fresh);
        Raise(name);
    }

    private void Choose(ref StatisticsFilter<string?> field, StatisticsFilter<string?>? value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        // A list being replaced briefly reports no selection; keep the choice.
        if (value is null || !Set(ref field, value, name)) return;
        // What is shown is now the choice, so a remembered filter not shown is forgotten.
        (_wantedAgent, _wantedModel, _wantedTab) = (_agent.Value, _model.Value, _tab.Value);
        Rebuild();
        Remember();
    }

    private void Rebuild()
    {
        _data = QuotaTrend.Build(_tabs(), Filter, _history, _capacity, _clock(), _span.Span, _sessionLabel);
        foreach (var n in new[] { nameof(Chart), nameof(HasChart), nameof(Notes), nameof(HasNotes), nameof(Empty), nameof(HasEmpty), nameof(SpanText), nameof(Selection), nameof(CanReset) }) Raise(n);
    }
}
