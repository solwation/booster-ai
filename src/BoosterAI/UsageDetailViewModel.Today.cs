using System.ComponentModel;
using System.Globalization;

namespace BoosterAI;

/// <summary>
/// #562: one bar of the usage detail view's "Förbrukat i dag": a quota window's percentage points used today, or the model's tokens
/// measured today. <see cref="Maximum"/> is the bar's full length: for windows the larger of 100 and the day's largest window (a 5 h window
/// that reset during the day can pass 100), for tokens the busiest day of the token history. <see cref="Note"/> says when the count
/// starts if not at midnight, or what the tokens bar compares with.
/// </summary>
public sealed record UsageTodayRow(string Label, double Value, double Maximum, string Text, string Note, string Name, bool IsTokens = false)
{
    public bool HasNote => Note.Length > 0;

    /// <summary>
    /// The bars of "Förbrukat i dag" from <see cref="TodayUsage"/>'s results, shared by the usage detail view (#562) and the account statistics
    /// page (#563): a bar per window (named by <paramref name="label"/>), then the tokens of <paramref name="report"/> measured today when the
    /// report could be read. <paramref name="split"/> adds input and output to the tokens bar's note.
    /// </summary>
    internal static IReadOnlyList<UsageTodayRow> Build(IReadOnlyList<TodayWindow> windows, Func<UsageKind, string> label, TokenReport? report,
        DateTimeOffset now, TimeZoneInfo zone, bool split = false)
    {
        string Clock(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
        var rows = new List<UsageTodayRow>();
        var max = Math.Max(100, windows.Select(w => w.Points).DefaultIfEmpty(0).Max());
        foreach (var w in windows)
        {
            var name = label(w.Kind);
            var number = LimitPercent.Text(w.Points);
            var note = w.FromMidnight ? "" : Loc.Format("usage.today.from", Clock(w.Since));
            var spoken = Loc.FormatCount("usage.today.points.name", number == "1" ? 1 : 2, name, number) + (note.Length > 0 ? ", " + note : "");
            rows.Add(new(name, w.Points, max, Loc.Format("usage.today.points", number), note, spoken));
        }
        if (report is { State: TokenReportState.Available or TokenReportState.Partial } && TodayUsage.Tokens(report.Readings, now, zone) is { } tokens)
        {
            var name = Loc.Get("usage.today.tokens");
            var count = AccountStatisticsViewModel.FormatTokens(tokens.Total);
            var text = Loc.Format(report.State == TokenReportState.Partial ? "usage.today.tokens.atleast" : "usage.today.tokens.value", count);
            var note = Loc.Format("usage.today.tokens.peak", AccountStatisticsViewModel.FormatTokens(tokens.Peak));
            if (split) note = Loc.Format("usage.today.tokens.split", AccountStatisticsViewModel.FormatTokens(tokens.Input),
                AccountStatisticsViewModel.FormatTokens(tokens.Output)) + ", " + note;
            rows.Add(new(name, tokens.Total, Math.Max(1, tokens.Peak), text, note, name + ": " + text + ", " + note, IsTokens: true));
        }
        return rows;
    }

    /// <summary>A window's name in today's bars: the account's short window as its rows name it, then the fixed windows.</summary>
    internal static string LabelOf(UsageKind kind, string session) => kind switch
    {
        UsageKind.Session => session,
        UsageKind.Week => Loc.Get("account.limit.week"),
        UsageKind.Fable => Loc.Get("account.limit.fable"),
        UsageKind.Spend => Loc.Get("account.limit.spend"),
        UsageKind.Credits => Loc.Get("account.limit.credits.short"),
        UsageKind.Monthly => Loc.Get("account.limit.monthly.short"),
        _ => kind.ToString(),
    };
}

public sealed partial class UsageDetailViewModel
{
    private IReadOnlyList<UsageTodayRow> _todayRows = [];
    private bool _todayWindows;
    private AccountStatisticsViewModel? _todayTokensSource;

    /// <summary>The time zone today is counted in; the machine's own (tests pass another).</summary>
    internal TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;

    /// <summary>Today's bars (#562): the account's windows that have readings today, then the model's tokens when measured.</summary>
    public IReadOnlyList<UsageTodayRow> TodayRows => _todayRows;
    public bool HasTodayRows => _todayRows.Count > 0;

    /// <summary>The card shows for an agent with limits or measured tokens, never on the Status page.</summary>
    public bool ShowToday => !ShowResourceHistory && (ReportsLimits || HasTodayRows);

    /// <summary>From when the day counts: local midnight, as a clock time.</summary>
    public string TodaySince => Loc.Format("usage.today.since", Clock(TodayUsage.Midnight(_owner.LimitsClock(), Zone)));

    /// <summary>
    /// No window has a reading today (a new tab, an empty journal): an explanation instead of bars, never a bar that looks like 0 %.
    /// </summary>
    public bool HasTodayEmpty => ShowToday && !_todayWindows;
    public string TodayEmpty => Loc.Get(ReportsLimits ? "usage.today.empty" : "usage.today.nolimits");

    /// <summary>Recounts today's bars from the usage history and the token report; called on every new reading and token read.</summary>
    internal void RefreshToday()
    {
        if (ShowResourceHistory) return;
        WatchTokens();
        var now = _owner.LimitsClock();
        var kinds = TodayUsage.AllKinds.Where(k => k != UsageKind.Fable || IncludeFable);
        var windows = ReportsLimits ? TodayUsage.Windows(_owner.UsageHistory.Series(Tab.Llm, Key)?.Samples, kinds, now, Zone) : [];
        _todayWindows = windows.Count > 0;
        var rows = UsageTodayRow.Build(windows, kind => UsageTodayRow.LabelOf(kind, _owner.SessionLabelOf(Tab.Llm, Key)), Tokens?.Report, now, Zone);
        _todayRows = rows;
        foreach (var n in new[] { nameof(TodayRows), nameof(HasTodayRows), nameof(ShowToday), nameof(TodaySince), nameof(HasTodayEmpty), nameof(TodayEmpty) }) Raise(n);
    }

    private string Clock(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, Zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Follows the current token page (a new one after another agent, account or model), so a token read recounts today.</summary>
    private void WatchTokens()
    {
        if (ReferenceEquals(_todayTokensSource, Tokens)) return;
        if (_todayTokensSource is not null) _todayTokensSource.PropertyChanged -= OnTokensChanged;
        _todayTokensSource = Tokens;
        if (_todayTokensSource is not null) _todayTokensSource.PropertyChanged += OnTokensChanged;
    }

    private void OnTokensChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccountStatisticsViewModel.Report)) RefreshToday();
    }

    private void StopToday()
    {
        if (_todayTokensSource is not null) _todayTokensSource.PropertyChanged -= OnTokensChanged;
        _todayTokensSource = null;
    }
}
