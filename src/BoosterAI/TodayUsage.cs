namespace BoosterAI;

/// <summary>
/// #562: how much of one quota window was used today, from the usage history's readings (<see cref="UsageHistory"/>, #349).
/// <see cref="Points"/> are percentage points of that window used since <see cref="Since"/>; <see cref="FromMidnight"/> says whether that
/// is local midnight (a reading from shortly before midnight gives the level then) or, without one, the day's first reading.
/// </summary>
public sealed record TodayWindow(UsageKind Kind, double Points, DateTimeOffset Since, bool FromMidnight);

/// <summary>
/// #562: the tokens measured today (since local midnight) for the readings given, and <see cref="Peak"/>, the largest local day's total
/// in those readings (today's included), so a bar can compare today with the busiest day of the history.
/// </summary>
internal sealed record TodayTokens(long Input, long Output, int Responses, long Peak, DateTimeOffset Since)
{
    public long Total => Input + Output;
}

/// <summary>
/// Today's use of an account's quotas and tokens, pure and with the clock and time zone passed in, so the usage detail view (#562), the
/// start page's model gauges (#474) and the account statistics page (#563) count it the same way.
/// <list type="bullet">
/// <item><see cref="Share"/> (#474): the part of the current level used today, for the gauges' last segment (at most the level).</item>
/// <item><see cref="Window"/> (#562): every percentage point used today, also across resets: the rises between the readings since midnight
/// added up (<see cref="UsageChartModel.Consumption"/>), so a 5 h window that reset at noon counts both its morning and its afternoon.</item>
/// <item><see cref="Tokens"/> (#562): the measured tokens since midnight (<see cref="TokenStatistics"/>).</item>
/// </list>
/// The level at midnight is the history's latest reading of that window at or before midnight, at most <see cref="MaxBaselineAge"/>
/// before it (older: the app was not running, so nothing says what midnight looked like). When the window reset since that reading (its
/// reset time passed or the level fell, <see cref="UsageChartModel.ResetBetween"/>), everything in the new window counts as today's.
/// </summary>
public static class TodayUsage
{
    /// <summary>The oldest reading before midnight that still counts as the level at midnight.</summary>
    public static readonly TimeSpan MaxBaselineAge = TimeSpan.FromDays(1);

    /// <summary>The windows <see cref="Windows"/> looks at, in the order the views list them.</summary>
    public static readonly IReadOnlyList<UsageKind> AllKinds = [UsageKind.Session, UsageKind.Week, UsageKind.Fable, UsageKind.Spend, UsageKind.Credits, UsageKind.Monthly];

    /// <summary>The local midnight that began <paramref name="now"/>'s day.</summary>
    public static DateTimeOffset Midnight(DateTimeOffset now) => Midnight(now, TimeZoneInfo.Local);

    /// <summary>
    /// The midnight in <paramref name="zone"/> that began <paramref name="now"/>'s day there. Where the clocks skip midnight (a daylight
    /// saving change at 00:00), the day begins at the first valid time after it.
    /// </summary>
    public static DateTimeOffset Midnight(DateTimeOffset now, TimeZoneInfo zone)
    {
        var day = TimeZoneInfo.ConvertTime(now, zone).Date;
        var start = day;
        while (zone.IsInvalidTime(start)) start = start.AddMinutes(30);
        return new DateTimeOffset(start, zone.GetUtcOffset(start));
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

    /// <summary>
    /// #562: the percentage points of <paramref name="kind"/> used today in <paramref name="zone"/>, from the history's readings up to
    /// <paramref name="now"/>; only rises count (a reset is never negative use). Counted from midnight when a reading from shortly before
    /// it gives the level then, else from the day's first reading. Null when today has no reading of the window, or only one and nothing
    /// to compare it with: then nothing is known, which is not 0.
    /// </summary>
    public static TodayWindow? Window(IEnumerable<UsageSample>? samples, UsageKind kind, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (samples is null) return null;
        var midnight = Midnight(now, zone);
        long start = midnight.ToUnixTimeSeconds(), end = now.ToUnixTimeSeconds();
        var known = samples.Where(s => s.T <= end && s.Of(kind).Used is { } u && double.IsFinite(u)).OrderBy(s => s.T).ToList();
        var today = known.Where(s => s.T > start).ToList();
        if (today.Count == 0) return null;
        var baseline = known.LastOrDefault(s => s.T <= start);
        var fromMidnight = baseline is not null && baseline.T >= start - (long)MaxBaselineAge.TotalSeconds;
        List<UsageSample> series = fromMidnight ? [baseline!, .. today] : today;
        if (series.Count < 2) return null;
        var points = Math.Round(UsageChartModel.Consumption(series, kind).Sum(c => c.Used), 1);
        return new(kind, Math.Max(0, points), fromMidnight ? midnight : today[0].At, fromMidnight);
    }

    /// <summary>#562: <see cref="Window"/> for each of <paramref name="kinds"/> that has a today, in their order.</summary>
    public static IReadOnlyList<TodayWindow> Windows(IEnumerable<UsageSample>? samples, IEnumerable<UsageKind> kinds, DateTimeOffset now, TimeZoneInfo zone)
    {
        var list = samples?.ToList();
        return kinds.Select(kind => Window(list, kind, now, zone)).OfType<TodayWindow>().ToArray();
    }

    /// <summary>
    /// #562: the tokens of <paramref name="readings"/> (already filtered to the model or tab wanted) measured since midnight in
    /// <paramref name="zone"/> up to <paramref name="now"/>, with the busiest local day's total. Null when the history has no reading at
    /// all (nothing was measured, or the source could not say); with readings on earlier days only, today's 0 is a real 0.
    /// </summary>
    internal static TodayTokens? Tokens(IEnumerable<TokenReading>? readings, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (readings is null) return null;
        var list = readings.Where(r => r.At <= now).ToList();
        if (list.Count == 0) return null;
        var midnight = Midnight(now, zone);
        var today = list.Where(r => r.At >= midnight).ToList();
        long input = today.Sum(r => r.Input), output = today.Sum(r => r.Output);
        var peak = list.GroupBy(r => TimeZoneInfo.ConvertTime(r.At, zone).Date).Max(g => g.Sum(r => r.Total));
        return new(input, output, today.Count, Math.Max(peak, input + output), midnight);
    }
}
