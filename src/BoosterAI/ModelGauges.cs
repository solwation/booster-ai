using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// One box in the start page's model gauges under the tab list (#431, #439): an agent and account the tabs use, with its icon and name,
/// the account label when the tabs use more than one account of that agent, and one meter line per known quota (5 h, week, Fable,
/// spend, then the credit limits), laid out like the Agent list's entry (#326) but larger. An account in use without a known level
/// shows the Agent list's "Plangräns: Okänd" note instead (<see cref="Note"/>), never a 0 % meter. <see cref="Highlight"/>: the box
/// with the least used, set by <see cref="ModelGauges.Highlighted"/>.
/// </summary>
public sealed record ModelGaugeBox(string Agent, string Key, string Account, IReadOnlyList<ModelGaugeLine> Lines, string Note = "", string NoteTip = "")
{
    public bool Highlight { get; init; }

    public string AgentName => Loc.Display("llm", Agent);
    public bool ShowAccount => Account.Length > 0;
    public string AccountTip => Loc.Format("modelGauges.account", Account);
    public bool HasNote => Lines.Count == 0 && Note.Length > 0;
    public bool Known => Lines.Count > 0;

    /// <summary>
    /// What the highlight compares (#439): the tightest plan window's used share, as the Agent list's marker does (#326); null when
    /// the box has no window that is a model choice (only credit limits, or a used-up window on credits).
    /// </summary>
    public double? Tightest => Lines.Where(l => l.Candidate).Select(l => (double?)l.Used).Max();

    /// <summary>What a screen reader reads: the agent and account, the marker, then every quota's used share and reset time (or the note).</summary>
    public string Name
    {
        get
        {
            var parts = new List<string> { Account.Length > 0 ? AgentName + " " + Account : AgentName };
            if (Highlight) parts.Add(Loc.Get("roster.best"));
            if (Lines.Count > 0) parts.AddRange(Lines.Select(l => l.Name));
            else if (Note.Length > 0) parts.Add(Note);
            return string.Join("; ", parts);
        }
    }

    // The lines are a list: compare them by content, so an unchanged reading does not rebuild the boxes.
    public bool Equals(ModelGaugeBox? other) => other is not null && Agent == other.Agent && Key == other.Key && Account == other.Account
        && Note == other.Note && NoteTip == other.NoteTip && Highlight == other.Highlight && Lines.SequenceEqual(other.Lines);
    public override int GetHashCode() => HashCode.Combine(Agent, Key, Account, Lines.Count, Highlight);
}

/// <summary>
/// One quota in a <see cref="ModelGaugeBox"/> (#439): its label, a meter of the used share and the share ("37 %"), coloured like the
/// Agent list's and the usage column's meters: from 80 % the warning colour, a used-up window on credits the calmer credits colour
/// (#293, #428). The reset time is in the tooltip. <see cref="Candidate"/>: a plan window the highlight may weigh (credit limits and
/// a window on credits are not a model choice).
/// </summary>
public sealed record ModelGaugeLine(LimitRow Row, bool Candidate)
{
    public string Label => Row.Label;
    public double Used => Row.Used;
    public string PercentText => Loc.Format("account.limit.chip", LimitPercent.Text(Row.Used));
    public bool Warn => Row.Warn;
    public bool Credits => Row.Credits;
    public string Name => Row.Name;

    /// <summary>The tooltip: the used share and reset time, and that the agent works on credits.</summary>
    public string Tip
    {
        get
        {
            var line = Row.Label + ": " + (Row.ResetText.Length > 0 ? Row.Text + " · " + Row.ResetText : Row.Text);
            return Credits ? line + "\n" + Loc.Get("account.limit.credits.using") : line;
        }
    }
}

/// <summary>
/// What the boxes are built from (#431): one account in use, its plan windows and its credit limits, as the tabs' meters read them,
/// and the Agent list's note when no level is known (#214).
/// </summary>
public sealed record ModelGaugeSource(string Agent, string Key, string Account, IReadOnlyList<LimitRow> Windows, IReadOnlyList<LimitRow> CreditLimits, LimitNote? Note = null);

/// <summary>The start page's model gauges (#431, #439): which boxes show, in what order, and which one is highlighted.</summary>
public static class ModelGauges
{
    /// <summary>
    /// One box per account in use, in the sources' order (the tab list's order of agents and accounts) with each agent's accounts
    /// together, each with its known windows in
    /// the popup's order (5 h, week, Fable, spend) and then its credit limits. An unknown, reset or absent window has no line: unknown
    /// is never shown as 0 %. An account without any known level gets the note instead, or no box when there is no note (nothing read).
    /// No box at all while no account has a known level. The account is named only when the tabs use more than one account of that agent.
    /// </summary>
    public static IReadOnlyList<ModelGaugeBox> Build(IEnumerable<ModelGaugeSource> sources)
    {
        // An agent's accounts sit together, so a further account reads as part of its agent; agents in the order the tabs first name them.
        var list = sources.GroupBy(s => s.Agent).SelectMany(g => g).ToList();
        var boxes = new List<ModelGaugeBox>();
        foreach (var source in list)
        {
            var named = list.Count(s => s.Agent == source.Agent) > 1;
            var lines = source.Windows.Where(r => r.Known && !r.Absent).Select(r => new ModelGaugeLine(r, Candidate: !r.Credits))
                .Concat(source.CreditLimits.Where(r => r.Known && !r.Absent).Select(r => new ModelGaugeLine(r, Candidate: false))).ToList();
            if (lines.Count == 0 && source.Note is null) continue;
            var note = source.Note is { } n ? Loc.Format("roster.limit.note", n.Caption) : "";
            boxes.Add(new(source.Agent, source.Key, named ? source.Account : "", lines, note, source.Note?.Tip ?? ""));
        }
        if (!boxes.Any(b => b.Known)) return [];
        var best = Highlighted(boxes);
        if (best >= 0) boxes[best] = boxes[best] with { Highlight = true };
        return boxes;
    }

    /// <summary>
    /// The highlight rule (#431, #439: per box), kept in one place so it is easy to change: the box whose tightest plan window has the
    /// least used, as the Agent list's "Minst använt" marker (#326); the first such box on a tie. Only when there is a choice (two boxes
    /// with a plan window or more) and the best one is not used up. -1: no highlight.
    /// </summary>
    public static int Highlighted(IReadOnlyList<ModelGaugeBox> boxes)
    {
        var candidates = boxes.Select((b, i) => (Tightest: b.Tightest, Index: i)).Where(c => c.Tightest is not null).ToList();
        if (candidates.Count < 2) return -1;
        var best = candidates.MinBy(c => c.Tightest!.Value);
        return best.Tightest < 100 ? best.Index : -1;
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
    private IReadOnlyList<ModelGaugeBox> _modelGauges = [];
    private int _modelGaugesPending;

    /// <summary>The start page's model gauge boxes (#431, #439), one per account in use, in order, the highlighted one marked.</summary>
    public IReadOnlyList<ModelGaugeBox> ModelGaugeItems => _modelGauges;

    /// <summary>The row shows: the setting is on, a tab exists and at least one box has a known level.</summary>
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
    /// (<see cref="LimitIndicatorOf"/>, the Fable window of #430, Codex's monthly credit limit and Claude's usage credits, #297, #428)
    /// and the Agent list's note for an account without a known level (<see cref="LimitNoteOf"/>, #439). No new read.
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
            sources.Add(new(cli, key, account, windows, credits, LimitNoteOf(cli, key)));
        }
        return sources;
    }
}
