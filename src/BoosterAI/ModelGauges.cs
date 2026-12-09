using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// One gauge in the start page's row of model gauges under the tab list (#431): a known plan window (5 h, week, Fable, spend) or
/// credit limit of an account the tabs use, with its used share. <see cref="Candidate"/>: a window the highlight may pick (credit
/// limits and a used-up window on credits are not a model choice). <see cref="Highlight"/> is set by <see cref="ModelGauges.Highlighted"/>.
/// </summary>
public sealed record ModelGauge(string Agent, string Key, string Caption, string Account, LimitRow Row, bool Candidate)
{
    public bool Highlight { get; init; }

    public double Used => Row.Used;
    public string PercentText => Loc.Format("account.limit.chip", LimitPercent.Text(Row.Used));
    public bool Warn => Row.Warn;
    public bool Credits => Row.Credits;
    /// <summary>The "Minst använt" line keeps its height on every gauge, so the row stays even; only the highlighted one shows it.</summary>
    public double BestOpacity => Highlight ? 1 : 0;

    /// <summary>The tooltip: agent and window, the account, the used share and reset time, and the highlight's meaning.</summary>
    public string Tip
    {
        get
        {
            var lines = new List<string> { Caption };
            if (Account.Length > 0) lines.Add(Loc.Format("modelGauges.account", Account));
            lines.Add(Row.ResetText.Length > 0 ? Row.Text + " · " + Row.ResetText : Row.Text);
            if (Credits) lines.Add(Loc.Get("account.limit.credits.using"));
            if (Highlight) lines.Add(Loc.Get("roster.best"));
            return string.Join("\n", lines);
        }
    }

    /// <summary>What a screen reader reads: the window's own accessible name with the agent and account first.</summary>
    public string Name => string.Join(", ", new[] { Loc.Display("llm", Agent), Account, Row.Name, Highlight ? Loc.Get("roster.best") : "" }.Where(p => p.Length > 0));
}

/// <summary>What the gauges are built from (#431): one account in use, its plan windows and its credit limits, as the tabs' meters read them.</summary>
public sealed record ModelGaugeSource(string Agent, string Key, string Account, IReadOnlyList<LimitRow> Windows, IReadOnlyList<LimitRow> CreditLimits);

/// <summary>The start page's model gauges (#431): which gauges show, in what order, and which one is highlighted.</summary>
public static class ModelGauges
{
    /// <summary>
    /// One gauge per known window, in the sources' order (the tab list's order of agents and accounts), each account's windows in the
    /// popup's order (5 h, week, Fable, spend) and then its credit limits. An unknown, reset or absent window gets no gauge: unknown is
    /// never shown as 0 %. The account is named only when the tabs use more than one account of that agent.
    /// </summary>
    public static IReadOnlyList<ModelGauge> Build(IEnumerable<ModelGaugeSource> sources)
    {
        var list = sources.ToList();
        var gauges = new List<ModelGauge>();
        foreach (var source in list)
        {
            var named = list.Count(s => s.Agent == source.Agent) > 1;
            var account = named ? source.Account : "";
            var agent = Loc.Display("llm", source.Agent);
            string CaptionOf(LimitRow row) => Loc.Format("modelGauges.caption", named ? agent + " " + source.Account : agent, row.Label);
            foreach (var row in source.Windows.Where(r => r.Known && !r.Absent))
                gauges.Add(new(source.Agent, source.Key, CaptionOf(row), account, row, Candidate: !row.Credits));
            foreach (var row in source.CreditLimits.Where(r => r.Known && !r.Absent))
                gauges.Add(new(source.Agent, source.Key, CaptionOf(row), account, row, Candidate: false));
        }
        var best = Highlighted(gauges);
        if (best >= 0) gauges[best] = gauges[best] with { Highlight = true };
        return gauges;
    }

    /// <summary>
    /// The highlight rule (#431), kept in one place so it is easy to change: the candidate window with the least used (most left), as
    /// the Agent list's "Minst använt" marker (#326); the first such gauge on a tie. Only when there is a choice (two candidates or more)
    /// and the best one is not used up. -1: no highlight. To mark the most used instead, take the maximum and drop the 100 % check.
    /// </summary>
    public static int Highlighted(IReadOnlyList<ModelGauge> gauges)
    {
        var candidates = gauges.Select((g, i) => (Gauge: g, Index: i)).Where(c => c.Gauge.Candidate).ToList();
        if (candidates.Count < 2) return -1;
        var best = candidates.MinBy(c => c.Gauge.Used);
        return best.Gauge.Used < 100 ? best.Index : -1;
    }

    /// <summary>
    /// Whether the gauge row fits under the tab list (#431): only when the list keeps at least what it needs, up to
    /// <see cref="MinListRoom"/>, after giving the row its height. <paramref name="room"/> is the height of list and row together,
    /// <paramref name="listNeeds"/> the list's full height. The rule does not depend on whether the row shows now, so it never flickers.
    /// </summary>
    public static bool Fits(double room, double listNeeds, double rowHeight) => rowHeight > 0 && room - rowHeight >= Math.Min(listNeeds, MinListRoom);

    /// <summary>The tab list's room the gauges never take: about four rows.</summary>
    public const double MinListRoom = 220;
}

public sealed partial class MainViewModel
{
    private IReadOnlyList<ModelGauge> _modelGauges = [];
    private int _modelGaugesPending;

    /// <summary>The start page's model gauges (#431), in order, the highlighted one marked.</summary>
    public IReadOnlyList<ModelGauge> ModelGaugeItems => _modelGauges;

    /// <summary>The row shows: the setting is on, a tab exists and at least one gauge has a known level.</summary>
    public bool HasModelGauges => _cfg.ShowModelGauges && HasTabs && _modelGauges.Count > 0;

    /// <summary>A reading, tab, agent or account changed: rebuilds the gauges once on the UI thread, however many asked meanwhile.</summary>
    internal void ModelGaugesChanged()
    {
        if (Interlocked.Exchange(ref _modelGaugesPending, 1) == 1) return;
        Dispatcher.UIThread.Post(RefreshModelGauges, DispatcherPriority.Background);
    }

    internal void RefreshModelGauges()
    {
        Interlocked.Exchange(ref _modelGaugesPending, 0);
        var gauges = ModelGauges.Build(ModelGaugeSources());
        if (gauges.SequenceEqual(_modelGauges)) return;
        _modelGauges = gauges;
        Raise(nameof(ModelGaugeItems));
        Raise(nameof(HasModelGauges));
    }

    /// <summary>
    /// The accounts the tabs use (#431), each once in the order the tab list first names it, from the readings the tabs' meters show
    /// (<see cref="LimitIndicatorOf"/>, the Fable window of #430, Codex's monthly credit limit and Claude's usage credits, #297, #428).
    /// No new read.
    /// </summary>
    internal IReadOnlyList<ModelGaugeSource> ModelGaugeSources()
    {
        var now = LimitsClock();
        var sources = new List<ModelGaugeSource>();
        var seen = new HashSet<(string, string)>();
        foreach (var tab in Tabs.ToList())
        {
            var (cli, key) = (tab.Llm, tab.QuotaAccountKey);
            if (!AccountLimitsProbe.Supports(cli) || key is null || !seen.Add((cli, key))) continue;
            var editor = Accounts.Supports(cli) ? AccountsEditor(cli) : null;
            var limits = editor is not null ? SelectedLimits(editor, cli, key, includeFable: cli == "claude").AsOf(now) : null;
            IReadOnlyList<LimitRow> windows = LimitIndicatorOf(cli, key, fableInfo: true)?.Rows
                ?? (limits?.Fable is { } fable ? [LimitRow.For(Loc.Get("account.limit.fable"), fable, now)] : []);
            var credits = new List<LimitRow>();
            if (MonthlyCreditsOf(cli, key) is { } monthly)
                credits.Add(LimitRow.For(Loc.Get("account.limit.monthly.short"), new LimitWindow(monthly.UsedPercent, monthly.ResetsAt), now));
            if (limits?.Credits is { Used: { } spent, Limit: { } cap } && cap > 0)
                credits.Add(LimitRow.For(Loc.Get("account.limit.credits.short"), new LimitWindow((double)(spent / cap * 100), null), now));
            var account = editor?.Rows.FirstOrDefault(r => r.Key == key)?.Name ?? "";
            sources.Add(new(cli, key, account, windows, credits));
        }
        return sources;
    }
}
