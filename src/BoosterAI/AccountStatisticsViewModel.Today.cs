using System.Globalization;

namespace BoosterAI;

/// <summary>
/// #563: the account page's "Förbrukat i dag" card, above the filters: the percentage points of each quota window the account reports
/// used since local midnight (the usage history, as Account quota history) and the account's tokens measured today in every model and
/// tab, counted by <see cref="TodayUsage"/> and drawn as the usage detail view's bars (#562, <see cref="UsageTodayRow"/>).
/// </summary>
public sealed partial class AccountStatisticsViewModel
{
    private IReadOnlyList<UsageTodayRow> _todayRows = [];
    private bool _todayWindows;

    /// <summary>The time zone today is counted in; the machine's own (tests pass another).</summary>
    internal TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;

    public bool ReportsLimits => AccountLimitsProbe.Supports(Agent);
    public IReadOnlyList<UsageTodayRow> TodayRows => _todayRows;
    public bool HasTodayRows => _todayRows.Count > 0;

    /// <summary>The card shows for an agent with limits or a token history; for neither there is nothing to count.</summary>
    public bool ShowToday => ReportsLimits || HasTokenSource;

    public string TodaySince => Loc.Format("stats.today.since",
        TimeZoneInfo.ConvertTime(TodayUsage.Midnight(_owner.LimitsClock(), Zone), Zone).ToString("HH:mm", CultureInfo.InvariantCulture));

    /// <summary>No window has a reading today: an explanation instead of bars, never a bar that looks like 0 %.</summary>
    public bool HasTodayEmpty => ShowToday && !_todayWindows;
    public string TodayEmpty => Loc.Get(ReportsLimits ? "stats.today.empty" : "usage.today.nolimits");

    /// <summary>Recounts today's bars from the usage history and the latest token report (all models and tabs, not the filters).</summary>
    internal void RefreshToday()
    {
        var now = _owner.LimitsClock();
        var windows = ReportsLimits ? TodayUsage.Windows(_owner.UsageHistory.Series(Agent, _card.Key)?.Samples, TodayUsage.AllKinds, now, Zone) : [];
        _todayWindows = windows.Count > 0;
        _todayRows = UsageTodayRow.Build(windows, kind => UsageTodayRow.LabelOf(kind, _owner.SessionLabelOf(Agent, _card.Key)), _report, now, Zone, split: true);
        foreach (var n in new[] { nameof(TodayRows), nameof(HasTodayRows), nameof(ShowToday), nameof(TodaySince), nameof(HasTodayEmpty), nameof(TodayEmpty) }) Raise(n);
    }
}
