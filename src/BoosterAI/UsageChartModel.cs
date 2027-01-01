namespace BoosterAI;

/// <summary>One point of a usage curve (#349): used share at a time.</summary>
public readonly record struct UsagePoint(DateTimeOffset At, double Used);

/// <summary>One window's curve in the chart (#349): its kind, legend label and points in time order.</summary>
public sealed record UsageLine(UsageKind Kind, string Label, IReadOnlyList<UsagePoint> Points)
{
    /// <summary>
    /// #725: the window's own label ("5 h") when <see cref="Label"/> also names an account, so the series choices offer each window once;
    /// null when the label is the window's.
    /// </summary>
    public string? Window { get; init; }

    /// <summary>#725: the line's dash pattern (0 solid, 1 dashed, 2 dotted, then again), which tells several accounts' lines of one window apart.</summary>
    public int Dash { get; init; }
}

/// <summary>
/// The 5 h window's consumption per hour (#349) during the last hour (<see cref="Recent"/>) and the account's normal pace
/// (<see cref="Normal"/>: the median of its earlier active hours, null with fewer than <see cref="UsageBurn.MinActiveHours"/>).
/// <see cref="Unusual"/> from <see cref="UsageBurn.UnusualFactor"/> times the normal.
/// </summary>
public sealed record UsageBurn(UsageKind Kind, double Recent, double? Normal)
{
    public const int MinActiveHours = 3;
    public const double UnusualFactor = 2;

    /// <summary>A pace well above the normal one, and not a trifle (at least 5 percentage points an hour).</summary>
    public bool Unusual => Normal is { } n && Recent >= UnusualFactor * n && Recent >= 5;

    /// <summary>"5 h: 12 %/h senaste timmen · normalt 6 %/h"; empty when there is nothing to say.</summary>
    public string Text(string label)
    {
        if (Recent <= 0 && Normal is null) return "";
        var recent = Recent <= 0 ? Loc.Get("usage.burn.none") : Loc.Format("usage.burn.recent", Rate(Recent));
        var text = label + ": " + recent;
        if (Normal is { } n) text += " · " + Loc.Format("usage.burn.normal", Rate(n));
        if (Unusual) text += " · " + Loc.Format("usage.burn.unusual", Loc.Number(Recent / Normal!.Value, "0.#"));
        return text;
    }

    private static string Rate(double perHour) => Loc.Number(perHour, perHour < 10 ? "0.#" : "0");
}

/// <summary>Everything the chart draws (#349) for a time range: curves, tab start lines and the burn rate.</summary>
public sealed record UsageChartData(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<UsageLine> Lines, IReadOnlyList<DateTimeOffset> Starts, UsageBurn? Burn)
{
    public TimeSpan Span => To - From;

    /// <summary>"Senaste 6 h" / "Senaste 3 dygnen" for the chart's caption.</summary>
    public string SpanText => UsageChartModel.SpanText(Span);

    /// <summary>The burn-rate line under the chart; empty without one.</summary>
    public string BurnText => Burn is { } b ? b.Text(Lines.FirstOrDefault(l => l.Kind == b.Kind)?.Label ?? "") : "";
}

/// <summary>
/// Turns an account's <see cref="UsageSeries"/> into chart data (#349). Pure: the caller passes <c>now</c> and, when it wants a fixed
/// range (the full-screen view of #350), <c>from</c>/<c>to</c>; without them <see cref="ChooseSpan"/> fits the range to the data.
/// A window's reset is a drop to 0 at its reset time, never a fall in use: the level stays until the reset, starts again at 0 and
/// rises to the next reading. A curve continues at its last level until now while its window runs.
/// </summary>
public static class UsageChartModel
{
    /// <summary>The ranges the popup chooses from: the shortest one that holds all the history, at most a week.</summary>
    public static readonly TimeSpan[] Spans =
        [TimeSpan.FromHours(1), TimeSpan.FromHours(3), TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromDays(1), TimeSpan.FromDays(3), TimeSpan.FromDays(7)];

    /// <summary>A drop of more than this many percentage points between two readings of the same window is a reset too (no reset time known).</summary>
    public const double ResetDrop = 0.5;

    /// <summary>The shortest of <see cref="Spans"/> that covers <paramref name="available"/> history; the longest when more exists.</summary>
    public static TimeSpan ChooseSpan(TimeSpan available) => Spans.FirstOrDefault(s => s >= available, Spans[^1]);

    public static string SpanText(TimeSpan span) => span < TimeSpan.FromDays(1)
        ? Loc.Format("usage.span.hours", Loc.Number(span.TotalHours, "0"))
        : span == TimeSpan.FromDays(1) ? Loc.Get("usage.span.day") : Loc.Format("usage.span.days", Loc.Number(span.TotalDays, "0"));

    /// <summary>
    /// The chart for <paramref name="series"/>; null without at least two readings. <paramref name="includeFable"/> adds Claude's Fable
    /// quota (the tab runs a Fable model); <paramref name="sessionLabel"/> is the 5 h window's label ("5 h").
    /// </summary>
    public static UsageChartData? Build(UsageSeries? series, DateTimeOffset now, bool includeFable = false, string? sessionLabel = null,
        DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        if (series is null || series.Samples.Count < 2) return null;
        var end = to ?? now;
        var start = from ?? end - ChooseSpan(end - series.Samples[0].At);
        var kinds = new List<(UsageKind Kind, string Label)> { (UsageKind.Session, sessionLabel ?? Loc.Format("account.limit.hours", "5")), (UsageKind.Week, Loc.Get("account.limit.week")) };
        if (includeFable) kinds.Add((UsageKind.Fable, Loc.Get("account.limit.fable")));
        kinds.Add((UsageKind.Spend, Loc.Get("account.limit.spend")));
        var lines = kinds.Select(k => new UsageLine(k.Kind, k.Label, Clip(Curve(series.Samples, k.Kind, end), start, end)))
            .Where(l => l.Points.Count > 0).ToList();
        if (lines.Count == 0) return null;
        var starts = series.Starts.Select(DateTimeOffset.FromUnixTimeSeconds).Where(t => t >= start && t <= end).ToList();
        return new UsageChartData(start, end, lines, starts, Burn(series.Samples, now));
    }

    // #803: ignore a single stale reading when the next report for this same quota
    // recovers within one normal history interval. Keep the raw history and pending dips.
    private static IEnumerable<UsageSample> Readings(IReadOnlyList<UsageSample> samples, UsageKind kind)
    {
        (double? Used, long? Reset) previous = default;
        for (var i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            var current = sample.Of(kind);
            if (current.Used is not { } used) continue;
            if (previous is ({ } level, { } end) && used < level && sample.T < end
                && (current.ResetsAt == end || current.ResetsAt is null && used == 0))
            {
                var j = i + 1;
                while (j < samples.Count && samples[j].Of(kind).Used is null) j++;
                if (j < samples.Count && samples[j].T < end
                    && samples[j].T - sample.T <= UsageHistory.UnchangedInterval.TotalSeconds
                    && samples[j].Of(kind) is ({ } next, var reset) && reset == end && next >= level)
                    continue;
            }
            previous = current;
            yield return sample;
        }
    }

    /// <summary>
    /// The points of one window's curve up to <paramref name="now"/>, with each reset as a vertical drop to 0 (see the class summary).
    /// </summary>
    public static List<UsagePoint> Curve(IReadOnlyList<UsageSample> samples, UsageKind kind, DateTimeOffset now)
    {
        var points = new List<UsagePoint>();
        (double Used, long? Reset, long T)? prev = null;
        foreach (var s in Readings(samples, kind))
        {
            if (s.Of(kind) is not ({ } used, var reset)) continue;
            if (prev is { } p && ResetBetween(p.Used, p.Reset, p.T, used, reset, s.T) is { } at)
            {
                points.Add(new(DateTimeOffset.FromUnixTimeSeconds(at), p.Used));
                points.Add(new(DateTimeOffset.FromUnixTimeSeconds(at), 0));
            }
            points.Add(new(s.At, used));
            prev = (used, reset, s.T);
        }
        if (prev is { } last && now > DateTimeOffset.FromUnixTimeSeconds(last.T))
        {
            if (last.Reset is { } r && DateTimeOffset.FromUnixTimeSeconds(r) <= now)
            {
                points.Add(new(DateTimeOffset.FromUnixTimeSeconds(r), last.Used));
                points.Add(new(DateTimeOffset.FromUnixTimeSeconds(r), 0));
                points.Add(new(now, 0));
            }
            else points.Add(new(now, last.Used));
        }
        return points;
    }

    /// <summary>
    /// When the window reset between two readings (Unix seconds), or null when it did not: its old reset time passed before the new
    /// reading, or (no reset time) the level fell by more than <see cref="ResetDrop"/>; the drop is then put at the new reading.
    /// </summary>
    public static long? ResetBetween(double prevUsed, long? prevReset, long prevT, double used, long? reset, long t)
    {
        if (prevReset is { } r && r <= t && r != reset) return Math.Max(r, prevT);
        // A correction within a known, unexpired window is not a new window.
        if (prevReset is { } end && end > t && reset == end) return null;
        if (used < prevUsed - ResetDrop && (prevReset is null || reset is null || reset == prevReset || reset > prevReset)) return t;
        return null;
    }

    /// <summary>The consumption between readings (#349), percentage points per interval end; after a reset the new level counts from 0.</summary>
    public static List<(long T, double Used)> Consumption(IReadOnlyList<UsageSample> samples, UsageKind kind)
    {
        var result = new List<(long, double)>();
        (double Used, long? Reset, long T)? prev = null;
        foreach (var s in Readings(samples, kind))
        {
            if (s.Of(kind) is not ({ } used, var reset)) continue;
            if (prev is { } p)
            {
                var delta = ResetBetween(p.Used, p.Reset, p.T, used, reset, s.T) is null ? Math.Max(0, used - p.Used) : used;
                result.Add((s.T, delta));
            }
            prev = (used, reset, s.T);
        }
        return result;
    }

    /// <summary>
    /// The burn rate (#349) of the 5 h window (the week when the account has none): consumption in the last hour against the median
    /// of the earlier clock hours in which the window rose. Null without two readings of either window.
    /// </summary>
    public static UsageBurn? Burn(IReadOnlyList<UsageSample> samples, DateTimeOffset now)
    {
        foreach (var kind in new[] { UsageKind.Session, UsageKind.Week })
        {
            if (samples.Count(s => s.Of(kind).Used is not null) < 2) continue;
            var steps = Consumption(samples, kind);
            var hourAgo = (now - TimeSpan.FromHours(1)).ToUnixTimeSeconds();
            var recent = steps.Where(x => x.T > hourAgo && x.T <= now.ToUnixTimeSeconds()).Sum(x => x.Used);
            var active = steps.Where(x => x.T <= hourAgo).GroupBy(x => x.T / 3600).Select(g => g.Sum(x => x.Used)).Where(v => v > 0).Order().ToList();
            double? normal = active.Count >= UsageBurn.MinActiveHours
                ? active.Count % 2 == 1 ? active[active.Count / 2] : (active[active.Count / 2 - 1] + active[active.Count / 2]) / 2
                : null;
            return new UsageBurn(kind, recent, normal);
        }
        return null;
    }

    /// <summary>
    /// The value a curve has in force at <paramref name="t"/> (#354): its last point at or before it, as a step, never a value
    /// interpolated between two readings. A reset's drop to 0 is two points at one time, so from that moment the value is 0. Null before
    /// the curve's first point; after its last point the last value stays.
    /// </summary>
    public static double? ValueAt(IReadOnlyList<UsagePoint> points, DateTimeOffset t)
    {
        int lo = 0, hi = points.Count; // first index with At > t
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (points[mid].At <= t) lo = mid + 1; else hi = mid;
        }
        return lo == 0 ? null : points[lo - 1].Used;
    }

    /// <summary>The times a curve drops to 0 (#354): two points at one time where the second is lower.</summary>
    public static List<DateTimeOffset> ResetTimes(IReadOnlyList<UsagePoint> points)
    {
        var result = new List<DateTimeOffset>();
        for (var i = 1; i < points.Count; i++)
            if (points[i].At == points[i - 1].At && points[i].Used < points[i - 1].Used) result.Add(points[i].At);
        return result;
    }

    /// <summary>The time in <paramref name="times"/> closest to <paramref name="t"/> within <paramref name="tolerance"/>, or null.</summary>
    public static DateTimeOffset? Nearest(IEnumerable<DateTimeOffset> times, DateTimeOffset t, TimeSpan tolerance)
    {
        DateTimeOffset? best = null;
        foreach (var x in times)
            if ((x - t).Duration() <= tolerance && (best is null || (x - t).Duration() < (best.Value - t).Duration())) best = x;
        return best;
    }

    /// <summary>The part of a curve inside the range: points outside are cut at the edges (interpolated), so lines enter and leave.</summary>
    public static List<UsagePoint> Clip(List<UsagePoint> points, DateTimeOffset from, DateTimeOffset to)
    {
        var result = new List<UsagePoint>();
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (p.At < from)
            {
                if (i + 1 < points.Count && points[i + 1].At > from) result.Add(new(from, Lerp(p, points[i + 1], from)));
                continue;
            }
            if (p.At > to)
            {
                if (i > 0 && points[i - 1].At < to) result.Add(new(to, Lerp(points[i - 1], p, to)));
                break;
            }
            result.Add(p);
        }
        return result;
    }

    private static double Lerp(UsagePoint a, UsagePoint b, DateTimeOffset at)
    {
        var span = (b.At - a.At).TotalSeconds;
        return span <= 0 ? b.Used : a.Used + (b.Used - a.Used) * (at - a.At).TotalSeconds / span;
    }
}
