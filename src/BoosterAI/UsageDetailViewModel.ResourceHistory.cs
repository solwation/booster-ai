namespace BoosterAI;

public sealed partial class UsageDetailViewModel
{
    private UsageSpanChoice? _resourceSpan;
    private IReadOnlyList<ResourceHistogramData> _resourceCharts = [];

    public bool ShowResourceHistory { get; }
    public IReadOnlyList<UsageSpanChoice> ResourceSpans { get; } = new[] { 1, 5, 30 }.Select(minutes =>
        new UsageSpanChoice(TimeSpan.FromMinutes(minutes), Loc.Format("resource.history.span.short", minutes),
            Loc.FormatCount("resource.history.span", minutes))).ToArray();

    public UsageSpanChoice SelectedResourceSpan
    {
        get => _resourceSpan ?? ResourceSpans[1];
        set
        {
            if (value is null || !Set(ref _resourceSpan, value)) return;
            RefreshResourceHistory(DateTime.UtcNow);
            Raise(nameof(ResourceInterval));
        }
    }

    public IReadOnlyList<ResourceHistogramData> ResourceCharts
    {
        get => _resourceCharts;
        private set => Set(ref _resourceCharts, value);
    }

    public string ResourceInterval => Loc.Format("resource.history.interval",
        SelectedResourceSpan.Span!.Value.TotalSeconds / ResourceHistory.BucketCount);

    private void RefreshResourceHistory(DateTime now) =>
        ResourceCharts = ResourceHistory.Build(Tab.ResourceHistory, now, SelectedResourceSpan.Span!.Value, OperatingSystem.IsWindows());
}
