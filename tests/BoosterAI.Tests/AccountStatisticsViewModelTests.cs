using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #563: the account statistics page's period Today (from local midnight, the rule of <see cref="TodayUsage"/>) and its "Förbrukat i dag"
/// card, counted in a time zone passed in so midnight does not depend on the machine running the tests.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AccountStatisticsViewModelTests : IDisposable
{
    // UTC+1 without daylight saving: local midnight of 10 Dec 2026 is 23:00 UTC on the 9th.
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test+1", TimeSpan.FromHours(1), "Test+1", "Test+1");
    private static readonly DateTimeOffset Midnight = new(2026, 12, 10, 0, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset Now = Midnight.AddHours(11.5);
    private readonly string _root = Directory.CreateTempSubdirectory("booster-account-stats-").FullName;
    private readonly string _language = Loc.Language;

    public AccountStatisticsViewModelTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static AccountStatisticsViewModel Page(MainViewModel vm)
    {
        var model = new AccountStatisticsViewModel(vm, new ModelGaugeBox("codex", "", "", []), "Standard", [new("Atlas", "/atlas")], null) { Zone = Zone };
        model.RefreshToday();
        return model;
    }

    [Fact]
    public void TodayIsThePeriodFromLocalMidnightForTheChartAndBothBreakdowns()
    {
        Loc.Use("en");
        using var vm = new MainViewModel(new AppConfig()) { LimitsClock = () => Now };
        var model = Page(vm);
        model.SetReport(new(TokenReportState.Available,
        [
            new(Midnight.AddMinutes(-10), "orion", 0, 500, 100), // 23:50 yesterday: in 24 hours, not today
            new(Midnight.AddMinutes(10), "orion", 0, 100, 20),   // 00:10 today
            new(Midnight.AddHours(11), "lyra", null, 200, 80),   // 11:00 today
        ]), Now);

        Assert.Equal("Today", model.Periods[0].Label);
        Assert.True(model.Periods[0].IsToday);
        Assert.Equal(7, model.SelectedPeriod.Days);
        model.SelectedPeriod = model.Periods[0];

        // One bar per hour from 00:00 to the current hour (11:00–12:00), the first starting at local midnight.
        Assert.Equal(12, model.Bars.Count);
        Assert.Equal(Midnight, model.Bars[0].Start);
        Assert.Equal("00:00", model.Bars[0].Label);
        Assert.Equal(400, model.Bars.Sum(b => b.Tokens));
        Assert.Equal(120, model.Bars[0].Tokens);
        Assert.Equal(280, model.Bars[11].Tokens);
        // The breakdowns count the same readings, and their shares are shares of the period.
        Assert.Equal(400, model.ModelBreakdown.Sum(b => b.Tokens));
        Assert.Equal(400, model.TabBreakdown.Sum(b => b.Tokens));
        Assert.Equal(70, model.ModelBreakdown.Single(b => b.Label == "lyra").Share, 6);
        Assert.Equal(30, model.ModelBreakdown.Single(b => b.Label == "orion").Share, 6);
        Assert.Equal(100, model.TabBreakdown.Sum(b => b.Share), 6);
        Assert.Equal(TimeSpan.FromHours(11.5), Now - TodayUsage.Midnight(Now, Zone));

        model.SelectedPeriod = model.Periods.Single(p => p.Days == 1);
        Assert.Equal(1000, model.Bars.Sum(b => b.Tokens));
        Assert.Equal(720, model.ModelBreakdown.Single(b => b.Label == "orion").Tokens);
    }

    [Fact]
    public void TodaysCardCountsThePercentagePointsSinceMidnightFromTheJournalAndTheAccountsTokens()
    {
        Loc.Use("en");
        using var vm = new MainViewModel(new AppConfig()) { LimitsClock = () => Now };
        long At(double hours) => Midnight.AddHours(hours).ToUnixTimeSeconds();
        vm.UsageHistory.Set("codex", "", new UsageSeries
        {
            Samples =
            [
                new(At(-0.5), S: 20, W: 30), // the level at midnight
                new(At(2), S: 35, W: 31),    // +15, +1
                new(At(6), S: 5, W: 31),     // a reset of the 5 h window: its new 5 counts, the drop does not
                new(At(10), S: 15, W: 33),   // +10, +2
            ],
        });
        var model = Page(vm);
        model.SetReport(new(TokenReportState.Available,
            [new(Midnight.AddHours(-2), "orion", 0, 900, 100), new(Midnight.AddHours(3), "orion", 0, 300, 50), new(Midnight.AddHours(9), "lyra", null, 100, 30)]), Now);
        // The card counts the whole account: a model filter changes the chart, not today's bars.
        model.SelectedModel = model.Models.Single(m => m.Value == "lyra");

        Assert.True(model.ShowToday);
        Assert.False(model.HasTodayEmpty);
        Assert.Contains("00:00", model.TodaySince);
        var rows = model.TodayRows;
        Assert.Equal(["5 h", "Week", "Tokens"], rows.Select(r => r.Label).ToArray());
        Assert.Equal(30, rows[0].Value);
        Assert.Equal(3, rows[1].Value);
        Assert.All(rows.Take(2), r => Assert.False(r.HasNote));
        Assert.Equal(480, rows[2].Value);
        Assert.Equal(1000, rows[2].Maximum);
        Assert.Contains("400 in, 80 out", rows[2].Note);
    }

    [Fact]
    public void WithoutReadingsTodayTheCardExplainsInsteadOfShowingEmptyBars()
    {
        Loc.Use("en");
        using var vm = new MainViewModel(new AppConfig()) { LimitsClock = () => Now };
        // Only yesterday's readings: nothing is known about today.
        vm.UsageHistory.Set("codex", "", new UsageSeries
        {
            Samples = [new(Midnight.AddHours(-5).ToUnixTimeSeconds(), S: 10, W: 20), new(Midnight.AddHours(-1).ToUnixTimeSeconds(), S: 25, W: 22)],
        });
        var model = Page(vm);
        Assert.True(model.ShowToday);
        Assert.True(model.HasTodayEmpty);
        Assert.False(model.HasTodayRows);
        Assert.Contains("No quota readings from today", model.TodayEmpty);
    }
}
