using BoosterAI;
using Xunit;

[Collection(ConfigFileCollection.Name)]
public class QuotaRefreshTests
{
    [Fact]
    public async Task CodexStatusRefreshesEveryAccountWithoutTabsAndOldRolloutsCannotOverwriteIt()
    {
        var now = DateTimeOffset.UtcNow;
        var calls = new List<string?>();
        var vm = new MainViewModel(new AppConfig
        {
            Tabs = [], Accounts = [new() { Id = "team", Agent = "codex", Name = "Team", Directory = "~/.codex-team" }]
        }) { AccountLimitsEnabled = true, CodexResetsEnabled = true, LimitsClock = () => now };
        vm.ReadAccountLimits = (_, _, _) => Task.FromResult(new AccountLimits(new(91, now.AddHours(1)), null, null, now.AddHours(-1)));
        vm.FableUsage = new ClaudeFableUsage((_, _) => (ClaudeUsageReport?)null);
        vm.ReadCodexResets = (_, directory) =>
        {
            calls.Add(directory);
            return Task.FromResult(new CodexAppRead(null)
            {
                QuotaLimits = new(new(directory is null ? 12 : 34, null, 300), new(45, now.AddDays(1), 10080), null, null)
            });
        };
        await vm.RefreshAccountLimitsAsync(force: true);
        var accounts = vm.AccountsEditor("codex")!;
        Assert.Empty(vm.Tabs);
        Assert.Equal(new string?[] { null, "~/.codex-team" }, calls);
        Assert.Equal(12, accounts.Rows[0].SessionPercent);
        Assert.Equal(34, accounts.Rows[1].SessionPercent);
        Assert.Equal(now, accounts.Rows[0].Limits.At);
        await vm.RefreshAccountLimitsAsync(force: true);
        Assert.Equal(2, calls.Count);
        Assert.Equal(12, accounts.Rows[0].SessionPercent);
    }

    [Fact]
    public async Task CodexRetriesOnceAfterResetThenBacksOffAndKeepsTheLastReadTime()
    {
        var start = DateTimeOffset.UtcNow;
        var now = start;
        var calls = 0;
        var vm = new MainViewModel(new AppConfig { Tabs = [] })
        { AccountLimitsEnabled = true, CodexResetsEnabled = true, LimitsClock = () => now };
        vm.ReadCodexResets = (_, _) => Task.FromResult(++calls == 1
            ? new CodexAppRead(null) { QuotaLimits = new(new(90, start.AddSeconds(30), 300), new(24, start.AddDays(1), 10080), null, null) }
            : CodexAppRead.None);
        var accounts = vm.AccountsEditor("codex")!;
        await accounts.RefreshResetsAsync();
        now = start.AddSeconds(31);
        await accounts.RefreshResetsAsync();
        Assert.Equal(2, calls);
        Assert.False(accounts.Rows[0].HasSession);
        Assert.Equal(24, accounts.Rows[0].WeekPercent);
        Assert.Equal(start, accounts.Rows[0].Limits.At);
        Assert.Equal(QuotaReadStatus.Failed, accounts.Rows[0].Limits.RefreshStatus);
        await accounts.RefreshResetsAsync();
        now += TimeSpan.FromSeconds(59);
        await accounts.RefreshResetsAsync();
        Assert.Equal(2, calls);
        now += TimeSpan.FromSeconds(1);
        await accounts.RefreshResetsAsync();
        Assert.Equal(3, calls);
        now += TimeSpan.FromMinutes(1);
        await accounts.RefreshResetsAsync();
        Assert.Equal(3, calls); // the second failure waits two minutes
        now += TimeSpan.FromMinutes(1);
        await accounts.RefreshResetsAsync();
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task ClaudeFreshSharedWindowsReachTheMainMetersAndFailuresDoNotBecomeFresh()
    {
        var now = DateTimeOffset.UtcNow;
        var calls = 0;
        var usage = new ClaudeFableUsage((_, _) => ++calls == 1
            ? new ClaudeUsageReport(new(66, now.AddDays(1)), null) { Session = new(18, null), Week = new(29, now.AddDays(2)) }
            : null);
        var report = await usage.ReadReportAsync("Ubuntu", null, now);
        var vm = new MainViewModel(new AppConfig { Tabs = [] }) { LimitsClock = () => now, AccountLimitsEnabled = true, FableUsage = usage };
        vm.ReadAccountLimits = (_, _, _) => Task.FromResult(AccountLimits.Unknown);
        await vm.RefreshAccountLimitsAsync(force: true);
        var accounts = vm.AccountsEditor("claude")!;
        Assert.Equal(18, accounts.Rows[0].SessionPercent);
        Assert.Equal(29, accounts.Rows[0].WeekPercent);
        Assert.Equal(66, vm.FableOf("")?.Window.UsedPercent);
        var failed = await usage.ReadReportAsync("Ubuntu", null, now.AddMinutes(5));
        Assert.Equal(now, failed!.At);
        Assert.Equal(QuotaReadStatus.Failed, usage.Status("Ubuntu", null));
        Assert.Same(failed, usage.LastReport("Ubuntu", null));
        await usage.ReadReportAsync("Ubuntu", null, now.AddMinutes(5).AddSeconds(59));
        Assert.Equal(2, calls);
        await usage.ReadReportAsync("Ubuntu", null, now.AddMinutes(6));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task ClaudeResetTriggersAnEarlyReadAndConcurrentCallersShareIt()
    {
        var now = DateTimeOffset.UtcNow;
        var calls = 0;
        var usage = new ClaudeFableUsage((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return new ClaudeUsageReport(null, null) { Session = new(20, now.AddSeconds(30)) };
        });
        await usage.ReadReportAsync("Ubuntu", null, now);
        var first = usage.ReadReportAsync("Ubuntu", null, now.AddSeconds(31));
        Assert.Same(first, usage.ReadReportAsync("Ubuntu", null, now.AddSeconds(32)));
        await first;
        Assert.Equal(2, calls);
        Assert.Equal(20, (await usage.ReadReportAsync("Ubuntu", null, now.AddSeconds(33)))?.Session?.UsedPercent);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ReadFailuresHaveBoundedBackoffAndTypedReasons()
    {
        Assert.Equal(TimeSpan.FromMinutes(30), QuotaRefresh.RetryInterval(100));
        Assert.Equal(QuotaReadStatus.Unavailable, CodexResets.ParseApp("BOOSTER_RESETS={\"error\":\"unknown method\",\"code\":-32601}").Status);
        Assert.Equal(QuotaReadStatus.Authentication, CodexResets.ParseApp("BOOSTER_RESETS={\"error\":\"401 unauthorized\"}").Status);
        Assert.Equal(QuotaReadStatus.Failed, CodexResets.ParseApp(null).Status);
    }
    [Fact]
    public async Task DistributionChangeClearsQuotasAndDiscardsAnOldInFlightResponse()
    {
        var config = new AppConfig { Tabs = [], WslDistro = "ExampleA" };
        var vm = new MainViewModel(config) { AccountLimitsEnabled = true, CodexResetsEnabled = true };
        var pending = new TaskCompletionSource<CodexAppRead>();
        vm.ReadCodexResets = (distro, _) => distro == "ExampleA" ? pending.Task
            : Task.FromResult(new CodexAppRead(null) { QuotaLimits = new(new(22, null, 300), null, null, null) });
        var accounts = vm.AccountsEditor("codex")!;
        var old = accounts.RefreshResetsAsync();
        config.WslDistro = "ExampleB";
        vm.ResetAccountLimitsForDistro();
        Assert.Null(accounts.Rows[0].Limits.At);
        await accounts.RefreshResetsAsync();
        pending.SetResult(new CodexAppRead(null) { QuotaLimits = new(new(99, null, 300), null, null, null) });
        await old;
        Assert.Equal(22, accounts.Rows[0].SessionPercent);
    }

    [Fact]
    public void UnknownQuotaNotesExplainAuthenticationAndUnsupportedStatus()
    {
        foreach (var status in new[] { QuotaReadStatus.Authentication, QuotaReadStatus.Unavailable })
        {
            var limits = AccountLimits.Unknown with { RefreshStatus = status };
            Assert.Contains(limits.RefreshNote.Trim(), LimitIndicator.Note(limits, DateTimeOffset.UtcNow, "source").Tip);
        }
    }

    [Fact]
    public async Task AgyStatusRefreshesWithoutTabsAndKeepsItsValueOnFailure()
    {
        var now = DateTimeOffset.UtcNow;
        var start = now;
        var calls = 0;
        var vm = new MainViewModel(new AppConfig { Tabs = [] })
        { AccountLimitsEnabled = true, AgyQuotaEnabled = true, LimitsClock = () => now };
        vm.ReadAgyQuota = _ => Task.FromResult(++calls == 1
            ? new AccountLimits(new(32, null, 300), new(48, now.AddDays(1), 10080), null, now) { RefreshStatus = QuotaReadStatus.Current }
            : AccountLimits.Unknown with { RefreshStatus = QuotaReadStatus.Authentication });
        vm.ReadAccountLimits = (_, _, _) => Task.FromResult(AccountLimits.Unknown);
        vm.FableUsage = new ClaudeFableUsage((_, _) => (ClaudeUsageReport?)null);
        await vm.RefreshAccountLimitsAsync(force: true);
        var box = ModelGauges.Build(vm.ModelGaugeSources()).Single(b => b.Agent == "agy");
        Assert.Equal(32, box.Lines[0].Used);
        Assert.Contains(LimitText.Age(start, now), box.Lines[0].Tip);
        await vm.RefreshAccountLimitsAsync(force: true);
        Assert.Equal(1, calls);
        now += TimeSpan.FromMinutes(5);
        await vm.RefreshAccountLimitsAsync(force: true);
        box = ModelGauges.Build(vm.ModelGaugeSources()).Single(b => b.Agent == "agy");
        Assert.Equal(32, box.Lines[0].Used);
        Assert.Contains(Loc.Get("account.limit.refresh.authentication"), box.Lines[0].Tip);
        Assert.Contains(LimitText.Age(start, now), box.Lines[0].Tip);
    }

    /// <summary>
    /// #782: at start, without tabs, each agent's box first shows the last run's saved values as such while they are read again, then the
    /// current ones; a read that failed says why on the box, also after the saved values were read from disk again.
    /// </summary>
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    public async Task SavedLevelsFromTheLastRunAreMarkedUntilTheyAreReadAgain(string agent)
    {
        var now = DateTimeOffset.UtcNow;
        var saved = now.AddDays(-1);
        var pending = new TaskCompletionSource();
        var answer = QuotaReadStatus.Authentication;
        var vm = new MainViewModel(new AppConfig { Tabs = [] })
        { AccountLimitsEnabled = true, AgyQuotaEnabled = true, CodexResetsEnabled = true, LimitsClock = () => now };
        AccountLimits Levels(double used, DateTimeOffset? at) => new(null, new(used, now.AddDays(3), 10080), null, at);
        vm.ReadAccountLimits = (_, _, _) => Task.FromResult(Levels(12, saved));
        vm.ReadAgyQuota = async _ =>
        {
            await pending.Task;
            return answer == QuotaReadStatus.Current ? Levels(48, now) with { RefreshStatus = answer } : AccountLimits.Unknown with { RefreshStatus = answer };
        };
        vm.ReadCodexResets = async (_, _) =>
        {
            await pending.Task;
            return new CodexAppRead(null) { Status = answer, QuotaLimits = answer == QuotaReadStatus.Current ? Levels(48, null) : null };
        };
        vm.FableUsage = new ClaudeFableUsage((_, _) =>
        {
            pending.Task.Wait();
            return answer == QuotaReadStatus.Current ? new ClaudeUsageReport(null, null) { Week = new(48, now.AddDays(3)) } : throw new QuotaReadException(answer);
        });
        ModelGaugeBox Box() => ModelGauges.Build(vm.ModelGaugeSources()).Single(b => b.Agent == agent);
        async Task Until(Func<ModelGaugeBox, bool> done)
        {
            for (var i = 0; i < 200 && !done(Box()); i++) await Task.Delay(25);
            Assert.True(done(Box()), Box().Name);
        }

        var refresh = vm.RefreshAccountLimitsAsync(force: true);
        await Until(b => b.Known);
        Assert.Equal(12, Box().Lines[0].Used);
        Assert.EndsWith(Loc.Get("account.limit.old.reading"), Box().Old);
        Assert.Contains(HumanTime.Since(saved, now), Box().Old);
        Assert.False(Box().OldWarns);
        Assert.Null(Box().Tightest); // never the least used

        pending.SetResult();
        await refresh;
        await Until(b => b.OldWarns);
        Assert.EndsWith(Loc.Get("account.limit.old.authentication"), Box().Old);
        // The saved values are read from disk again: the reason stays.
        now += TimeSpan.FromMinutes(1);
        if (agent != "agy") await vm.AccountsEditor(agent)!.RefreshLimitsAsync();
        Assert.EndsWith(Loc.Get("account.limit.old.authentication"), Box().Old);

        // The user logged in: no longer backoff than the usual five minutes.
        answer = QuotaReadStatus.Current;
        now += TimeSpan.FromMinutes(5);
        await vm.RefreshAccountLimitsAsync(force: true);
        await Until(b => b is { IsOld: false, Lines: [{ Used: 48 }] });
        Assert.Equal(48, Box().Tightest);
    }

    [Fact]
    public async Task ALoginReadsTheAccountsLimitsAtOnce()
    {
        var now = DateTimeOffset.UtcNow;
        var (codex, claude) = (new List<string?>(), new List<string?>());
        var vm = new MainViewModel(new AppConfig
        {
            Tabs = [], Accounts = [new() { Id = "a", Agent = "codex", Name = "A", Directory = "~/.codex-a" }, new() { Id = "b", Agent = "claude", Name = "B", Directory = "~/.claude-b" }]
        }) { AccountLimitsEnabled = true, CodexResetsEnabled = true, LimitsClock = () => now };
        vm.ReadAccountLimits = (_, _, _) => Task.FromResult(AccountLimits.Unknown);
        vm.ReadCodexResets = (_, d) => { codex.Add(d); return Task.FromResult(CodexAppRead.None); };
        vm.FableUsage = new ClaudeFableUsage((_, d) => { lock (claude) claude.Add(d); return (ClaudeUsageReport?)null; });
        await vm.RefreshLimitsAfterLoginAsync("codex", "~/.codex-a");
        await vm.RefreshLimitsAfterLoginAsync("codex", "~/.codex-a");
        await vm.RefreshLimitsAfterLoginAsync("claude", "~/.claude-b");
        await vm.RefreshLimitsAfterLoginAsync("claude", "~/.claude-b");
        await vm.RefreshLimitsAfterLoginAsync("agy", null);
        Assert.Equal(["~/.codex-a", "~/.codex-a"], codex);
        Assert.Equal(["~/.claude-b", "~/.claude-b"], claude);
    }

    [Fact]
    public async Task ExternallySavedDistributionClearsQuotasAndRejectsTheOldPendingRead()
    {
        var root = Directory.CreateTempSubdirectory("booster-quota-merge-").FullName;
        var previousConfig = ConfigStore.PathOnDisk;
        var pending = new TaskCompletionSource<CodexAppRead>();
        Task oldRead = Task.CompletedTask;
        try
        {
            ConfigStore.UseFile(Path.Combine(root, "config.json"));
            ConfigStore.Save(new AppConfig { Tabs = [], WslDistro = "ExampleA" });
            using var vm = new MainViewModel(ConfigStore.Load()) { AccountLimitsEnabled = true, CodexResetsEnabled = true };
            var reads = 0;
            vm.ReadCodexResets = (distro, _) => distro == "ExampleA" && ++reads > 1 ? pending.Task
                : Task.FromResult(new CodexAppRead(null) { QuotaLimits = new(new(distro == "ExampleA" ? 55 : 22, null, 300), null, null, null) });
            var accounts = vm.AccountsEditor("codex")!;
            await accounts.RefreshResetsAsync();
            Assert.Equal(55, accounts.Rows[0].SessionPercent);
            oldRead = accounts.RefreshResetsAsync(force: true);

            // Another app instance saves a distro choice while this instance has a status call in flight.
            var external = ConfigStore.Load();
            external.WslDistro = "ExampleB";
            ConfigStore.Save(external);
            vm.Save();
            Assert.Equal("ExampleB", vm.WslDistro);
            Assert.Null(accounts.Rows[0].Limits.At);
            Assert.False(accounts.Rows[0].HasSession);

            pending.SetResult(new CodexAppRead(null) { QuotaLimits = new(new(99, null, 300), null, null, null) });
            await oldRead;
            Assert.Null(accounts.Rows[0].Limits.At);
            await accounts.RefreshResetsAsync();
            Assert.Equal(22, accounts.Rows[0].SessionPercent);
        }
        finally
        {
            pending.TrySetResult(CodexAppRead.None);
            await oldRead;
            ConfigStore.UseFile(previousConfig);
            TestFolder.Delete(root);
        }
    }

}
