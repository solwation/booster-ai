using System.ComponentModel;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// One box in the start page's model gauges under the tab list (#431, #439): an available agent and account, with its icon and name,
/// the account label when the agent has more than one account, and one meter line per known quota (5 h, week, Fable,
/// spend, then the credit limits), laid out like the Agent list's entry (#326) but larger. An available account without a known level
/// shows the Agent list's "Plangräns: Okänd" note instead (<see cref="Note"/>), never a 0 % meter. <see cref="Highlight"/>: the box
/// with the least used, set by <see cref="ModelGauges.Highlighted"/>.
/// <para>#473: a box keeps its identity across the 30-second refresh; <see cref="Take"/> updates it in place, so the card's button and
/// its lines' tooltips stay in the window, and keyboard focus and hover stay on the card while the reset text counts down.</para>
/// </summary>
public sealed record ModelGaugeBox(string Agent, string Key, string Account, IReadOnlyList<ModelGaugeLine> Lines, string Note = "", string NoteTip = "")
    : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Account { get; private set; } = Account;
    public IReadOnlyList<ModelGaugeLine> Lines { get; private set; } = Lines;
    public string Note { get; private set; } = Note;
    public string NoteTip { get; private set; } = NoteTip;
    public bool Highlight { get; internal set; }

    public string AgentName => Loc.Display("llm", Agent);
    public bool ShowAccount => Account.Length > 0;
    public string AccountTip => Loc.Format("modelGauges.account", Account);
    public bool HasNote => Lines.Count == 0 && Note.Length > 0;
    public bool Known => Lines.Count > 0;
    public string StatisticsName => Loc.Format("stats.card.name", Name);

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
    public override int GetHashCode() => HashCode.Combine(Agent, Key);

    /// <summary>
    /// Takes over a fresh reading of the same account (#473): the same quotas in the same order update their lines in place, so a line's
    /// tooltip stays open; another set of quotas replaces the lines. The box itself, and so its button and focus, stays.
    /// </summary>
    internal void Take(ModelGaugeBox fresh)
    {
        if (fresh.Agent != Agent || fresh.Key != Key) throw new ArgumentException("Another account's box.", nameof(fresh));
        if (Equals(fresh)) return;
        Account = fresh.Account;
        Note = fresh.Note;
        NoteTip = fresh.NoteTip;
        Highlight = fresh.Highlight;
        if (Lines.Count == fresh.Lines.Count && Lines.Zip(fresh.Lines).All(p => p.First.Label == p.Second.Label))
            foreach (var (line, update) in Lines.Zip(fresh.Lines)) line.Take(update);
        else
            Lines = fresh.Lines;
        foreach (var name in (string[])[nameof(Account), nameof(ShowAccount), nameof(AccountTip), nameof(Note), nameof(NoteTip), nameof(HasNote),
                     nameof(Highlight), nameof(Lines), nameof(Known), nameof(Tightest), nameof(Name), nameof(StatisticsName)])
            PropertyChanged?.Invoke(this, new(name));
    }
}

/// <summary>
/// One quota in a <see cref="ModelGaugeBox"/> (#439): its label, a meter of the used share and the share ("37 %"), coloured like the
/// Agent list's and the usage column's meters: from 80 % the warning colour, a used-up window on credits the calmer credits colour
/// (#293, #428). The reset time shows under the meter (#471: "återställs om 2 h 14 min (15:30)", the format of the Accounts page and the
/// quota warning) and in the tooltip; nothing when no reset time is known. It follows the clock because the main window refreshes the
/// boxes from the current time every 30 seconds (<see cref="MainViewModel.RefreshAccountLimitsAsync"/>), and a window whose reset time
/// has passed is dropped (<see cref="AccountLimits.AsOf"/>), so it never shows a passed time. <see cref="Candidate"/>: a plan window
/// the highlight may weigh (credit limits and a window on credits are not a model choice). #473: the rebuild updates an existing line
/// in place (<see cref="Take"/>), so its tooltip and the card's focus survive the countdown. #474: the part used today (<see cref="Today"/>)
/// is the meter's last segment in its own colour and leads the line under it ("idag +18 % · återställs …").
/// </summary>
public sealed record ModelGaugeLine(LimitRow Row, bool Candidate, double? Today = null) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public LimitRow Row { get; private set; } = Row;
    public bool Candidate { get; private set; } = Candidate;

    /// <summary>
    /// #474: the percentage points of <see cref="Used"/> used today (since local midnight, <see cref="TodayUsage"/>), drawn as the meter's
    /// last segment in its own colour and named in the text; null when the history has no reading from before midnight.
    /// </summary>
    public double? Today { get; private set; } = Today;

    /// <summary>Takes over a fresh reading of the same quota (#473) and tells the bindings what changed.</summary>
    internal void Take(ModelGaugeLine fresh)
    {
        if (Equals(fresh)) return;
        Row = fresh.Row;
        Candidate = fresh.Candidate;
        Today = fresh.Today;
        foreach (var name in (string[])[nameof(Row), nameof(Candidate), nameof(Today), nameof(Label), nameof(Used), nameof(PercentText), nameof(Warn),
                     nameof(Credits), nameof(Name), nameof(ResetText), nameof(HasReset), nameof(Tip), nameof(HasToday), nameof(Before), nameof(TodayText),
                     nameof(TodayCaption), nameof(HasCaption)])
            PropertyChanged?.Invoke(this, new(name));
    }

    // Value equality on the reading only; the event is no part of it.
    public bool Equals(ModelGaugeLine? other) => other is not null && Row == other.Row && Candidate == other.Candidate && Today == other.Today;
    public override int GetHashCode() => Label.GetHashCode();
    public string Label => Row.Label;
    public double Used => Row.Used;
    public string PercentText => Loc.Format("account.limit.chip", LimitPercent.Text(Row.Used));
    public bool Warn => Row.Warn;
    public bool Credits => Row.Credits;

    /// <summary>The used share and, with a today share, "idag +18 %" (#474), so it is not only in the colour.</summary>
    public string Name => Today is { } today ? Row.Name + ", " + Loc.Format("modelGauges.today", LimitPercent.Text(today)) : Row.Name;

    /// <summary>#474: whether the meter has a today segment.</summary>
    public bool HasToday => Today is not null;

    /// <summary>#474: where the today segment starts, the share already used at midnight (or 0 when the window started today).</summary>
    public double Before => Math.Max(0, Row.Used - (Today ?? 0));

    /// <summary>#474: "(idag +18 %)" after the used share in the tooltip; empty without a today share.</summary>
    public string TodayText => Today is { } today ? Loc.Format("modelGauges.today.short", LimitPercent.Text(today)) : "";

    /// <summary>
    /// #474: "idag +18 % · " leading the line under the meter, in the today colour (beside the percentage it would squeeze the meter in a
    /// narrow box); without a reset time just "idag +18 %"; empty without a today share.
    /// </summary>
    public string TodayCaption => Today is { } today ? Loc.Format("modelGauges.today", LimitPercent.Text(today)) + (HasReset ? " · " : "") : "";

    /// <summary>Whether the line under the meter has anything: today's part or the reset time.</summary>
    public bool HasCaption => HasToday || HasReset;

    /// <summary>"återställs om 2 h 14 min (15:30)" (#471); empty when the quota has no known reset time.</summary>
    public string ResetText => Row.ResetText;
    public bool HasReset => Row.ResetText.Length > 0;

    /// <summary>The tooltip: the used share (with today's part, #474) and reset time, and that the agent works on credits.</summary>
    public string Tip
    {
        get
        {
            var used = Today is null ? Row.Text : Row.Text + " " + TodayText;
            var line = Row.Label + ": " + (Row.ResetText.Length > 0 ? used + " · " + Row.ResetText : used);
            return Credits ? line + "\n" + Loc.Get("account.limit.credits.using") : line;
        }
    }
}

/// <summary>
/// What the boxes are built from (#431): one available account, its plan windows and its credit limits, as the tabs' meters read them,
/// and the Agent list's note when no level is known (#214).
/// </summary>
/// <remarks><paramref name="Today"/> (#474): each quota's today share by its row's label; a quota without one has no today segment.</remarks>
public sealed record ModelGaugeSource(string Agent, string Key, string Account, IReadOnlyList<LimitRow> Windows, IReadOnlyList<LimitRow> CreditLimits, LimitNote? Note = null,
    IReadOnlyDictionary<string, double>? Today = null);

/// <summary>
/// The share of a quota used today (#474), for the start page's model gauges: the rise since local midnight. The level at midnight is
/// the history's (<see cref="UsageHistory"/>, #349) latest reading of that window at or before midnight. When the window reset since that
/// reading (its reset time passed or the level fell, as the usage chart decides, <see cref="UsageChartModel.ResetBetween"/>), everything
/// in the window was used today. Without such a reading, or one more than <see cref="MaxBaselineAge"/> before midnight (the app was not
/// running, so nothing says what midnight looked like), there is no today share rather than a guess.
/// </summary>
public static class TodayUsage
{
    /// <summary>The oldest reading before midnight that still counts as the level at midnight.</summary>
    public static readonly TimeSpan MaxBaselineAge = TimeSpan.FromDays(1);

    /// <summary>The local midnight that began <paramref name="now"/>'s day.</summary>
    public static DateTimeOffset Midnight(DateTimeOffset now)
    {
        var day = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).Date;
        return new DateTimeOffset(day, TimeZoneInfo.Local.GetUtcOffset(day));
    }

    /// <summary>
    /// The percentage points of the window used since <paramref name="midnight"/>, at most the displayed level; null without a reading of
    /// the window from the day before. <paramref name="used"/> and <paramref name="resetsAt"/> (Unix seconds) are the current reading.
    /// </summary>
    public static double? Share(IEnumerable<UsageSample>? samples, UsageKind kind, double used, long? resetsAt, DateTimeOffset now, DateTimeOffset midnight)
    {
        if (samples is null) return null;
        var start = midnight.ToUnixTimeSeconds();
        var before = samples.LastOrDefault(s => s.T <= start && s.Of(kind).Used is not null);
        if (before is null || before.T < start - (long)MaxBaselineAge.TotalSeconds || before.Of(kind) is not ({ } then, var thenReset)) return null;
        var shown = Math.Min(LimitPercent.Used(used), 100);
        if (UsageChartModel.ResetBetween(then, thenReset, before.T, used, resetsAt, now.ToUnixTimeSeconds()) is not null) return shown;
        return Math.Clamp(Math.Round(shown - Math.Min(LimitPercent.Used(then), 100), 1), 0, shown);
    }
}

/// <summary>The start page's model gauges (#431, #439): which boxes show, in what order, and which one is highlighted.</summary>
public static class ModelGauges
{
    /// <summary>
    /// One box per available account, in the sources' order (catalog order and configured account order) with each agent's accounts
    /// together, each with its known windows in
    /// the popup's order (5 h, week, Fable, spend) and then its credit limits. An unknown, reset or absent window has no line: unknown
    /// is never shown as 0 %. An account without any known level gets the note instead, or no box when there is no note (nothing read).
    /// The account is named only when the agent has more than one account.
    /// </summary>
    public static IReadOnlyList<ModelGaugeBox> Build(IEnumerable<ModelGaugeSource> sources)
    {
        // An agent's accounts sit together, so a further account reads as part of its agent; agents in the order the tabs first name them.
        var list = sources.GroupBy(s => s.Agent).SelectMany(g => g).ToList();
        var boxes = new List<ModelGaugeBox>();
        foreach (var source in list)
        {
            var named = list.Count(s => s.Agent == source.Agent) > 1;
            double? Today(LimitRow r) => source.Today is { } shares && shares.TryGetValue(r.Label, out var share) ? share : null;
            var lines = source.Windows.Where(r => r.Known && !r.Absent).Select(r => new ModelGaugeLine(r, Candidate: !r.Credits, Today(r)))
                .Concat(source.CreditLimits.Where(r => r.Known && !r.Absent).Select(r => new ModelGaugeLine(r, Candidate: false, Today(r)))).ToList();
            if (lines.Count == 0 && source.Note is null) continue;
            var note = source.Note is { } n ? Loc.Format("roster.limit.note", n.Caption) : "";
            boxes.Add(new(source.Agent, source.Key, named ? source.Account : "", lines, note, source.Note?.Tip ?? ""));
        }
        var best = Highlighted(boxes);
        if (best >= 0) boxes[best].Highlight = true;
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

    /// <summary>The start page's model gauge boxes (#431, #439), one per available account, in order, the highlighted one marked.</summary>
    public IReadOnlyList<ModelGaugeBox> ModelGaugeItems => _modelGauges;

    /// <summary>The row shows when enabled and at least one available account has a reading or a quota note.</summary>
    public bool HasModelGauges => _cfg.ShowModelGauges && _modelGauges.Count > 0;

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
        // #473: the same accounts in the same order update their boxes in place, so the cards keep their buttons, and keyboard focus
        // and hover stay on a card while its reset text counts down; only another set of accounts rebuilds the row.
        if (gauges.Count == _modelGauges.Count && gauges.Zip(_modelGauges).All(p => p.First.Agent == p.Second.Agent && p.First.Key == p.Second.Key))
        {
            foreach (var (box, fresh) in _modelGauges.Zip(gauges)) box.Take(fresh);
            return;
        }
        _modelGauges = gauges;
        Raise(nameof(ModelGaugeItems));
        Raise(nameof(HasModelGauges));
    }

    /// <summary>
    /// Every installed limit-capable agent and its configured accounts (#441), including those no tab uses. Before detection,
    /// the limit-capable agents are candidates, as in the Agent roster. Quotas reuse the account readings; unknown is never 0 %.
    /// </summary>
    internal IReadOnlyList<ModelGaugeSource> ModelGaugeSources()
    {
        var now = LimitsClock();
        var sources = new List<ModelGaugeSource>();
        var status = Setup.Status;
        foreach (var cli in Catalog.Llms.Where(c => AccountLimitsProbe.Supports(c) && (!status.Checked || status.Cli(c)?.Installed == true)))
        {
            var editor = Accounts.Supports(cli) ? AccountsEditor(cli) : null;
            var accounts = editor?.Rows.Select(r => (r.Key, r.Name)).ToList() ?? [("", "")];
            foreach (var (key, account) in accounts)
            {
                var limits = editor is not null ? SelectedLimits(editor, cli, key, includeFable: cli == "claude").AsOf(now) : null;
                IReadOnlyList<LimitRow> windows = LimitIndicatorOf(cli, key, fableInfo: true)?.Rows
                    ?? (limits?.Fable is { } fable ? [LimitRow.For(Loc.Get("account.limit.fable"), fable, now)] : []);
                var credits = new List<LimitRow>();
                if (MonthlyCreditsOf(cli, key) is { } monthly)
                    credits.Add(LimitRow.For(Loc.Get("account.limit.monthly.short"), new LimitWindow(monthly.UsedPercent, monthly.ResetsAt), now));
                if (UsageSample.CreditsShare(limits?.Credits) is { } share)
                    credits.Add(LimitRow.For(Loc.Get("account.limit.credits.short"), new LimitWindow(share, null), now));
                sources.Add(new(cli, key, account, windows, credits, LimitNoteOf(cli, key), TodayShares(cli, key, now)));
            }
        }
        return sources;
    }

    /// <summary>
    /// #474: each window's today share by its gauge row's label (the labels <see cref="LimitIndicator.For"/> gives), from the account's
    /// usage history; null without history. #478: the credit rows too (Claude's usage credits, Codex's monthly credit limit), from the
    /// same readings <see cref="ModelGaugeSources"/> shows.
    /// </summary>
    private IReadOnlyDictionary<string, double>? TodayShares(string cli, string key, DateTimeOffset now)
    {
        if (UsageHistory.Series(cli, key) is not { Samples.Count: > 0 } series) return null;
        var limits = (Accounts.Supports(cli) && AccountsEditor(cli) is { } editor ? SelectedLimits(editor, cli, key, includeFable: cli == "claude") : AgentLimitsOf(cli)).AsOf(now);
        var midnight = TodayUsage.Midnight(now);
        var shares = new Dictionary<string, double>();
        void Add(string label, UsageKind kind, double? used, DateTimeOffset? resetsAt)
        {
            if (used is { } u && TodayUsage.Share(series.Samples, kind, u, resetsAt?.ToUnixTimeSeconds(), now, midnight) is { } share) shares[label] = share;
        }
        Add(Loc.Format("account.limit.hours", Loc.Number((limits.Session?.Minutes ?? 300) / 60.0, "0.#")), UsageKind.Session, limits.Session?.UsedPercent, limits.Session?.ResetsAt);
        Add(Loc.Get("account.limit.week"), UsageKind.Week, limits.Week?.UsedPercent, limits.Week?.ResetsAt);
        Add(Loc.Get("account.limit.fable"), UsageKind.Fable, limits.Fable?.UsedPercent, limits.Fable?.ResetsAt);
        Add(Loc.Get("account.limit.spend"), UsageKind.Spend, limits.Spend?.UsedPercent, limits.Spend?.ResetsAt);
        var monthly = MonthlyCreditsOf(cli, key);
        Add(Loc.Get("account.limit.monthly.short"), UsageKind.Monthly, monthly?.UsedPercent, monthly?.ResetsAt);
        Add(Loc.Get("account.limit.credits.short"), UsageKind.Credits, UsageSample.CreditsShare(limits.Credits), null);
        return shares.Count > 0 ? shares : null;
    }
}
