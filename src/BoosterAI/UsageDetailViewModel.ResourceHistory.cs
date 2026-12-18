namespace BoosterAI;

public sealed record ResourceSeriesChoice(string? Key, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class UsageDetailViewModel
{
    private UsageSpanChoice _resourceSpan;
    private ResourceSeriesChoice? _resourceSeries;
    private IReadOnlyList<ResourceHistogramData> _resourceCharts = [];

    public bool ShowResourceHistory { get; }
    public IReadOnlyList<UsageSpanChoice> ResourceSpans { get; } = ChartSpans.ResourceMinutes.Select(minutes =>
        new UsageSpanChoice(TimeSpan.FromMinutes(minutes), ChartSpans.ResourceLabel(minutes), ChartSpans.ResourceName(minutes))).ToArray();
    public IReadOnlyList<ResourceSeriesChoice> ResourceSeriesChoices { get; } =
    [
        new(null, Loc.Get("resource.history.series.all")),
        new("cpu", Loc.Get("usage.detail.performance.cpu")),
        new("memory", Loc.Get("usage.detail.performance.memory")),
        new("gpu", Loc.Get("usage.detail.performance.gpu")),
    ];

    public ResourceSeriesChoice SelectedResourceSeries
    {
        get => _resourceSeries ?? ResourceSeriesChoices[0];
        set
        {
            if (value is not null && Set(ref _resourceSeries, value)) RefreshResourceHistory(DateTime.UtcNow);
        }
    }

    public UsageSpanChoice SelectedResourceSpan
    {
        get => _resourceSpan;
        set
        {
            if (value is null || !Set(ref _resourceSpan, value)) return;
            RefreshResourceHistory(DateTime.UtcNow);
            Raise(nameof(ResourceInterval));
            if (!_sample) _owner.RememberResourceHistoryMinutes((int)value.Span!.Value.TotalMinutes);
        }
    }

    public IReadOnlyList<ResourceHistogramData> ResourceCharts
    {
        get => _resourceCharts;
        private set => Set(ref _resourceCharts, value);
    }

    /// <summary>How long each bar is: in seconds below a minute, else in whole minutes (#659: 3 h has 6-minute bars).</summary>
    public string ResourceInterval
    {
        get
        {
            var seconds = SelectedResourceSpan.Span!.Value.TotalSeconds / ResourceHistory.BucketCount;
            return seconds < 60 ? Loc.Format("resource.history.interval", seconds)
                : Loc.FormatCount("resource.history.interval.minutes", (int)Math.Round(seconds / 60));
        }
    }

    private void RefreshResourceHistory(DateTime now)
    {
        RefreshGaugeBoosts(now);
        var charts = ResourceHistory.Build(Tab.ResourceHistory, now, SelectedResourceSpan.Span!.Value, OperatingSystem.IsWindows());
        var key = SelectedResourceSeries.Key;
        ResourceCharts = key is null ? charts : charts.Where(chart => chart.Key == key || key == "gpu" && chart.Key == "wsl").ToArray();
    }
}
