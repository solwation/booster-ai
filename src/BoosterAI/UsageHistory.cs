using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoosterAI;

/// <summary>
/// One reading of an account's plan limits kept in the usage history (#349), at <see cref="T"/> (Unix seconds: when the agent reported
/// it, <see cref="AccountLimits.At"/>). Each window has its used share and its reset time (Unix seconds), null when the reading did not
/// have that window: S the 5 h window, W the week, F Claude's Fable quota, P a spend limit (#294), C Codex's credit balance (#293).
/// #478: the start page's credit rows too, so they get a today share (<see cref="TodayUsage"/>): E the used share of Claude's usage
/// credits (#428: spent of the monthly cap; Claude reports no reset time, so a fall in the level is its reset) and M, Mr Codex's monthly
/// credit limit (#297). Older files lack them and read as before; a null field is not written, so files without credits stay unchanged.
/// #481: <see cref="At"/> is computed from T and not written; older files that carry it as "At" read as before (it is skipped).
/// </summary>
public sealed record UsageSample(
    [property: JsonPropertyName("t")] long T,
    [property: JsonPropertyName("s"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? S = null,
    [property: JsonPropertyName("sr"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Sr = null,
    [property: JsonPropertyName("w"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? W = null,
    [property: JsonPropertyName("wr"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Wr = null,
    [property: JsonPropertyName("f"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? F = null,
    [property: JsonPropertyName("fr"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Fr = null,
    [property: JsonPropertyName("p"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? P = null,
    [property: JsonPropertyName("pr"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Pr = null,
    [property: JsonPropertyName("c"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? C = null,
    [property: JsonPropertyName("e"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? E = null,
    [property: JsonPropertyName("m"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? M = null,
    [property: JsonPropertyName("mr"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Mr = null)
{
    [JsonIgnore] public DateTimeOffset At => DateTimeOffset.FromUnixTimeSeconds(T);

    /// <summary>
    /// The reading as a sample; null without a report time or without any level worth keeping. <paramref name="monthly"/> (#478): a Codex
    /// account's monthly credit limit, which comes from its own read (<see cref="CodexAppRead"/>), not from the limits.
    /// </summary>
    public static UsageSample? From(AccountLimits limits, MonthlyCredits? monthly = null)
    {
        if (limits.At is not { } at) return null;
        static long? Unix(DateTimeOffset? t) => t?.ToUnixTimeSeconds();
        double? credits = limits.Credits?.Balance is { } b && decimal.TryParse(b.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var c) ? (double)c : null;
        var sample = new UsageSample(at.ToUnixTimeSeconds(), limits.Session?.UsedPercent, Unix(limits.Session?.ResetsAt), limits.Week?.UsedPercent,
            Unix(limits.Week?.ResetsAt), limits.Fable?.UsedPercent, Unix(limits.Fable?.ResetsAt), limits.Spend?.UsedPercent, Unix(limits.Spend?.ResetsAt), credits,
            CreditsShare(limits.Credits), monthly?.UsedPercent, Unix(monthly?.ResetsAt));
        return sample.S is null && sample.W is null && sample.F is null && sample.P is null && sample.C is null && sample.E is null && sample.M is null ? null : sample;
    }

    /// <summary>
    /// The used share of Claude's usage credits (#428): spent of the monthly cap, as the start page's credits row shows it; null without
    /// both amounts or with no cap.
    /// </summary>
    public static double? CreditsShare(LimitCredits? credits) =>
        credits is { Used: { } spent, Limit: { } cap } && cap > 0 ? (double)(spent / cap * 100) : null;

    /// <summary>The used share and reset time of one window.</summary>
    public (double? Used, long? ResetsAt) Of(UsageKind kind) => kind switch
    {
        UsageKind.Session => (S, Sr),
        UsageKind.Week => (W, Wr),
        UsageKind.Fable => (F, Fr),
        UsageKind.Spend => (P, Pr),
        UsageKind.Credits => (E, null),
        UsageKind.Monthly => (M, Mr),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The same levels and reset times (the time aside).</summary>
    public bool SameLevels(UsageSample other) => this with { T = 0 } == other with { T = 0 };
}

/// <summary>
/// The percentage windows in the history: the usage chart draws the first four (#349); <see cref="Credits"/> (Claude's usage credits)
/// and <see cref="Monthly"/> (Codex's monthly credit limit) only give the start page's credit rows their today share (#478).
/// </summary>
public enum UsageKind { Session, Week, Fable, Spend, Credits, Monthly }

/// <summary>An agent and account's history (#349): its readings in time order and when a tab using it started or restarted.</summary>
public sealed class UsageSeries
{
    [JsonPropertyName("samples")] public List<UsageSample> Samples { get; set; } = [];

    /// <summary>Unix seconds of each tab start or restart with this agent and account.</summary>
    [JsonPropertyName("starts")] public List<long> Starts { get; set; } = [];

    internal UsageSeries Copy() => new() { Samples = [.. Samples], Starts = [.. Starts] };

    internal long LastActivity => Math.Max(Samples.Count > 0 ? Samples[^1].T : 0, Starts.Count > 0 ? Starts[^1] : 0);
}

/// <summary>The history file's content (#349): version and the series per "agent|account directory" key.</summary>
public sealed class UsageHistoryFile
{
    [JsonPropertyName("v")] public int Version { get; set; } = 1;
    [JsonPropertyName("series")] public Dictionary<string, UsageSeries> Series { get; set; } = [];
}

/// <summary>
/// The persistent usage history (#349), per agent and account like <see cref="AccountLimits"/>: every new reading of an account's
/// levels and every tab start, kept in <c>usage-history.json</c> next to the config (never in config.json) so it survives restarts.
/// A reading is recorded once per report time (the agent's own <see cref="AccountLimits.At"/>); readings closer than
/// <see cref="MinInterval"/> replace the previous one and an unchanged level is kept again only after <see cref="UnchangedInterval"/>.
/// Pruned on every change: older than <see cref="Keep"/>, more than <see cref="MaxSamples"/>/<see cref="MaxStarts"/> per series and
/// more than <see cref="MaxSeries"/> series (the least recently active go first), so the file stays well under a megabyte.
/// A missing, unreadable or corrupt file is an empty history. Thread-safe: readings arrive off the UI thread.
/// Reused by the full-screen view (#350): <see cref="Series"/> gives a snapshot, <see cref="UsageChartModel.Build"/> any time range.
/// </summary>
public sealed class UsageHistory : IDisposable
{
    public const string FileName = "usage-history.json";
    public static readonly TimeSpan Keep = TimeSpan.FromDays(14);
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan UnchangedInterval = TimeSpan.FromMinutes(15);
    public const int MaxSamples = 4000;
    public const int MaxStarts = 300;
    public const int MaxSeries = 64;

    private readonly object _lock = new();
    private readonly DebouncedFileWriter? _writer;
    private readonly UsageHistoryFile _data;

    /// <param name="file">Where the history is kept between runs; null keeps it in memory only (tests, screenshots).</param>
    /// <param name="writeDelay">How long after a change the file is written; tests pass a short one or call <see cref="Flush"/>.</param>
    public UsageHistory(string? file = null, TimeSpan? writeDelay = null)
    {
        _data = Load(file);
        if (file is not null)
            _writer = new DebouncedFileWriter(file, () => { lock (_lock) return JsonSerializer.Serialize(_data, UsageHistoryJson.Default.UsageHistoryFile); }, writeDelay);
    }

    /// <summary>Raised after each write of the file (tests).</summary>
    internal event Action? Written { add { if (_writer is not null) _writer.Written += value; } remove { if (_writer is not null) _writer.Written -= value; } }

    public static string Key(string cli, string key) => cli + "|" + key;

    /// <summary>Records a reading, with a Codex account's monthly credit limit when known (#478); true when it added or replaced a sample.</summary>
    public bool Record(string cli, string key, AccountLimits limits, DateTimeOffset now, MonthlyCredits? monthly = null)
    {
        if (UsageSample.From(limits, monthly) is not { } sample) return false;
        lock (_lock)
        {
            var series = SeriesFor(Key(cli, key));
            var list = series.Samples;
            if (list.Count > 0)
            {
                var last = list[^1];
                if (sample.T <= last.T) return false; // the same (or an older) report
                if (sample.SameLevels(last) && sample.T - last.T < UnchangedInterval.TotalSeconds) return false;
                // Two close readings: the newer replaces the newer of the pair, so the curve keeps its start.
                if (sample.T - last.T < MinInterval.TotalSeconds && list.Count > 1 && last.T - list[^2].T < MinInterval.TotalSeconds) list.RemoveAt(list.Count - 1);
            }
            list.Add(sample);
            Prune(now);
        }
        Save();
        return true;
    }

    /// <summary>A tab with this agent and account started or restarted at <paramref name="at"/> (a vertical line in the chart).</summary>
    public void MarkStart(string cli, string key, DateTimeOffset at)
    {
        lock (_lock)
        {
            var starts = SeriesFor(Key(cli, key)).Starts;
            var t = at.ToUnixTimeSeconds();
            if (starts.Count > 0 && Math.Abs(starts[^1] - t) < 5) return; // tabs started together: one line
            starts.Add(t);
            starts.Sort();
            Prune(at);
        }
        Save();
    }

    /// <summary>A copy of the agent and account's history; null when there is none.</summary>
    public UsageSeries? Series(string cli, string key)
    {
        lock (_lock) return _data.Series.TryGetValue(Key(cli, key), out var s) ? s.Copy() : null;
    }

    /// <summary>Replaces a series (screenshots' invented history).</summary>
    internal void Set(string cli, string key, UsageSeries series)
    {
        lock (_lock) _data.Series[Key(cli, key)] = series.Copy();
    }

    private UsageSeries SeriesFor(string key)
    {
        if (!_data.Series.TryGetValue(key, out var series)) _data.Series[key] = series = new UsageSeries();
        return series;
    }

    private void Prune(DateTimeOffset now)
    {
        var oldest = (now - Keep).ToUnixTimeSeconds();
        foreach (var (key, s) in _data.Series.ToList())
        {
            s.Samples.RemoveAll(x => x.T < oldest);
            if (s.Samples.Count > MaxSamples) s.Samples.RemoveRange(0, s.Samples.Count - MaxSamples);
            s.Starts.RemoveAll(t => t < oldest);
            if (s.Starts.Count > MaxStarts) s.Starts.RemoveRange(0, s.Starts.Count - MaxStarts);
            if (s.Samples.Count == 0 && s.Starts.Count == 0) _data.Series.Remove(key);
        }
        foreach (var key in _data.Series.OrderByDescending(p => p.Value.LastActivity).Skip(MaxSeries).Select(p => p.Key).ToList())
            _data.Series.Remove(key);
    }

    private void Save() => _writer?.Schedule();

    /// <summary>Writes a pending change now (the file is otherwise written a few seconds after a change, off the caller's thread, #496).</summary>
    public void Flush() => _writer?.Flush();

    public void Dispose() => _writer?.Dispose();

    private static UsageHistoryFile Load(string? file)
    {
        try
        {
            if (file is not null && File.Exists(file)
                && JsonSerializer.Deserialize(File.ReadAllText(file), UsageHistoryJson.Default.UsageHistoryFile) is { Version: 1 } data)
            {
                // Hand-edited or damaged entries are dropped instead of failing: null lists, unsorted samples.
                foreach (var (key, s) in data.Series.ToList())
                {
                    if (s is null) { data.Series.Remove(key); continue; }
                    s.Samples = (s.Samples ?? []).Where(x => x is not null).OrderBy(x => x.T).ToList();
                    s.Starts = (s.Starts ?? []).Order().ToList();
                }
                return data;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
        return new UsageHistoryFile();
    }
}

[JsonSerializable(typeof(UsageHistoryFile))]
internal partial class UsageHistoryJson : JsonSerializerContext;
