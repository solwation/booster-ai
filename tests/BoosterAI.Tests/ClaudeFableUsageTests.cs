using BoosterAI;
using Xunit;

[Collection(ConfigFileCollection.Name)]
public class ClaudeFableUsageTests
{
    private const string Success = """{"type":"result","subtype":"success","num_turns":0,"is_error":false}""";
    private const string Fable = """
        {"kind":"weekly_scoped","percent":82.5,"resets_at":"2026-12-01T12:34:00Z","scope":{"model":{"display_name":"Claude Fable 5.2"}}}
        """;

    private static string Report(string rows) =>
        $$$$"""{"type":"assistant","usage_report":{"rate_limits":{"limits":[{{{{rows.ReplaceLineEndings("")}}}}]}}}""";

    [Fact]
    public void ReadsScopedFableWithItsOwnResetTime()
    {
        var output = "login shell banner\n{banner\n" + Report("""
            {"kind":"weekly_all","percent":99,"scope":{"model":{"display_name":"Fable"}}},
            {"kind":"weekly_scoped","percent":94,"scope":{"model":{"display_name":"Opus"}}},
            """ + Fable) + "\n" + Success;
        var fable = Assert.IsType<LimitWindow>(ClaudeFableUsage.Parse(output));
        Assert.Equal(82.5, fable.UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 12, 34, 0, TimeSpan.Zero), fable.ResetsAt);
    }

    [Fact]
    public void ReadsTheSharedWindowsSeparatelyFromTheFableWindow()
    {
        var report = Assert.IsType<ClaudeUsageReport>(ClaudeFableUsage.ParseReport(Report("""
            {"kind":"session","percent":24,"resets_at":null},
            {"kind":"weekly_all","percent":64,"resets_at":"2026-12-19T00:00:00Z"},
            """ + Fable) + "\n" + Success));
        Assert.Equal(24, report.Session!.UsedPercent);
        Assert.Null(report.Session.ResetsAt);
        Assert.Equal(64, report.Week!.UsedPercent);
        Assert.Equal(82.5, report.Fable!.UsedPercent);
    }

    [Fact]
    public void IgnoresMissingInvalidAndFailedReports()
    {
        Assert.Null(ClaudeFableUsage.Parse(Report("") + "\n" + Success));
        Assert.Null(ClaudeFableUsage.Parse(Report(Fable)));
        Assert.Null(ClaudeFableUsage.Parse(Report(Fable) + "\n" + Success.Replace(":0", ":1")));
        Assert.Null(ClaudeFableUsage.Parse(Report(Fable.Replace("82.5", "101")) + "\n" + Success));
        Assert.Null(ClaudeFableUsage.Parse(Report(Fable.Replace("82.5", "\"82.5\"")) + "\n" + Success));
    }

    [Fact]
    public void ShowsFableOutsideTheSharedWindowsAndDropsItAtReset()
    {
        var fable = ClaudeFableUsage.Parse(Report(Fable.Replace("\"2026-12-01T12:34:00Z\"", "null")) + "\n" + Success);
        Assert.NotNull(fable);
        var now = DateTimeOffset.UtcNow;
        var limits = AccountLimits.Unknown with { Fable = fable };
        Assert.Null(LimitIndicator.For(limits, now));
        var detail = Assert.IsType<LimitIndicator>(LimitIndicator.For(limits, now, includeFable: true));
        Assert.Equal(83, detail.UsedPercent);
        var row = Assert.Single(detail.Rows, r => r.Known);
        Assert.Equal("Fable", row.Label);
        Assert.Empty(row.ResetText);
        Assert.Equal(83, row.Used);
        limits = limits with { Fable = fable with { ResetsAt = now } };
        Assert.Null(LimitIndicator.For(limits, now, includeFable: true));
    }

    [Fact]
    public async Task ReusesPendingAndCompletedReadsOnlyForTheSameAccountAndDistribution()
    {
        var calls = 0;
        var usage = new ClaudeFableUsage((distro, directory) =>
        {
            Interlocked.Increment(ref calls);
            return directory is null ? null : new LimitWindow(distro == "Ubuntu" ? 11 : 22, null);
        });
        var now = DateTimeOffset.UtcNow;
        var first = usage.ReadReportAsync("Ubuntu", "/accounts/team", now);
        Assert.Same(first, usage.ReadReportAsync("Ubuntu", "/accounts/team", now.AddSeconds(30)));
        Assert.Equal(11, (await first)?.Fable?.UsedPercent);
        Assert.Equal(22, (await usage.ReadAsync("Debian", "/accounts/team", now))?.UsedPercent);
        Assert.Null(await usage.ReadAsync("Ubuntu", null, now));
        Assert.Equal(11, (await usage.ReadAsync("Ubuntu", "/accounts/team", now.Add(ClaudeFableUsage.Interval)))?.UsedPercent);
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData("fable", true)]
    [InlineData("FABLE[1m]", true)]
    [InlineData("claude-fable-5-2", true)]
    [InlineData("Claude Fable 5.2", true)]
    [InlineData("claude-sonnet-5-5", false)]
    [InlineData("other-fable", false)]
    [InlineData("fablelike", false)]
    [InlineData("standard", false)]
    public void OnlyFableModelChoicesUseItsScopedWindow(string model, bool expected) =>
        Assert.Equal(expected, ClaudeFableUsage.IsFableModel(model));

    [Fact]
    public async Task TheWeeklyMeterAndPopupFollowTheSelectedModelAndAccount()
    {
        var now = DateTimeOffset.UtcNow;
        const string distro = "ExampleDistro";
        const string work = "~/.claude-work";
        var usage = new ClaudeFableUsage((_, directory) => directory is null ? new LimitWindow(83, now.AddDays(2)) : null);
        // Give the headless UI deterministic cache hits. The separate cache test covers scheduling.
        await usage.ReadAsync(distro, null, now);
        await usage.ReadAsync(distro, work, now);

        BoosterAI.Tests.UiSession.Run(() =>
        {
            var owner = new MainViewModel(new AppConfig
            {
                WslDistro = distro,
                Accounts = [new() { Id = "work", Agent = "claude", Name = "Work", Directory = work }],
                Tabs =
                [
                    new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-fable-5-2" },
                    new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "claude", Model = "claude-sonnet-5-5" },
                ],
            });
            owner.LimitsClock = () => now;
            owner.AccountLimitsEnabled = true;
            owner.ReadAccountLimits = (_, _, _) => Task.FromResult(
                new AccountLimits(new(40, now.AddHours(2)), new(62, now.AddDays(3)), null, now));
            owner.FableUsage = usage;
            Assert.True(owner.RefreshAccountLimitsAsync(force: true).IsCompletedSuccessfully);

            var fable = owner.Tabs[0];
            var sonnet = owner.Tabs[1];
            Assert.Equal(83, fable.SelectedAgentChoice!.WeekMeterPercent);
            Assert.Equal(83, fable.SelectedAgentChoice.Limit!.UsedPercent);
            Assert.Equal(new double[] { 40, 83, 62 }, fable.PeekLimitRows.Select(row => row.Used));
            Assert.Equal(62, sonnet.SelectedAgentChoice!.WeekMeterPercent);
            // #430: a tab on another model lists the Fable window last, for information only.
            Assert.Equal(new double[] { 40, 62, 83 }, sonnet.PeekLimitRows.Select(row => row.Used));
            Assert.Equal("Fable", sonnet.PeekLimitRows[2].Label);
            Assert.Equal(62, sonnet.SelectedAgentChoice!.Limit!.UsedPercent);

            fable.Model = "claude-sonnet-5-5";
            Assert.Equal(62, fable.SelectedAgentChoice!.WeekMeterPercent);
            fable.Account = "work";
            fable.Model = "fable";
            Assert.True(owner.RefreshAccountLimitsAsync(force: true).IsCompletedSuccessfully);
            // The model meter has no value, and the popup still names the separate shared week.
            Assert.True(fable.SelectedAgentChoice!.WeekMeterUnknown);
            Assert.Equal("Fable", fable.PeekLimitRows[1].Label);
            Assert.False(fable.PeekLimitRows[1].Known);
            Assert.Equal(62, fable.PeekLimitRows[2].Used);
        });
    }

    [Fact]
    public void ScopeUsesTheSelectedAccountAndThePlatformShell()
    {
        var command = ClaudeFableUsage.Command("ExampleDistro", "~/Claude's Team");
        var script = command.ArgumentList[^1];
        Assert.Contains("export CLAUDE_CONFIG_DIR=~/", script);
        Assert.Contains("test -d \"$CLAUDE_CONFIG_DIR\"", script);
        Assert.Contains(" /usage", script);
        Assert.DoesNotContain("CLAUDE_CONFIG_DIR", ClaudeFableUsage.Script(null));
        Assert.Throws<ArgumentException>(() => ClaudeFableUsage.Script("relative"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("wsl.exe", command.FileName);
            Assert.Equal("ExampleDistro", command.ArgumentList[1]);
        }
        else Assert.Equal("bash", command.FileName);
    }

    private static string ReportWithCredits(string extra) =>
        $$$$"""{"type":"assistant","usage_report":{"rate_limits":{"limits":[{{{{Fable.ReplaceLineEndings("")}}}}],"extra_usage":{{{{extra}}}}}}}""";

    [Fact]
    public void ReadsUsageCreditsFromExtraUsage()
    {
        // #428: the shape Claude Code 2.1.340 reports, amounts in cents.
        var report = Assert.IsType<ClaudeUsageReport>(ClaudeFableUsage.ParseReport(ReportWithCredits(
            """{"is_enabled":true,"monthly_limit":5000,"used_credits":805,"utilization":16.1,"currency":"EUR"}""") + "\n" + Success));
        Assert.Equal(82.5, report.Fable?.UsedPercent);
        var credits = Assert.IsType<LimitCredits>(report.Credits);
        Assert.True(credits.Available);
        Assert.Equal(8.05m, credits.Used);
        Assert.Equal(50m, credits.Limit);
        Assert.Equal("EUR", credits.Currency);
    }

    [Theory]
    [InlineData("""{"is_enabled":true,"monthly_limit":5000,"used_credits":5000,"currency":"EUR"}""", false)]
    [InlineData("""{"is_enabled":false,"monthly_limit":null,"used_credits":null}""", false)]
    [InlineData("""{"is_enabled":true,"monthly_limit":null,"used_credits":120}""", true)]
    public void CreditsAreAvailableOnlyWhenEnabledWithRoomLeft(string extra, bool available)
    {
        var report = ClaudeFableUsage.ParseReport(ReportWithCredits(extra) + "\n" + Success);
        Assert.Equal(available, report?.Credits?.Available);
    }

    [Fact]
    public void MissingOrBrokenExtraUsageLeavesCreditsUnknown()
    {
        Assert.Null(ClaudeFableUsage.ParseReport(Report(Fable) + "\n" + Success)?.Credits);
        Assert.Null(ClaudeFableUsage.ParseReport(ReportWithCredits("\"yes\"") + "\n" + Success)?.Credits);
        Assert.Null(ClaudeFableUsage.ParseReport(ReportWithCredits("""{"monthly_limit":5000}""") + "\n" + Success)?.Credits);
    }

    [Fact]
    public void ClaudeCreditsTextNamesTheSpentAmountAndCap()
    {
        var previous = Loc.Language;
        var currency = Money.Currency;
        try
        {
            Money.Currency = Currencies.Usd; // no conversion: the amounts stay in the account's currency
            var credits = new LimitCredits(true, false, null) { Used = 8.05m, Limit = 50m, Currency = "EUR" };
            Loc.Use("sv");
            Assert.Equal("Krediter: 8,05 € av 50,00 € använda", LimitText.Credits(credits).Replace("\u00a0", " "));
            Loc.Use("en");
            Assert.Equal("Credits: €8.05 of €50.00 used", LimitText.Credits(credits));
        }
        finally { Loc.Use(previous); Money.Currency = currency; }
    }

    [Fact]
    public async Task AUsedUpClaudeWeekWithCreditsShowsCreditsInsteadOfAWarning()
    {
        var now = DateTimeOffset.UtcNow;
        const string distro = "ExampleDistro";
        var reads = 0;
        var usage = new ClaudeFableUsage((_, _) =>
        {
            reads++;
            return new ClaudeUsageReport(null, new LimitCredits(true, false, null) { Used = 8.05m, Limit = 50m, Currency = "EUR" });
        });
        await usage.ReadReportAsync(distro, null, now);

        BoosterAI.Tests.UiSession.Run(() =>
        {
            var owner = new MainViewModel(new AppConfig
            {
                WslDistro = distro,
                Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5" }],
            });
            owner.LimitsClock = () => now;
            owner.AccountLimitsEnabled = true;
            owner.ReadAccountLimits = (_, _, _) => Task.FromResult(
                new AccountLimits(new(0, now.AddHours(4)), new(100, now.AddDays(2)), null, now));
            owner.FableUsage = usage;
            Assert.True(owner.RefreshAccountLimitsAsync(force: true).IsCompletedSuccessfully);

            var limit = owner.Tabs[0].SelectedAgentChoice!.Limit!;
            Assert.True(limit.UsingCredits);
            Assert.False(limit.Warn);
            Assert.Contains("50", limit.CreditsText);
        });
        Assert.Equal(1, reads); // the cached read within the interval is reused
    }

    [Fact]
    public async Task ALowClaudeReadingStartsNoUsageRead()
    {
        var now = DateTimeOffset.UtcNow;
        var reads = 0;
        var usage = new ClaudeFableUsage((_, _) => { reads++; return new ClaudeUsageReport(null, null); });
        var owner = new MainViewModel(new AppConfig { WslDistro = "ExampleDistro" }) { LimitsClock = () => now, FableUsage = usage };
        var limits = new AccountLimits(new(10, now.AddHours(4)), new(40, now.AddDays(2)), null, now);
        Assert.Same(limits, owner.WithClaudeCredits(null, limits, () => Assert.Fail("no read was started")));
        await Task.Yield();
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task EveryClaudeTabReadsItsAccountsModelWindowsAtMostOncePerInterval()
    {
        // #430: a Claude tab on Sonnet still keeps the Fable window current; a Codex tab starts no /usage read.
        var now = DateTimeOffset.UtcNow;
        var reads = new List<string?>();
        var usage = new ClaudeFableUsage((_, directory) => { lock (reads) reads.Add(directory); return new LimitWindow(30, now.AddDays(2)); });
        BoosterAI.Tests.UiSession.Run(() =>
        {
            var owner = new MainViewModel(new AppConfig
            {
                WslDistro = "ExampleDistro",
                Tabs =
                [
                    new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-sonnet-5-5" },
                    new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex" },
                ],
            });
            owner.LimitsClock = () => now;
            owner.AccountLimitsEnabled = true;
            owner.ReadAccountLimits = (_, _, _) => Task.FromResult(new AccountLimits(new(10, now.AddHours(2)), new(20, now.AddDays(3)), null, now));
            owner.FableUsage = usage;
            _ = owner.RefreshAccountLimitsAsync(force: true);
            _ = owner.RefreshAccountLimitsAsync(force: true);
        });
        for (var i = 0; i < 100 && reads.Count == 0; i++) await Task.Delay(20);
        await Task.Delay(100);
        lock (reads) Assert.Equal(new string?[] { null }, reads);
    }

    [Fact]
    public async Task UnusedClaudeAccountsReadModelWindowsWithoutAnyTabs()
    {
        var now = DateTimeOffset.UtcNow;
        var reads = new List<string?>();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var usage = new ClaudeFableUsage((_, directory) =>
        {
            lock (reads) { reads.Add(directory); if (reads.Count == 2) arrived.TrySetResult(); }
            return new LimitWindow(31, now.AddDays(2));
        });
        var owner = new MainViewModel(new AppConfig
        {
            Tabs = [],
            Accounts = [new() { Id = "work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }],
        }) { LimitsClock = () => now, AccountLimitsEnabled = true, FableUsage = usage };
        owner.ReadAccountLimits = (_, _, _) => Task.FromResult(AccountLimits.Unknown);
        await owner.RefreshAccountLimitsAsync(force: true);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.WhenAll(usage.ReadAsync("Ubuntu", null, now), usage.ReadAsync("Ubuntu", "~/.claude-work", now));
        await owner.RefreshAccountLimitsAsync(force: true);
        lock (reads) Assert.Equal(new string?[] { null, "~/.claude-work" }, reads.OrderBy(d => d));
        Assert.Equal(31, owner.FableOf("~/.claude-work")?.Window.UsedPercent);
    }

    [Fact]
    public void AnOtherModelsFableRowNeitherCountsNorWarns()
    {
        var now = DateTimeOffset.UtcNow;
        var limits = new AccountLimits(new(10, now.AddHours(2)), new(20, now.AddDays(3)), null, now) { Fable = new(97, now.AddDays(2)) };
        var info = Assert.IsType<LimitIndicator>(LimitIndicator.For(limits, now, fableInfo: true));
        Assert.Equal(20, info.UsedPercent);
        Assert.False(info.Warn);
        Assert.Equal("Fable", info.Rows[^1].Label);
        Assert.DoesNotContain(LimitIndicator.For(limits, now)!.Rows, row => row.Label == "Fable");
    }
}
