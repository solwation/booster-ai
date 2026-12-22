using Xunit;

namespace BoosterAI.Tests;

/// <summary>#725: the statistics pane's quota usage over time: selection, aggregation, shared labels, filters and the empty state.</summary>
[Collection(ConfigFileCollection.Name)]
public class QuotaTrendTests : IDisposable
{
    private readonly string _language = Loc.Language;

    public QuotaTrendTests() => Loc.Use("sv");

    public void Dispose() => Loc.Use(_language);

    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = T0.AddHours(3);

    private static QuotaTrendTab Tab(string id, string agent = "claude", string key = "", string account = "", string model = "") =>
        new(id, id, agent, key, account, model);

    /// <summary>Readings at the given minutes after T0 with the 5 h and week levels; the windows reset far in the future unless given.</summary>
    private static UsageSeries Series(params (int Minutes, double Session, double Week)[] readings) => new()
    {
        Samples = readings.Select(r => new UsageSample(T0.AddMinutes(r.Minutes).ToUnixTimeSeconds(), r.Session, T0.AddDays(1).ToUnixTimeSeconds(),
            r.Week, T0.AddDays(5).ToUnixTimeSeconds())).ToList(),
    };

    private static Func<string, string, UsageSeries?> History(Dictionary<string, UsageSeries> series) =>
        (agent, key) => series.GetValueOrDefault(agent + "|" + key);

    private static Func<string, string, UsageKind, QuotaCapacity?> Capacity(Dictionary<string, double?> sizes) =>
        (agent, key, _) => sizes.GetValueOrDefault(agent + "|" + key) is { } size ? new QuotaCapacity(size, "u") : null;

    private static readonly Func<string, string, UsageKind, QuotaCapacity?> Unknown = (_, _, _) => null;

    private static QuotaTrendData Build(IReadOnlyList<QuotaTrendTab> tabs, Dictionary<string, UsageSeries> series,
        Func<string, string, UsageKind, QuotaCapacity?>? capacity = null, QuotaTrendFilter? filter = null) =>
        QuotaTrend.Build(tabs, filter ?? QuotaTrendFilter.All, History(series), capacity ?? Unknown, Now);

    private static IReadOnlyList<UsageLine> Lines(QuotaTrendData data, UsageKind kind) => data.Chart!.Lines.Where(l => l.Kind == kind).ToList();

    private static double? At(UsageLine line, int minutes) => UsageChartModel.ValueAt(line.Points, T0.AddMinutes(minutes));

    [Fact]
    public void TwoTabsSharingAQuotaAt40PercentShow40PercentOnce()
    {
        var data = Build([Tab("Atlas"), Tab("Boreal")], new() { ["claude|"] = Series((0, 30, 10), (60, 40, 12)) });

        var line = Assert.Single(Lines(data, UsageKind.Session));
        Assert.Equal("5 h", line.Label);
        Assert.Equal(40, At(line, 90));
        Assert.Single(Lines(data, UsageKind.Week));
        Assert.Empty(data.Notes);
    }

    [Fact]
    public void AnEqualIndependentQuotaAt60PercentMakesTheTotal50PercentNeverAddedPercentages()
    {
        var series = new Dictionary<string, UsageSeries> { ["claude|"] = Series((0, 40, 10), (60, 40, 10)), ["claude|work"] = Series((0, 60, 30), (60, 60, 30)) };
        var data = Build([Tab("Atlas"), Tab("Boreal"), Tab("Cirrus", key: "work", account: "Work")], series, Capacity(new() { ["claude|"] = 100, ["claude|work"] = 100 }));

        var total = Assert.Single(Lines(data, UsageKind.Session));
        Assert.Equal("5 h · totalt", total.Label);
        Assert.Equal(50, At(total, 30));
        // The week is its own period: its own total, never mixed with the 5 h window.
        var week = Assert.Single(Lines(data, UsageKind.Week));
        Assert.Equal(20, At(week, 30));
    }

    [Fact]
    public void DifferentCapacitiesWeighTheTotalByTheirSize()
    {
        var series = new Dictionary<string, UsageSeries> { ["claude|"] = Series((0, 40, 0), (60, 40, 0)), ["codex|"] = Series((0, 60, 0), (60, 60, 0)) };
        var data = Build([Tab("Atlas"), Tab("Boreal", agent: "codex")], series, Capacity(new() { ["claude|"] = 1, ["codex|"] = 3 }));

        Assert.Equal(55, At(Assert.Single(Lines(data, UsageKind.Session)), 30)); // (40 × 1 + 60 × 3) / 4
    }

    [Fact]
    public void AMissingCapacityShowsEachAccountLabelledAndExplainsWhy()
    {
        var series = new Dictionary<string, UsageSeries> { ["claude|"] = Series((0, 40, 0), (60, 40, 0)), ["claude|work"] = Series((0, 60, 0), (60, 60, 0)) };
        var data = Build([Tab("Atlas", account: "Privat"), Tab("Boreal", key: "work", account: "Work")], series, Capacity(new() { ["claude|"] = 100 }));

        var lines = Lines(data, UsageKind.Session);
        Assert.Equal(["5 h · claude Privat", "5 h · claude Work"], lines.Select(l => l.Label));
        Assert.Equal([40d, 60d], lines.Select(l => At(l, 30)!.Value));
        Assert.All(lines, l => Assert.Equal("5 h", l.Window));
        Assert.NotEqual(lines[0].Dash, lines[1].Dash);
        Assert.Contains(data.Notes, n => n.StartsWith("5 h, Vecka: ingen gemensam procentsats", StringComparison.Ordinal));
    }

    [Fact]
    public void TotalsNeedTheSameUnitAndTheSameWindowLength()
    {
        var series = new Dictionary<string, UsageSeries> { ["claude|"] = Series((0, 40, 0), (60, 40, 0)), ["codex|"] = Series((0, 60, 0), (60, 60, 0)) };
        QuotaCapacity? Mixed(string agent, string key, UsageKind kind) => new(1, agent == "claude" ? "USD" : "credits");
        var data = Build([Tab("Atlas"), Tab("Boreal", agent: "codex")], series, Mixed);
        Assert.Equal(2, Lines(data, UsageKind.Session).Count);

        var lengths = QuotaTrend.Build([Tab("Atlas"), Tab("Boreal", agent: "codex")], QuotaTrendFilter.All, History(series), (_, _, _) => new QuotaCapacity(1, "u"), Now,
            sessionLabel: (agent, _) => agent == "claude" ? "5 h" : "3 h");
        Assert.Equal(["5 h · claude", "3 h · codex"], Lines(lengths, UsageKind.Session).Select(l => l.Label));
    }

    [Fact]
    public void AModelOrTabFilterLabelsAccountQuotasSharedAndShowsTheModelsOwnQuota()
    {
        var fable = new UsageSeries
        {
            Samples = [new(T0.ToUnixTimeSeconds(), 20, null, 5, null, 70), new(T0.AddHours(1).ToUnixTimeSeconds(), 25, null, 6, null, 75)],
        };
        var tabs = new[] { Tab("Atlas", model: "claude-opus-5-5"), Tab("Delta", model: "claude-fable-5-1") };
        var series = new Dictionary<string, UsageSeries> { ["claude|"] = fable };

        var all = Build(tabs, series);
        Assert.Equal(["5 h", "Vecka", "Fable"], all.Chart!.Lines.Select(l => l.Label));

        var opus = Build(tabs, series, filter: new(Model: "claude|claude-opus-5-5"));
        Assert.Equal(["5 h · delad kontokvot", "Vecka · delad kontokvot"], opus.Chart!.Lines.Select(l => l.Label));
        Assert.Contains(Loc.Get("pane.quota.note.shared"), opus.Notes);

        var delta = Build(tabs, series, filter: new(Tab: "Delta"));
        Assert.Equal(["5 h · delad kontokvot", "Vecka · delad kontokvot", "Fable"], delta.Chart!.Lines.Select(l => l.Label));
        Assert.Equal(75, At(Lines(delta, UsageKind.Fable)[0], 90));
    }

    [Fact]
    public void CombinedFiltersNarrowTheSelectionOrShowTheEmptyState()
    {
        var series = new Dictionary<string, UsageSeries> { ["claude|"] = Series((0, 40, 10), (60, 40, 10)), ["codex|"] = Series((0, 60, 30), (60, 60, 30)) };
        var tabs = new[] { Tab("Atlas"), Tab("Boreal", agent: "codex", model: "gpt-5.5") };

        var codex = Build(tabs, series, filter: new(Agent: "codex", Model: "codex|gpt-5.5"));
        Assert.Equal(60, At(Assert.Single(Lines(codex, UsageKind.Session)), 30));

        var none = Build(tabs, series, filter: new(Agent: "codex", Tab: "Atlas"));
        Assert.Null(none.Chart);
        Assert.Equal("Inga flikar matchar urvalet.", none.Empty);
    }

    [Fact]
    public void AQuotaResetDropsTheTotalAtItsMomentWithoutNegativeUse()
    {
        UsagePoint P(int minutes, double used) => new(T0.AddMinutes(minutes), used);
        var total = QuotaTrend.Combine([([P(0, 40), P(60, 80), P(60, 0), P(120, 10)], 1), ([P(0, 60), P(120, 60)], 1)]);

        Assert.Equal([P(0, 50), P(60, 70), P(60, 30), P(120, 35)], total);
    }

    [Fact]
    public void AResetInTheHistoryIsDrawnAsADropInTheChart()
    {
        var series = new UsageSeries
        {
            Samples =
            [
                new(T0.ToUnixTimeSeconds(), 80, T0.AddMinutes(30).ToUnixTimeSeconds()),
                new(T0.AddMinutes(60).ToUnixTimeSeconds(), 10, T0.AddHours(5).ToUnixTimeSeconds()),
            ],
        };
        var line = Assert.Single(Build([Tab("Atlas")], new() { ["claude|"] = series }).Chart!.Lines);

        Assert.Equal(80, At(line, 29));
        Assert.Equal(0, At(line, 30));
        Assert.Equal(10, At(line, 60));
    }

    [Fact]
    public void MissingReadingsStartTheTotalWhenEveryQuotaHasOneAndNameAccountsWithoutHistory()
    {
        var series = new Dictionary<string, UsageSeries> { ["claude|"] = Series((0, 40, 0), (120, 40, 0)), ["claude|work"] = Series((60, 60, 0), (120, 60, 0)) };
        var tabs = new[] { Tab("Atlas"), Tab("Boreal", key: "work", account: "Work"), Tab("Cirrus", agent: "codex") };
        var data = Build(tabs, series, Capacity(new() { ["claude|"] = 1, ["claude|work"] = 1 }));

        var total = Assert.Single(Lines(data, UsageKind.Session));
        Assert.Null(At(total, 30));
        Assert.Equal(50, At(total, 90));
        Assert.Contains("Ingen kvothistorik ännu för codex.", data.Notes);
    }

    [Fact]
    public void AnEmptySelectionSaysWhy()
    {
        Assert.Equal("Inga flikar med kvoter att visa.", Build([], []).Empty);
        var single = Build([Tab("Atlas")], new() { ["claude|"] = Series((0, 40, 0)) });
        Assert.Null(single.Chart);
        Assert.Equal(Loc.Get("pane.quota.empty.history"), single.Empty);
    }

    [Fact]
    public void ThePaneOpensOnTheTotalKeepsFiltersThroughNewReadingsAndResetsToTheSameTotal()
    {
        var tabs = new List<QuotaTrendTab> { Tab("Atlas"), Tab("Boreal", key: "work", account: "Work"), Tab("Cirrus", agent: "codex", model: "gpt-5.5") };
        var series = new Dictionary<string, UsageSeries>
        {
            ["claude|"] = Series((0, 40, 10), (60, 40, 10)), ["claude|work"] = Series((0, 60, 30), (60, 60, 30)), ["codex|"] = Series((0, 20, 5), (60, 20, 5)),
        };
        var trend = new PaneQuotaTrend(() => tabs, History(series), Capacity(new() { ["claude|"] = 1, ["claude|work"] = 1, ["codex|"] = 2 }), () => Now);

        Assert.True(trend.Filter.IsAll);
        Assert.False(trend.CanReset);
        var start = trend.Chart!;
        Assert.Equal(35, At(Assert.Single(start.Lines, l => l.Kind == UsageKind.Session), 30)); // (40 + 60 + 20 × 2) / 4
        Assert.Equal(["Alla agenter", "claude", "codex"], trend.Agents.Select(a => a.Label));
        Assert.Equal(["Alla modeller", "claude · standardmodell", "codex · gpt-5.5"], trend.Models.Select(a => a.Label));
        Assert.Equal(["Alla flikar", "Atlas", "Boreal", "Cirrus"], trend.Tabs.Select(a => a.Label));

        trend.SelectedAgent = trend.Agents[1];
        trend.SelectedTab = trend.Tabs[2];
        Assert.True(trend.CanReset);
        Assert.Equal(60, At(Assert.Single(trend.Chart!.Lines, l => l.Kind == UsageKind.Session), 30));

        series["claude|work"].Samples.Add(new(T0.AddMinutes(90).ToUnixTimeSeconds(), 70, T0.AddDays(1).ToUnixTimeSeconds(), 31, T0.AddDays(5).ToUnixTimeSeconds()));
        trend.Refresh();
        Assert.Equal("Boreal", trend.SelectedTab.Label);
        Assert.Equal(70, At(Assert.Single(trend.Chart!.Lines, l => l.Kind == UsageKind.Session), 100));

        series["claude|work"].Samples.RemoveAt(2);
        trend.Reset();
        Assert.True(trend.Filter.IsAll);
        Assert.Equal(start.Lines.Select(l => (l.Label, l.Points.Count)), trend.Chart!.Lines.Select(l => (l.Label, l.Points.Count)));
        Assert.Equal(35, At(Assert.Single(trend.Chart!.Lines, l => l.Kind == UsageKind.Session), 30));
    }

    [Fact]
    public void ARemovedTabsFilterFallsBackToAllAndThePeriodIsFixedWhenChosen()
    {
        var tabs = new List<QuotaTrendTab> { Tab("Atlas"), Tab("Boreal") };
        var trend = new PaneQuotaTrend(() => tabs, History(new() { ["claude|"] = Series((0, 40, 10), (60, 40, 10)) }), Unknown, () => Now);
        trend.SelectedTab = trend.Tabs[2];
        tabs.RemoveAt(1);
        trend.Refresh();
        Assert.True(trend.Filter.IsAll);

        trend.SelectedSpan = trend.Spans.First(s => s.Span == TimeSpan.FromDays(1));
        Assert.Equal(Now - TimeSpan.FromDays(1), trend.Chart!.From);
        Assert.Equal("Senaste dygnet", trend.SpanText);
    }
}
