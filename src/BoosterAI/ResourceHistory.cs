namespace BoosterAI;

internal readonly record struct ResourceSample(DateTime At, double CpuShare, long MemoryBytes, GpuReading? Gpu);

/// <summary>Recent raw readings from the existing tab status poll, kept in memory per tab.</summary>
internal sealed class ResourceHistory
{
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(30);
    internal const int Capacity = 1024;
    internal const int BucketCount = 30;
    private const double GiB = 1L << 30;
    private readonly Queue<ResourceSample> _samples = new();
    private readonly List<BoostPeriod> _boosts = [];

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
        if (_samples.Count == Capacity) _samples.Dequeue();
        _samples.Enqueue(sample);
    }

    /// <summary>The newest reading; null before the first.</summary>
    public ResourceSample? Latest => _samples.Count > 0 ? _samples.Last() : null;

    /// <summary>The readings of the last <paramref name="span"/> up to <paramref name="now"/>, oldest first (#534).</summary>
    public IReadOnlyList<ResourceSample> Recent(DateTime now, TimeSpan span) => [.. _samples.Where(s => s.At > now - span && s.At <= now)];

    private void Trim(DateTime now)
    {
        var cutoff = now - Retention;
        while (_samples.TryPeek(out var oldest) && oldest.At <= cutoff) _samples.Dequeue();
        _boosts.RemoveAll(p => p.End is { } end && end <= cutoff);
        if (_boosts.Count > 0 && _boosts[0].Start < cutoff) _boosts[0] = _boosts[0] with { Start = cutoff };
    }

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
            foreach (var sample in history._samples)
            {
                // The intervals are open on the left, closed on the right, so the latest poll lands in the last bar.
                if (sample.At <= start || sample.At > now) continue;
                var index = (int)(((sample.At - start).Ticks * BucketCount - 1) / span.Ticks);
                Peak(cpu, index, sample.CpuShare * 100);
                Peak(memory, index, sample.MemoryBytes / GiB);
                if (sample.Gpu is { } reading) Peak(reading.WholeWsl ? wsl : gpu, index, reading.Share * 100);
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
