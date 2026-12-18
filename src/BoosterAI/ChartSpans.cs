namespace BoosterAI;

/// <summary>
/// The ranges the charts offer and the last chosen one of each (#658): the resource history in minutes, the usage chart's period in
/// hours (0 fits it to the history, "Anpassad") and the token statistics' period in days (0 today, 1 the last 24 hours). Each choice is
/// saved as that plain number in config.json and is shared by every tab and account; a saved number no chart offers (an old,
/// hand-edited or removed choice) reads as the default, so choices can be added later without migrating anything.
/// </summary>
internal static class ChartSpans
{
    public static readonly IReadOnlyList<int> ResourceMinutes = [1, 5, 15, 30, 60, 180];
    public const int DefaultResourceMinutes = 5;
    public static readonly IReadOnlyList<int> UsageHours = [0, 6, 24, 72, 168, 336];
    public const int DefaultUsageHours = 0;
    public static readonly IReadOnlyList<int> StatisticsDays = [0, 1, 7, 14];
    public const int DefaultStatisticsDays = 7;

    /// <summary>A resource range's button text (#659): whole hours as hours, *1 h*, else minutes, *15 min*.</summary>
    public static string ResourceLabel(int minutes) => minutes % 60 == 0
        ? Loc.Format("resource.history.span.hours.short", minutes / 60) : Loc.Format("resource.history.span.short", minutes);

    /// <summary>A resource range's full name (#659), *Senaste timmen*, *Senaste 15 minuterna*.</summary>
    public static string ResourceName(int minutes) => minutes % 60 == 0
        ? Loc.FormatCount("resource.history.span.hours", minutes / 60) : Loc.FormatCount("resource.history.span", minutes);

    public static int Resource(int? saved) => Offered(saved, ResourceMinutes, DefaultResourceMinutes);
    public static int Usage(int? saved) => Offered(saved, UsageHours, DefaultUsageHours);
    public static int Statistics(int? saved) => Offered(saved, StatisticsDays, DefaultStatisticsDays);

    private static int Offered(int? saved, IReadOnlyList<int> choices, int fallback) => saved is { } value && choices.Contains(value) ? value : fallback;
}

public sealed partial class MainViewModel
{
    /// <summary>The resource history's range in minutes (#658), as saved or the default.</summary>
    internal int ResourceHistoryMinutes => ChartSpans.Resource(_cfg.ResourceHistoryMinutes);
    /// <summary>The usage chart's period in hours, 0 for the fitted range (#658), as saved or the default.</summary>
    internal int UsageChartHours => ChartSpans.Usage(_cfg.UsageChartHours);
    /// <summary>The token statistics' period in days, 0 for today (#658), as saved or the default.</summary>
    internal int StatisticsPeriodDays => ChartSpans.Statistics(_cfg.StatisticsPeriodDays);

    /// <summary>Remembers a chosen resource history range for every tab; saves config.json only when it changed.</summary>
    internal void RememberResourceHistoryMinutes(int minutes)
    {
        if (_cfg.ResourceHistoryMinutes == minutes) return;
        _cfg.ResourceHistoryMinutes = minutes;
        Save();
    }

    /// <summary>Remembers a chosen usage chart period for every tab; saves config.json only when it changed.</summary>
    internal void RememberUsageChartHours(int hours)
    {
        if (_cfg.UsageChartHours == hours) return;
        _cfg.UsageChartHours = hours;
        Save();
    }

    /// <summary>Remembers a chosen statistics period for every account and tab; saves config.json only when it changed.</summary>
    internal void RememberStatisticsPeriodDays(int days)
    {
        if (_cfg.StatisticsPeriodDays == days) return;
        _cfg.StatisticsPeriodDays = days;
        Save();
    }
}
