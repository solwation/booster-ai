using Xunit;

namespace BoosterAI.Tests;

/// <summary>#349: the persistent usage history per agent and account, the chart's range, resets and the burn rate.</summary>
[Collection(ConfigFileCollection.Name)]
public class UsageHistoryTests : IDisposable
{
    private readonly string _language = Loc.Language;
    private readonly List<string> _files = [];

    public UsageHistoryTests() => Loc.Use("sv");

    public void Dispose()
    {
        Loc.Use(_language);
        foreach (var f in _files) { try { File.Delete(f); File.Delete(f + ".tmp"); } catch (IOException) { } }
    }

    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);

    private string TempFile()
    {
        var file = Path.Combine(Path.GetTempPath(), "boosterai-usage-" + Guid.NewGuid().ToString("N") + ".json");
        _files.Add(file);
        return file;
    }

    private static AccountLimits Reading(double session, double week, DateTimeOffset at, DateTimeOffset? sessionReset = null) =>
        new(new LimitWindow(session, sessionReset ?? T0.AddHours(5), 300), new LimitWindow(week, T0.AddDays(5), 10080), null, at);

    private static long U(DateTimeOffset t) => t.ToUnixTimeSeconds();

    [Fact]
    public void ReadingsAndStartsSurviveARestartPerAgentAndAccount()
    {
        var file = TempFile();
        using var history = new UsageHistory(file);
        Assert.True(history.Record("claude", "", Reading(10, 40, T0), T0));
        Assert.True(history.Record("claude", "", Reading(20, 42, T0.AddMinutes(10)), T0.AddMinutes(10)));
        Assert.True(history.Record("codex", "~/.codex-work", new AccountLimits(null, new LimitWindow(5, null), new LimitCredits(true, false, "1250"), T0), T0));
        history.MarkStart("claude", "", T0.AddMinutes(1));
        history.Flush();

        var reloaded = new UsageHistory(file);
        var claude = reloaded.Series("claude", "")!;
        Assert.Equal([10.0, 20.0], claude.Samples.Select(s => s.S!.Value));
        Assert.Equal([40.0, 42.0], claude.Samples.Select(s => s.W!.Value));
        Assert.Equal(U(T0.AddHours(5)), claude.Samples[0].Sr);
        Assert.Equal([U(T0.AddMinutes(1))], claude.Starts);
        var codex = reloaded.Series("codex", "~/.codex-work")!;
        Assert.Null(codex.Samples[0].S);
        Assert.Equal(1250, codex.Samples[0].C);
        Assert.Null(reloaded.Series("codex", "")); // accounts are kept apart
        Assert.DoesNotContain("\"sr\": null", File.ReadAllText(file)); // missing values are left out, not written as null
    }

    // #478: the credit rows' levels in the history, backward compatible with files written before them.
    [Fact]
    public void AnOldFileWithoutTheCreditFieldsReadsAndWritesBackAsBefore()
    {
        var file = TempFile();
        const string oldSamples = """[{"t":1795683600,"s":10,"sr":1795701600,"w":40,"wr":1796115600,"f":12.5,"fr":1796115600,"p":3,"pr":1797411600},{"t":1795684200,"w":41,"wr":1796115600,"c":1250}]""";
        File.WriteAllText(file, """{"v":1,"series":{"claude|":{"samples":""" + oldSamples + ""","starts":[1795683660]}}}""");

        using var history = new UsageHistory(file);
        var samples = history.Series("claude", "")!.Samples;
        Assert.Equal(new UsageSample(1795683600, 10, 1795701600, 40, 1796115600, 12.5, 1796115600, 3, 1797411600), samples[0]);
        Assert.Equal(new UsageSample(1795684200, W: 41, Wr: 1796115600, C: 1250), samples[1]);
        Assert.All(samples, s => Assert.Equal((null, null), (s.E, s.M)));
        Assert.Equal((null, null), samples[0].Of(UsageKind.Credits));
        Assert.Equal((null, null), samples[0].Of(UsageKind.Monthly));

        history.MarkStart("claude", "", T0.AddMinutes(30)); // any change writes the file again
        history.Flush();
        using var written = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        var json = written.RootElement.GetProperty("series").GetProperty("claude|").GetProperty("samples");
        using var expected = System.Text.Json.JsonDocument.Parse(oldSamples);
        Assert.Equal(expected.RootElement.GetArrayLength(), json.GetArrayLength());
        foreach (var (was, now) in expected.RootElement.EnumerateArray().Zip(json.EnumerateArray()))
            Assert.Equal(was.EnumerateObject().Select(p => (p.Name, p.Value.GetRawText())), now.EnumerateObject().Select(p => (p.Name, p.Value.GetRawText())));
    }

    // #481: the computed report time "At" is not written; files written before, which carry it, read and write back without it.
    [Fact]
    public void TheComputedReportTimeIsNotWrittenAndOldFilesWithItReadAsBefore()
    {
        var file = TempFile();
        using var history = new UsageHistory(file);
        Assert.True(history.Record("claude", "", Reading(10, 40, T0) with { Credits = new LimitCredits(true, false, null) { Used = 5m, Limit = 50m } }, T0));
        Assert.True(history.Record("codex", "", new AccountLimits(null, new LimitWindow(5, T0.AddDays(5)), new LimitCredits(true, false, "1250"), T0), T0,
            new MonthlyCredits(5000m, 1200m, 24, T0.AddDays(20))));
        history.Flush();
        var fresh = File.ReadAllText(file);
        Assert.DoesNotContain("\"At\"", fresh);
        static List<UsageSample>[] Samples(UsageHistory h) => [h.Series("claude", "")!.Samples, h.Series("codex", "")!.Samples];
        var saved = Samples(new UsageHistory(file));

        // The same file with "At" beside each sample's fields, as written before #481.
        var withAt = System.Text.Json.Nodes.JsonNode.Parse(fresh)!;
        foreach (var series in withAt["series"]!.AsObject())
            foreach (var sample in series.Value!["samples"]!.AsArray())
                sample!["At"] = DateTimeOffset.FromUnixTimeSeconds((long)sample["t"]!).ToString("O");
        File.WriteAllText(file, withAt.ToJsonString());
        Assert.Contains("\"At\"", File.ReadAllText(file));

        using var old = new UsageHistory(file);
        var loaded = Samples(old);
        for (var i = 0; i < saved.Length; i++) Assert.Equal(saved[i], loaded[i]);
        Assert.Equal(T0, loaded[0][0].At);

        old.MarkStart("claude", "", T0.AddMinutes(30)); // any change writes the file again, now without "At"
        old.Flush();
        Assert.DoesNotContain("\"At\"", File.ReadAllText(file));
        var again = Samples(new UsageHistory(file));
        for (var i = 0; i < saved.Length; i++) Assert.Equal(saved[i], again[i]);
    }

    [Fact]
    public void TheCreditRowsLevelsAreRecordedAndSurviveARestart()
    {
        var file = TempFile();
        using var history = new UsageHistory(file);
        var claudeCredits = new LimitCredits(true, false, null) { Used = 12.4m, Limit = 50m, Currency = "USD" };
        Assert.True(history.Record("claude", "", Reading(10, 40, T0) with { Credits = claudeCredits }, T0));
        var monthly = new MonthlyCredits(5000m, 1200m, 24, T0.AddDays(20));
        Assert.True(history.Record("codex", "", new AccountLimits(null, new LimitWindow(5, T0.AddDays(5)), new LimitCredits(true, false, "1250"), T0), T0, monthly));
        // A changed credits level alone is a new level, recorded like a window's.
        Assert.True(history.Record("claude", "", Reading(10, 40, T0.AddMinutes(2)) with { Credits = claudeCredits with { Used = 20m } }, T0.AddMinutes(2)));

        history.Flush();
        var reloaded = new UsageHistory(file);
        var claude = reloaded.Series("claude", "")!.Samples;
        Assert.Equal([24.8, 40.0], claude.Select(s => s.E!.Value));
        Assert.Equal((24.8, (long?)null), claude[0].Of(UsageKind.Credits));
        Assert.Null(claude[0].M);
        var codex = Assert.Single(reloaded.Series("codex", "")!.Samples);
        Assert.Equal((24.0, (long?)U(T0.AddDays(20))), codex.Of(UsageKind.Monthly));
        Assert.Null(codex.E); // Codex's balance is not a used share
        Assert.Equal(1250, codex.C);
        // Only credits known is still a reading worth keeping; a cap of 0 or a missing amount is no share.
        Assert.NotNull(UsageSample.From(new AccountLimits(null, null, claudeCredits, T0)));
        Assert.Null(UsageSample.From(new AccountLimits(null, null, claudeCredits with { Limit = 0m }, T0)));
        Assert.Null(UsageSample.CreditsShare(claudeCredits with { Used = null }));
        Assert.DoesNotContain("\"mr\"", File.ReadAllText(file).Split("codex|")[0]); // claude's samples carry no monthly fields
    }

    [Fact]
    public void TheSameReportIsRecordedOnceAndAnUnchangedLevelOnlyNowAndThen()
    {
        var history = new UsageHistory();
        Assert.True(history.Record("claude", "", Reading(10, 40, T0), T0));
        Assert.False(history.Record("claude", "", Reading(10, 40, T0), T0.AddMinutes(1))); // same report time
        Assert.False(history.Record("claude", "", Reading(10, 40, T0.AddMinutes(5)), T0.AddMinutes(5))); // unchanged, too soon
        Assert.True(history.Record("claude", "", Reading(10, 40, T0.AddMinutes(16)), T0.AddMinutes(16)));
        Assert.False(history.Record("claude", "", AccountLimits.Unknown, T0.AddMinutes(20))); // nothing read
        Assert.Equal(2, history.Series("claude", "")!.Samples.Count);
    }

    [Fact]
    public void ClosePairsOfReadingsKeepAtMostAboutOnePerMinute()
    {
        var history = new UsageHistory();
        for (var i = 0; i < 12; i++) history.Record("claude", "", Reading(i, 40, T0.AddSeconds(10 * i)), T0.AddSeconds(10 * i));
        var samples = history.Series("claude", "")!.Samples;
        // Readings every 10 s over 110 s: the first, one a minute later and the latest.
        Assert.Equal([0.0, 6.0, 11.0], samples.Select(s => s.S!.Value));
    }

    [Fact]
    public void OldReadingsArePrunedAndEachSeriesIsBounded()
    {
        var history = new UsageHistory();
        history.Record("claude", "", Reading(1, 1, T0), T0);
        history.MarkStart("claude", "", T0);
        var later = T0 + UsageHistory.Keep + TimeSpan.FromHours(1);
        history.Record("claude", "", Reading(2, 2, later), later);
        var series = history.Series("claude", "")!;
        Assert.Single(series.Samples);
        Assert.Empty(series.Starts);

        var bounded = new UsageHistory();
        for (var i = 0; i < UsageHistory.MaxSamples + 50; i++)
        {
            var t = T0.AddMinutes(2 * i);
            bounded.Record("codex", "", Reading(i % 100, 1, t), T0.AddMinutes(2 * i));
        }
        Assert.Equal(UsageHistory.MaxSamples, bounded.Series("codex", "")!.Samples.Count);
    }

    [Fact]
    public void TheLeastRecentlyActiveSeriesGoBeyondTheLimit()
    {
        var history = new UsageHistory();
        for (var i = 0; i <= UsageHistory.MaxSeries; i++) history.MarkStart("claude", "/a/" + i, T0.AddMinutes(i));
        Assert.Null(history.Series("claude", "/a/0"));
        Assert.NotNull(history.Series("claude", "/a/1"));
        Assert.NotNull(history.Series("claude", "/a/" + UsageHistory.MaxSeries));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"v\":1,\"series\":{\"claude|\":{\"samples\":[{\"t\":\"x\"}]}}}")]
    [InlineData("{\"v\":99,\"series\":{}}")]
    [InlineData("{\"v\":1,\"series\":{\"claude|\":null}}")]
    public void ACorruptFileIsAnEmptyHistory(string content)
    {
        var file = TempFile();
        File.WriteAllText(file, content);
        using var history = new UsageHistory(file);
        Assert.Null(history.Series("claude", ""));
        Assert.True(history.Record("claude", "", Reading(10, 40, T0), T0)); // and it is written afresh
        history.Flush();
        Assert.Single(new UsageHistory(file).Series("claude", "")!.Samples);
    }

    [Fact]
    public void AMissingFileIsAnEmptyHistory() => Assert.Null(new UsageHistory(TempFile()).Series("claude", ""));

    [Theory]
    [InlineData(10, 1)]
    [InlineData(60, 1)]
    [InlineData(61, 3)]
    [InlineData(5 * 60, 6)]
    [InlineData(11 * 60, 12)]
    [InlineData(20 * 60, 24)]
    [InlineData(2 * 24 * 60, 72)]
    [InlineData(5 * 24 * 60, 168)]
    [InlineData(13 * 24 * 60, 168)]
    public void TheRangeFitsTheAvailableHistory(int minutes, int hours) =>
        Assert.Equal(TimeSpan.FromHours(hours), UsageChartModel.ChooseSpan(TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void TheChartNeedsTwoReadingsAndTakesItsRangeFromTheData()
    {
        var series = new UsageSeries { Samples = [new(U(T0), 10, U(T0.AddHours(5)))] };
        Assert.Null(UsageChartModel.Build(series, T0.AddMinutes(5)));
        series.Samples.Add(new(U(T0.AddHours(2)), 30, U(T0.AddHours(5))));
        series.Starts.Add(U(T0.AddMinutes(-1)));
        series.Starts.Add(U(T0.AddHours(1)));
        var chart = UsageChartModel.Build(series, T0.AddHours(4))!;
        Assert.Equal(TimeSpan.FromHours(6), chart.Span);
        Assert.Equal(T0.AddHours(4), chart.To);
        Assert.Equal("Senaste 6 h", chart.SpanText);
        Assert.Equal([T0.AddMinutes(-1), T0.AddHours(1)], chart.Starts);
        var session = Assert.Single(chart.Lines); // the week was never read
        Assert.Equal(UsageKind.Session, session.Kind);
        // A fixed range (the full-screen view, #350) cuts the curve at its edges.
        var fixedRange = UsageChartModel.Build(series, T0.AddHours(4), from: T0.AddHours(1), to: T0.AddHours(3))!;
        Assert.Equal(new UsagePoint(T0.AddHours(1), 20), fixedRange.Lines[0].Points[0]);
        Assert.Equal(T0.AddHours(3), fixedRange.Lines[0].Points[^1].At);
        Assert.Equal([T0.AddHours(1)], fixedRange.Starts);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(48)]
    public void OneDipThatRecoversInTheSameWindowIsNotAResetOrNewUsage(double low)
    {
        var t = U(T0);
        var end = t + 3600;
        UsageSample[] samples = [new(t, 49, end), new(t + 60, low, end, W: 12),
            new(t + 90, W: 13), new(t + 180, 50, end)];
        var curve = UsageChartModel.Curve(samples, UsageKind.Session, T0.AddMinutes(3));
        Assert.Equal([49d, 50d], curve.Select(p => p.Used));
        Assert.Equal(49, UsageChartModel.ValueAt(curve, T0.AddMinutes(1)));
        Assert.Empty(UsageChartModel.ResetTimes(curve));
        Assert.Equal(1, Assert.Single(UsageChartModel.Consumption(samples, UsageKind.Session)).Used);
        Assert.Equal(12, UsageChartModel.Curve(samples, UsageKind.Week, T0.AddMinutes(3))[0].Used);
    }

    [Fact]
    public void KeepCorrectionsAndUnconfirmedZerosWithoutInventingAReset()
    {
        var t = U(T0);
        var end = t + 7200;
        UsageSample[] samples = [new(t, 49, end), new(t + 60, 48, end), new(t + 120, 0, end)];
        var curve = UsageChartModel.Curve(samples, UsageKind.Session, T0.AddMinutes(2));
        Assert.Equal([49d, 48d, 0d], curve.Select(p => p.Used));
        Assert.Empty(UsageChartModel.ResetTimes(curve));
        Assert.Contains(UsageChartModel.Curve([.. samples, new(t + 1800, 50, end)], UsageKind.Session,
            T0.AddMinutes(30)), point => point.Used == 0);
    }

    [Fact]
    public void AQuickRecoveryInANewWindowDoesNotHideTheReset()
    {
        var t = U(T0);
        UsageSample[] samples = [new(t, 12, t + 60), new(t + 60, 0, t + 18060), new(t + 180, 13, t + 18060)];
        var curve = UsageChartModel.Curve(samples, UsageKind.Session, T0.AddMinutes(3));
        Assert.Equal([T0.AddMinutes(1)], UsageChartModel.ResetTimes(curve));
        Assert.Equal(0, UsageChartModel.ValueAt(curve, T0.AddMinutes(2)));
    }

    [Fact]
    public void AResetIsADropToZeroAtItsResetTimeNotAFallInUse()
    {
        var reset = T0.AddHours(1);
        var samples = new List<UsageSample>
        {
            new(U(T0), 40, U(reset)),
            new(U(T0.AddMinutes(30)), 60, U(reset)),
            new(U(T0.AddHours(2)), 10, U(reset.AddHours(5))), // the window reset at 10:00 and has 10 % used since
        };
        var curve = UsageChartModel.Curve(samples, UsageKind.Session, T0.AddHours(3));
        Assert.Equal(
            [new(T0, 40), new(T0.AddMinutes(30), 60), new(reset, 60), new(reset, 0), new(T0.AddHours(2), 10), new(T0.AddHours(3), 10)],
            curve);
        // Consumption: +20, then 10 since the reset (never -50).
        Assert.Equal([20.0, 10.0], UsageChartModel.Consumption(samples, UsageKind.Session).Select(c => c.Used));
    }

    [Fact]
    public void AWindowWhoseResetTimePassedEndsAtZero()
    {
        var reset = T0.AddHours(1);
        var curve = UsageChartModel.Curve([new(U(T0), 40, U(reset)), new(U(T0.AddMinutes(20)), 45, U(reset))], UsageKind.Session, T0.AddHours(2));
        Assert.Equal([new(reset, 45), new(reset, 0), new(T0.AddHours(2), 0)], curve.Skip(2));
    }

    [Fact]
    public void AFallWithoutResetTimesCountsAsAReset()
    {
        var samples = new List<UsageSample> { new(U(T0), 50), new(U(T0.AddHours(1)), 70), new(U(T0.AddHours(2)), 5), new(U(T0.AddHours(3)), 5.3) };
        Assert.Equal([20.0, 5.0, 0.3], UsageChartModel.Consumption(samples, UsageKind.Session).Select(c => Math.Round(c.Used, 1)));
        // A tiny wobble (rounding) is not a reset.
        Assert.Null(UsageChartModel.ResetBetween(50, null, 0, 49.8, null, 60));
    }

    [Fact]
    public void TheBurnRateComparesTheLastHourWithTheAccountsNormal()
    {
        var now = T0.AddHours(10);
        var samples = new List<UsageSample>();
        // Three earlier active hours at 10 %/h (readings every 30 min, one 5 h window), then 25 % in the last hour.
        var reset = U(T0.AddHours(20));
        double level = 0;
        foreach (var hour in new[] { 1, 3, 5 })
            for (var half = 0; half < 3; half++)
            {
                if (half > 0) level += 5;
                samples.Add(new(U(T0.AddHours(hour).AddMinutes(25 * half)), level, reset));
            }
        samples.Add(new(U(now.AddMinutes(-55)), level, reset));
        samples.Add(new(U(now.AddMinutes(-25)), level + 10, reset));
        samples.Add(new(U(now.AddMinutes(-1)), level + 25, reset));
        var burn = UsageChartModel.Burn(samples, now)!;
        Assert.Equal(UsageKind.Session, burn.Kind);
        Assert.Equal(25, burn.Recent, 6);
        Assert.Equal(10, burn.Normal!.Value, 6);
        Assert.True(burn.Unusual);
        Assert.Equal("5 h: 25 %/h senaste timmen · normalt 10 %/h · 2,5× det normala", burn.Text("5 h"));

        // A calm hour is not unusual, and too little history has no normal.
        Assert.False(new UsageBurn(UsageKind.Session, 12, 10).Unusual);
        Assert.False(new UsageBurn(UsageKind.Session, 4, 1).Unusual); // a trifle, however many times the normal
        Assert.Null(UsageChartModel.Burn(samples.Take(3).ToList(), T0.AddHours(2))!.Normal);
        Assert.Equal("5 h: ingen förbrukning senaste timmen · normalt 10 %/h", new UsageBurn(UsageKind.Session, 0, 10).Text("5 h"));
        Assert.Equal("", new UsageBurn(UsageKind.Session, 0, null).Text("5 h"));
    }

    [Fact]
    public void WithoutA5HourWindowTheBurnRateUsesTheWeek()
    {
        var samples = new List<UsageSample> { new(U(T0), W: 10), new(U(T0.AddMinutes(30)), W: 12) };
        Assert.Equal(UsageKind.Week, UsageChartModel.Burn(samples, T0.AddMinutes(40))!.Kind);
    }

    [Fact]
    public async Task ReadingsOfTheRealAppAreRecordedAndTheTabsPopupShowsTheChart()
    {
        var now = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var clock = now;
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "A", Directory = "/srv/a", Llm = "claude" }, new() { Name = "B", Directory = "/srv/b", Llm = "claude" }] });
        vm.LimitsClock = () => clock;
        var level = 10.0;
        vm.ReadAccountLimits = (_, llm, _) => Task.FromResult(llm == "claude"
            ? new AccountLimits(new LimitWindow(level, now.AddHours(3), 300), new LimitWindow(30, now.AddDays(3), 10080), null, clock.AddMinutes(-1))
            : AccountLimits.Unknown);

        // Tests and screenshots (limits not read) never record.
        await vm.RefreshAccountLimitsAsync(force: true);
        Assert.Null(vm.UsageHistory.Series("claude", ""));

        vm.AccountLimitsEnabled = true;
        await vm.RefreshAccountLimitsAsync(force: true);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(vm.Tabs[0].HasPeekUsage); // one reading: no chart yet
        Assert.True(vm.Tabs[0].HasPeekUsagePending);

        clock = now.AddMinutes(30);
        level = 20;
        vm.MarkUsageStart("claude", "");
        await vm.RefreshAccountLimitsAsync(force: true);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, vm.UsageHistory.Series("claude", "")!.Samples.Count);
        Assert.True(vm.Tabs[0].HasPeekUsage);
        Assert.False(vm.Tabs[0].HasPeekUsagePending);
        Assert.Equal("Senaste 1 h", vm.Tabs[0].PeekUsageSpan);
        Assert.Single(vm.Tabs[0].PeekUsage!.Starts);
        // Tabs sharing the agent and account show the same chart.
        Assert.Equal(vm.Tabs[0].PeekUsage!.Lines[0].Points, vm.Tabs[1].PeekUsage!.Lines[0].Points);
    }
}
