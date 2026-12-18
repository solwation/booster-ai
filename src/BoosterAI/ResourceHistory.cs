namespace BoosterAI;

internal readonly record struct ResourceSample(DateTime At, double CpuShare, long MemoryBytes, GpuReading? Gpu);

/// <summary>
/// The peaks of the readings of one <see cref="ResourceHistory.FoldWidth"/> slot older than the raw readings (#659): each value's highest
/// reading, the GPU's own and whole-WSL shares apart (null when none was measured), at the slot's last reading.
/// </summary>
internal readonly record struct ResourcePeak(DateTime At, double CpuShare, long MemoryBytes, double? GpuShare, double? WslShare)
{
    public static ResourcePeak Of(ResourceSample sample) => new(sample.At, sample.CpuShare, sample.MemoryBytes,
        sample.Gpu is { WholeWsl: false } own ? own.Share : null, sample.Gpu is { WholeWsl: true } wsl ? wsl.Share : null);

    public ResourcePeak Merge(ResourceSample sample)
    {
        var next = Of(sample);
        return new(next.At > At ? next.At : At, Math.Max(CpuShare, next.CpuShare), Math.Max(MemoryBytes, next.MemoryBytes),
            Max(GpuShare, next.GpuShare), Max(WslShare, next.WslShare));
    }

    private static double? Max(double? a, double? b) => a is { } x && b is { } y ? Math.Max(x, y) : a ?? b;
}

/// <summary>
/// The readings of the existing tab status poll, kept in memory per tab: the last <see cref="RawRetention"/> as measured, then
/// (#659) up to <see cref="Retention"/> as the peaks of each <see cref="FoldWidth"/>, since the bars only show each interval's peak.
/// </summary>
internal sealed class ResourceHistory
{
    public static readonly TimeSpan Retention = TimeSpan.FromHours(3);
    /// <summary>How long readings stay as measured; <see cref="Recent"/> and <see cref="Latest"/> see only these.</summary>
    public static readonly TimeSpan RawRetention = TimeSpan.FromMinutes(30);
    /// <summary>The slot older readings are folded into; a sixth of the shortest bar that reaches past the raw readings (1 h: 120 s).</summary>
    internal static readonly TimeSpan FoldWidth = TimeSpan.FromSeconds(20);
    internal const int Capacity = 1024;
    /// <summary>One folded slot per <see cref="FoldWidth"/> of the whole retention, so the cap keeps all 3 h also when <see cref="Capacity"/> folds early.</summary>
    internal static readonly int FoldCapacity = (int)(Retention / FoldWidth) + 2;
    internal const int BucketCount = 30;
    private const double GiB = 1L << 30;
    private readonly Queue<ResourceSample> _samples = new();
    private readonly List<ResourcePeak> _folded = [];
    private readonly List<BoostPeriod> _boosts = [];

    /// <summary>For tests: the readings and folded slots kept.</summary>
    internal (int Raw, int Folded) Count => (_samples.Count, _folded.Count);

    /// <summary>Only confirmed priority transitions enter this history; offers and pending operations do not.</summary>
    internal void SetBoosted(bool active, DateTime at)
    {
        Trim(at);
        var open = _boosts.LastOrDefault() is { End: null };
        if (active == open) return;
        if (active)
        {
            if (_boosts.Count == Capacity) _boosts.RemoveAt(0);
            _boosts.Add(new(at, null));
        }
        else if (_boosts.Count > 0)
        {
            var last = _boosts[^1];
            _boosts[^1] = last with { End = at < last.Start ? last.Start : at };
        }
    }

    internal IReadOnlyList<BoostPeriod> Boosts(DateTime now, TimeSpan span)
    {
        Trim(now);
        // Keep a real stop after the latest reading: clipping it to that reading would make
        // the half-open interval incorrectly classify that final point as unboosted. Drawing clips its own bounds.
        return BoostPeriod.Clip(_boosts, now - span, now, clipEnd: false);
    }

    public void Add(ResourceSample sample)
    {
        Trim(sample.At);
        if (_samples.Count == Capacity) Fold(_samples.Dequeue());
        _samples.Enqueue(sample);
    }

    /// <summary>The newest reading; null before the first.</summary>
    public ResourceSample? Latest => _samples.Count > 0 ? _samples.Last() : null;

    /// <summary>The raw readings of the last <paramref name="span"/> (at most <see cref="RawRetention"/>) up to <paramref name="now"/>, oldest first (#534).</summary>
    public IReadOnlyList<ResourceSample> Recent(DateTime now, TimeSpan span) => [.. _samples.Where(s => s.At > now - span && s.At <= now)];

    private void Trim(DateTime now)
    {
        var cutoff = now - Retention;
        while (_samples.TryPeek(out var oldest) && oldest.At <= now - RawRetention) Fold(_samples.Dequeue());
        var expired = 0;
        while (expired < _folded.Count && _folded[expired].At <= cutoff) expired++;
        _folded.RemoveRange(0, expired);
        _boosts.RemoveAll(p => p.End is { } end && end <= cutoff);
        if (_boosts.Count > 0 && _boosts[0].Start < cutoff) _boosts[0] = _boosts[0] with { Start = cutoff };
    }

    /// <summary>Folds a reading leaving the raw ones into its <see cref="FoldWidth"/> slot, keeping each value's peak.</summary>
    private void Fold(ResourceSample sample)
    {
        if (_folded.Count > 0 && Slot(sample.At) <= Slot(_folded[^1].At))
        {
            _folded[^1] = _folded[^1].Merge(sample);
            return;
        }
        if (_folded.Count == FoldCapacity) _folded.RemoveAt(0);
        _folded.Add(ResourcePeak.Of(sample));
    }

    private static long Slot(DateTime at) => at.Ticks / FoldWidth.Ticks;

    public static IReadOnlyList<ResourceHistogramData> Build(ResourceHistory? history, DateTime now, TimeSpan span, bool expectWholeWsl = false)
    {
        history?.Trim(now);
        var start = now - span;
        var cpu = new double?[BucketCount];
        var memory = new double?[BucketCount];
        var gpu = new double?[BucketCount];
        var wsl = new double?[BucketCount];
        if (history is not null)
        {
            // A folded slot counts in the bar of its last reading; it spans at most a sixth of the shortest bar that reaches back to it (1 h: 120 s).
            foreach (var peak in history._folded.Concat(history._samples.Select(ResourcePeak.Of)))
            {
                // The intervals are open on the left, closed on the right, so the latest poll lands in the last bar.
                if (peak.At <= start || peak.At > now) continue;
                var index = (int)(((peak.At - start).Ticks * BucketCount - 1) / span.Ticks);
                Peak(cpu, index, peak.CpuShare * 100);
                Peak(memory, index, peak.MemoryBytes / GiB);
                if (peak.GpuShare is { } own) Peak(gpu, index, own * 100);
                if (peak.WslShare is { } whole) Peak(wsl, index, whole * 100);
            }
        }

        var charts = new List<ResourceHistogramData>
        {
            new(start, now, cpu, "cpu", "ResourceCpuBrush", Scale(cpu, 25), "%"),
            new(start, now, memory, "memory", "ResourceMemoryBrush", Scale(memory, 1), "GiB"),
        };
        var showWsl = expectWholeWsl || wsl.Any(value => value.HasValue);
        if (!showWsl || gpu.Any(value => value.HasValue)) charts.Add(new(start, now, gpu, "gpu", "ResourceGpuBrush", 100, "%"));
        if (showWsl) charts.Add(new(start, now, wsl, "wsl", "ResourceGpuBrush", 100, "%"));
        var boosts = history?.Boosts(now, span) ?? [];
        return charts.Select(chart => chart with { BoostPeriods = boosts }).ToArray();
    }

    private static void Peak(double?[] buckets, int index, double value) =>
        buckets[index] = Math.Max(buckets[index] ?? value, value);

    private static double Scale(double?[] values, int step) => Math.Max(step * 2, Math.Ceiling((values.Max() ?? 0) / (step * 2)) * (step * 2));
}

public sealed record ResourceHistogramData(DateTime Start, DateTime End, IReadOnlyList<double?> Peaks, string Key, string BrushKey,
    double Scale, string Unit)
{
    public IReadOnlyList<BoostPeriod> BoostPeriods { get; init; } = [];
    public string Name => Loc.Get("resource.history." + Key);
    public bool HasReadings => Peaks.Any(value => value.HasValue);
    public string AccessibleName => $"{Name} · {(HasReadings ? Loc.Format("resource.history.peak", Loc.Number(Peaks.Max()!.Value, "0.##"), Unit)
        : Loc.Get("resource.history.empty"))}" + (BoostPeriods.Count > 0 ? ". " + Loc.Get("resource.boost.legend") : "");
}
