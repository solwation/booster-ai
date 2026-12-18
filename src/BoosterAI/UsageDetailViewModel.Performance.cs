using System.ComponentModel;

namespace BoosterAI;

/// <summary>The "Prestanda" section of the usage detail view (#352): one ring gauge per resource, CPU, memory and GPU.</summary>
public sealed partial class UsageDetailViewModel
{
    private ResourceGauge[]? _gauges;

    /// <summary>The resources in the working arc's order, CPU, memory, GPU (#322, #335), each with its history while the view is open.</summary>
    public IReadOnlyList<ResourceGauge> Gauges => ShowResourceHistory ? _gauges ??= CreateGauges() : [];

    /// <summary>Cores the CPU ring is measured against; tests set it.</summary>
    internal int Cores { get; set; } = Environment.ProcessorCount;

    private ResourceGauges.MemoryScaleInfo? _memoryScale;
    private bool _memoryScaleSet;

    /// <summary>Where the memory ring is full (#355): the machine's or WSL's memory, null when unknown (the fixed 8 GB scale). Probed once; tests and screenshots set it.</summary>
    internal ResourceGauges.MemoryScaleInfo? MemoryScaleInfo
    {
        get { if (!_memoryScaleSet) { _memoryScale = ResourceGauges.DetectMemoryScale(); _memoryScaleSet = true; } return _memoryScale; }
        set { _memoryScale = value; _memoryScaleSet = true; if (_gauges is { } g) TakeReading(g); }
    }

    private ResourceGauge[] CreateGauges()
    {
        var gauges = new ResourceGauge[]
        {
            new("cpu", Loc.Get("usage.detail.performance.cpu"), "ResourceCpuBrush"),
            new("memory", Loc.Get("usage.detail.performance.memory"), "ResourceMemoryBrush"),
            new("gpu", Loc.Get("usage.detail.performance.gpu"), "ResourceGpuBrush"),
        };
        Tab.PropertyChanged += OnResourcesChanged;
        TakeReading(gauges);
        return gauges;
    }

    private void OnResourcesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabViewModel.ResourceReading) && _gauges is { } gauges) TakeReading(gauges);
    }

    /// <summary>The tab's latest poll. #534: the reading as it was measured, not the smoothed one that steadies the status dot. The busiest process is the only per-process figure there is (CPU); memory and GPU are the tab's tree.</summary>
    private void TakeReading(ResourceGauge[] gauges, DateTime? at = null)
    {
        var busiest = Tab.ResourceBusiest is { Busiest: { } name } b
            ? Loc.Format("usage.detail.performance.busiest", name, Math.Round(b.BusiestShare * 100)) : "";
        var measuredAt = at ?? Tab.ResourceReadingAt ?? DateTime.UtcNow;
        var raw = Tab.ResourceCpuShare is not null && Tab.ResourceHistory?.Latest is { } latest && latest.At == measuredAt ? latest : (ResourceSample?)null;
        var recent = Tab.ResourceHistory?.Recent(measuredAt, GaugeRange.Span) ?? [];
        GaugeRange Range(Func<ResourceSample, GaugeReading> read) =>
            GaugeRange.Of([.. recent.Select(read)], recent.Count > 0 ? recent[0].At : measuredAt, measuredAt);
        var gpu = raw is { } r ? r.Gpu : Tab.ResourceGpuShare is { } share ? new GpuReading(share, Tab.ResourceGpuWholeWsl) : null;
        GaugeReading Gpu(GpuReading? g) => ResourceGauges.Gpu(g?.Share, g?.WholeWsl ?? false);
        gauges[0].Update(ResourceGauges.Cpu(raw?.CpuShare ?? Tab.ResourceCpuShare, Cores), busiest, measuredAt, Range(s => ResourceGauges.Cpu(s.CpuShare, Cores)));
        gauges[1].Update(ResourceGauges.Memory(raw?.MemoryBytes ?? Tab.ResourceMemoryBytes, MemoryScaleInfo), "", measuredAt, Range(s => ResourceGauges.Memory(s.MemoryBytes, MemoryScaleInfo)));
        gauges[2].Update(Gpu(gpu), "", measuredAt, Range(s => Gpu(s.Gpu)));
        var boosts = Tab.ResourceHistory?.Boosts(measuredAt, ResourceHistory.Retention) ?? [];
        foreach (var gauge in gauges) gauge.BoostPeriods = boosts;
    }

    private void RefreshGaugeBoosts(DateTime now)
    {
        if (_gauges is not { } gauges) return;
        var boosts = Tab.ResourceHistory?.Boosts(now, ResourceHistory.Retention) ?? [];
        foreach (var gauge in gauges) gauge.BoostPeriods = boosts;
    }

    /// <summary>
    /// For --screenshot --fake-usage-view: an invented history of the last 60 readings around the current one (a slow wave; the
    /// GPU unknown for the first ten), so the lines show; the current reading ends it.
    /// </summary>
    internal void ShowSampleHistory()
    {
        var gauges = (ResourceGauge[])Gauges;
        // Synthetic hardware: a 32 GB WSL cap, never the real host.
        MemoryScaleInfo = new(32L << 30, ResourceGauges.MemorySource.WslCap);
        var now = gauges.Select(g => g.Fraction).ToArray();
        var cores = Math.Max(1, Cores);
        // One reading every 2 s, the poll's pace (#479: the hover label shows each reading's time).
        var end = DateTime.UtcNow;
        for (var i = 0; i < 59; i++)
        {
            var wave = 0.55 + 0.45 * Math.Sin(i / 6.0 + 1);
            var at = end.AddSeconds(-2 * (59 - i));
            gauges[0].Update(ResourceGauges.Cpu(now[0] is { } c ? c * cores * wave * 1.4 : null, cores), "", at);
            gauges[1].Update(ResourceGauges.Memory(now[1] is { } m ? (long)(m * MemoryScaleInfo!.Bytes * (0.6 + 0.4 * i / 59.0)) : null, MemoryScaleInfo), "", at);
            gauges[2].Update(ResourceGauges.Gpu(now[2] is { } g && i >= 10 ? g * wave : null, false), "", at);
        }
        TakeReading(gauges, Tab.ResourceHistory?.Latest?.At ?? end);
    }
}
