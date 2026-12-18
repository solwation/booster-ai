using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class AptUpdateTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
    private static string Probe(int count = 0, DateTime? stamp = null) => "BOOSTER_APT_STAMP=" + (stamp is null ? 0 : new DateTimeOffset(stamp.Value).ToUnixTimeSeconds())
        + "\n" + string.Concat(Enumerable.Repeat("Inst sample [1] (2 example)\n", count))
        + $"{count} upgraded, 0 newly installed, 0 to remove and 1 not upgraded.\n";
    private static WslCommandResult Result(string output = "", int exit = 0, bool timeout = false, bool started = true) => new(started, timeout, exit, output, TimeSpan.Zero);
    private sealed class Steps : IWslUpdateSteps
    {
        public bool Supported { get; set; } = true;
        public List<string[]> Calls = [];
        public Func<string[], CancellationToken, Task<WslCommandResult>> Run = (_, _) => Task.FromResult(Result(Probe()));
        public Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation)
        { Calls.Add(args); return Run(args, cancellation); }
        public Task<string> LatestAsync(CancellationToken cancellation) => throw new InvalidOperationException("apt must not depend on the WSL runtime release");
    }
    [Theory]
    [InlineData(0, -25, "stale")]
    [InlineData(3, -25, "stale")]
    [InlineData(3, -1, "available")]
    [InlineData(0, -1, "current")]
    public async Task DiscoveryDistinguishesFreshStaleAndAvailable(int count, int age, string status)
    {
        var cfg = new AppConfig(); var steps = new Steps { Run = (_, _) => Task.FromResult(Result(Probe(count, Now.AddHours(age)))) };
        using var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => Now);
        await vm.CheckAsync();
        Assert.Equal(status, cfg.AptStatus);
        Assert.Equal(status != "current", vm.IsVisible);
        Assert.Equal(status is "available" or "stale", vm.CanUpdate);
        Assert.DoesNotContain("--user", steps.Calls.Single());
        Assert.Equal(AptUpdateLogic.Probe, steps.Calls.Single()[^1]);
    }
    [Fact]
    public async Task DailyCacheLaterAndFreshnessSurviveConfigRoundtrip()
    {
        var cfg = new AppConfig(); var now = Now;
        var steps = new Steps { Run = (_, _) => Task.FromResult(Result(Probe(2, Now.AddHours(-23)))) };
        using (var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => now)) { await vm.CheckAsync(); Assert.Contains("2", vm.Text); }
        cfg = ConfigStore.Copy(cfg);
        now += TimeSpan.FromHours(2);
        using var next = new AptUpdateViewModel(cfg, () => { }, steps, () => now);
        await next.CheckAsync();
        Assert.Equal(Loc.Format("apt.stale", cfg.WslDistro), next.Text);
        Assert.Single(steps.Calls);
        next.Later();
        cfg = ConfigStore.Copy(cfg);
        using var later = new AptUpdateViewModel(cfg, () => { }, steps, () => now);
        await later.CheckAsync(); Assert.False(later.IsVisible);
        Assert.Equal(Now.AddHours(-23), cfg.AptRefreshed);
        Assert.Equal(now, cfg.AptLater);
    }
    [Theory]
    [InlineData(42, false, true, "unsupported")]
    [InlineData(100, false, true, "checkfailed")]
    [InlineData(0, true, true, "checktimeout")]
    [InlineData(0, false, false, "checkfailed")]
    [InlineData(0, false, true, "checkfailed")]
    public async Task FailedUnsupportedTimeoutOrUnrecognizedChecksAreNeverCurrent(int exit, bool timeout, bool started, string expected)
    {
        var cfg = new AppConfig(); var steps = new Steps { Run = (_, _) => Task.FromResult(Result("Could not get lock / network / invalid distro", exit, timeout, started)) };
        using var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => Now) { Delay = (_, _) => Task.CompletedTask };
        await vm.CheckAsync(); await vm.CheckAsync();
        Assert.Equal(expected, cfg.AptStatus); Assert.Equal(expected != "unsupported", vm.ShowManual); Assert.True(vm.Failed); Assert.False(vm.CanUpdate);
        // Unsupported is final; any other failure is retried within the check, then not again until the short interval.
        Assert.Equal(expected == "unsupported" ? 1 : 1 + AptUpdateViewModel.RetryDelays.Length, steps.Calls.Count);
        Assert.Equal(Loc.Format("apt." + expected, cfg.WslDistro), vm.Text);
    }
    [Fact]
    public async Task ColdWslStartIsRetriedSilentlyBeforeAnyFailureIsShown()
    {
        var cfg = new AppConfig(); var delays = new List<TimeSpan>(); var visibleDuringRetry = false; AptUpdateViewModel? model = null;
        var results = new Queue<WslCommandResult>([Result("", timeout: true), Result("Wsl/Service/E_UNEXPECTED", 1), Result(Probe(0, Now))]);
        var steps = new Steps { Run = (_, _) => Task.FromResult(results.Dequeue()) };
        using var vm = model = new AptUpdateViewModel(cfg, () => { }, steps, () => Now)
        { Delay = (d, _) => { delays.Add(d); visibleDuringRetry |= model!.IsVisible || model.Failed; return Task.CompletedTask; } };
        await vm.CheckAsync();
        Assert.Equal(3, steps.Calls.Count); Assert.Equal(AptUpdateViewModel.RetryDelays, delays); Assert.False(visibleDuringRetry);
        Assert.Equal("current", cfg.AptStatus); Assert.False(vm.IsVisible); Assert.False(vm.Failed); Assert.Null(cfg.AptDetails);
    }
    [Fact]
    public async Task PersistentCheckFailureKeepsDetailsAcrossRestartAndIsCheckedAgainSoon()
    {
        var cfg = new AppConfig(); var now = Now;
        var steps = new Steps { Run = (_, _) => Task.FromResult(Result("", 1)) };
        using (var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => now) { Delay = (_, _) => Task.CompletedTask })
        { await vm.CheckAsync(); Assert.True(vm.Failed); Assert.Equal(Loc.Format("apt.detail.exit", 1), vm.Details); }
        Assert.DoesNotContain("network", cfg.AptDetails, StringComparison.OrdinalIgnoreCase);
        cfg = ConfigStore.Copy(cfg); var calls = steps.Calls.Count;
        now += TimeSpan.FromMinutes(10);
        using (var restarted = new AptUpdateViewModel(cfg, () => { }, steps, () => now))
        { await restarted.CheckAsync(); Assert.Equal(calls, steps.Calls.Count); Assert.True(restarted.Failed); Assert.Equal(Loc.Format("apt.detail.exit", 1), restarted.Details); }
        now += AptUpdateLogic.FailedCheckInterval;
        steps.Run = (_, _) => Task.FromResult(Result(Probe(0, now)));
        using var later = new AptUpdateViewModel(cfg, () => { }, steps, () => now);
        await later.CheckAsync();
        Assert.Equal(calls + 1, steps.Calls.Count); Assert.Equal("current", cfg.AptStatus); Assert.False(later.IsVisible); Assert.Null(cfg.AptDetails);
    }
    [Fact]
    public void FailedResultsAreCheckedAgainWithinTheHourlyTimerButTrustedOnesDaily()
    {
        foreach (var failed in new[] { "failed", "checkfailed", "checktimeout" })
        {
            Assert.False(AptUpdateLogic.CheckDue(failed, Now, Now.AddMinutes(29)));
            Assert.True(AptUpdateLogic.CheckDue(failed, Now, Now.AddMinutes(30)));
        }
        Assert.False(AptUpdateLogic.CheckDue("current", Now, Now.AddHours(23)));
        Assert.True(AptUpdateLogic.CheckDue("current", Now, Now.AddHours(24)));
    }
    [Fact]
    public async Task ExplicitApprovalUsesExactDistroAndRootWithoutPassword()
    {
        var cfg = new AppConfig { WslDistro = "Example distro" }; var steps = new Steps();
        using var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => Now);
        await vm.CheckAsync(); await vm.UpdateAsync(false); Assert.Single(steps.Calls);
        await vm.UpdateAsync(true, "other"); Assert.Single(steps.Calls);
        vm.MayInstall = () => false; await vm.UpdateAsync(true); Assert.Single(steps.Calls);
        vm.MayInstall = () => true;
        string? restartDistro = null;
        vm.RestartRequired += d => restartDistro = d;
        steps.Run = (_, _) => Task.FromResult(Result("BOOSTER_REBOOT_REQUIRED"));
        await vm.UpdateAsync(true, cfg.WslDistro);
        Assert.Equal(3, steps.Calls.Count);
        Assert.Equal(AptUpdateLogic.Args(cfg.WslDistro, AptUpdateLogic.Refresh, true), steps.Calls[1]);
        Assert.Equal(AptUpdateLogic.Args(cfg.WslDistro, AptUpdateLogic.Upgrade, true), steps.Calls[2]);
        Assert.Equal(Loc.Format("apt.reboot", cfg.WslDistro), vm.Text); Assert.False(vm.IsBusy); Assert.False(vm.Failed);
        Assert.Equal(cfg.WslDistro, restartDistro);
        Assert.Equal(Now, cfg.AptRefreshed);
        cfg = ConfigStore.Copy(cfg);
        steps.Run = (_, _) => Task.FromResult(Result(Probe()));
        using var restarted = new AptUpdateViewModel(cfg, () => { }, steps, () => Now);
        await restarted.CheckAsync(); Assert.Equal("current", cfg.AptStatus);
    }
    [Theory]
    [InlineData(100, false)]
    [InlineData(0, true)]
    [InlineData(124, false)]
    [InlineData(137, false)]
    public async Task FailedRefreshNeverUpgradesOrRetainsFreshness(int exit, bool timeout)
    {
        var cfg = new AppConfig(); var steps = new Steps();
        using var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => Now);
        await vm.CheckAsync(); cfg.AptRefreshed = Now;
        steps.Run = (_, _) => Task.FromResult(Result("lock / network", exit, timeout));
        await vm.UpdateAsync(true);
        Assert.Equal(2, steps.Calls.Count); Assert.Null(cfg.AptRefreshed); Assert.True(vm.Failed); Assert.False(vm.IsBusy);
        if (timeout || exit is 124 or 137) Assert.Equal(Loc.Format("apt.timeout", cfg.WslDistro), vm.Text);
    }
    [Fact]
    public async Task UpgradeFailureAndCancellationAreHonest()
    {
        foreach (var cancel in new[] { false, true })
        {
            var cfg = new AppConfig(); var steps = new Steps();
            using var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => Now);
            await vm.CheckAsync();
            steps.Run = (args, _) => args[^1] == AptUpdateLogic.Refresh ? Task.FromResult(Result())
                : cancel ? throw new OperationCanceledException() : Task.FromResult(Result("permission / dpkg", 100));
            await vm.UpdateAsync(true); Assert.True(vm.Failed); Assert.False(vm.IsBusy); Assert.Null(cfg.AptRefreshed);
        }
    }
    [Fact]
    public async Task DistroChangesInvalidateCacheAndRejectOldConfirmation()
    {
        var cfg = new AppConfig(); var steps = new Steps(); var now = Now;
        using var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => now);
        await vm.CheckAsync(); var old = cfg.WslDistro;
        cfg.WslDistro = "Debian";
        await vm.UpdateAsync(true, old); Assert.Single(steps.Calls);
        cfg.AptRefreshed = now; cfg.AptLater = now;
        await vm.CheckAsync(); Assert.Equal("Debian", steps.Calls[^1][1]); Assert.Null(cfg.AptRefreshed); Assert.Null(cfg.AptLater);
    }
    [Fact]
    public async Task InflightResultCannotDescribeAnotherDistroAndChecksCoalesce()
    {
        var entered = new TaskCompletionSource(); var complete = new TaskCompletionSource<WslCommandResult>();
        var cfg = new AppConfig(); var steps = new Steps { Run = (_, _) => { entered.SetResult(); return complete.Task; } };
        using var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => Now);
        var check = vm.CheckAsync(); await entered.Task; await vm.CheckAsync(); cfg.WslDistro = "other";
        complete.SetResult(Result(Probe(3, Now))); await check;
        Assert.False(vm.IsVisible); Assert.Single(steps.Calls); Assert.Equal("checkfailed", cfg.AptStatus);
    }
    [Fact]
    public async Task DisposalCancelsAndAwaitsFakeProcessAndOtherPlatformsDoNothing()
    {
        var entered = new TaskCompletionSource(); var stopped = false;
        var steps = new Steps { Run = async (_, ct) => { entered.SetResult(); try { await Task.Delay(Timeout.Infinite, ct); return Result(); } finally { stopped = true; } } };
        var vm = new AptUpdateViewModel(new(), () => { }, steps, () => Now);
        var check = vm.CheckAsync(); await entered.Task; vm.Dispose(); await check; Assert.True(stopped);
        steps.Supported = false;
        using var linux = new AptUpdateViewModel(new(), () => { }, steps, () => Now);
        await linux.CheckAsync(); await linux.UpdateAsync(true); Assert.Single(steps.Calls);
    }
    [Fact]
    public async Task AllThreeInstallationsExcludeOneAnother()
    {
        using (var vm = new MainViewModel(new AppConfig { Tabs = [] }))
        {
            vm.SystemUpdate.Apt.ShowFake("upgrading");
            var asked = false;
            var exit = await vm.RequestExitAsync(_ => { asked = true; throw new InvalidOperationException(); }, _ => throw new InvalidOperationException());
            Assert.Equal(ExitOutcome.Stay, exit); Assert.False(asked);
            Assert.Equal(Loc.Get("systemUpdate.closeBlocked"), vm.SystemUpdate.Heading);
            Assert.False(vm.CanInstallAppUpdate); Assert.False(vm.CanInstallSystemUpdate);
            Assert.False(vm.Update.MayInstall()); Assert.False(vm.SystemUpdate.Wsl.MayInstall());
        }
        using (var vm = new MainViewModel(new AppConfig { Tabs = [] }))
        {
            vm.SystemUpdate.Wsl.ShowFake("updating");
            Assert.False(vm.CanInstallAppUpdate); Assert.False(vm.Update.MayInstall()); Assert.False(vm.SystemUpdate.Apt.MayInstall());
        }
        using (var vm = new MainViewModel(new AppConfig { Tabs = [] }))
        {
            vm.Update.ShowFakePhase("installing", "99.0.0");
            Assert.False(vm.CanInstallSystemUpdate); Assert.False(vm.SystemUpdate.MayInstall()); Assert.False(vm.SystemUpdate.Apt.MayInstall());
        }
    }
    [Fact]
    public async Task ChangingDistroDuringAnApprovedUpdateKeepsCommandsPinnedAndDoesNotSaveFreshnessForTheNewDistro()
    {
        var cfg = new AppConfig(); var steps = new Steps();
        using var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => Now);
        await vm.CheckAsync(); var approved = cfg.WslDistro;
        steps.Run = (args, _) =>
        {
            if (args[^1] == AptUpdateLogic.Refresh) { cfg.WslDistro = "new"; vm.DistroChanged(); }
            return Task.FromResult(Result());
        };
        await vm.UpdateAsync(true, approved);
        Assert.All(steps.Calls, args => Assert.Equal(approved, args[1]));
        Assert.Null(cfg.AptRefreshed); Assert.False(vm.IsVisible);
    }
    [Theory]
    [InlineData("W: Failed to fetch https://example.invalid/Packages")]
    [InlineData("Err:1 https://example.invalid stable InRelease")]
    [InlineData("E: Failed to download index files")]
    public async Task PartialIndexFailureWithExitZeroNeverUpgrades(string warning)
    {
        var cfg = new AppConfig(); var steps = new Steps();
        using var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => Now);
        await vm.CheckAsync(); steps.Run = (_, _) => Task.FromResult(Result(warning));
        await vm.UpdateAsync(true);
        Assert.Equal(2, steps.Calls.Count); Assert.Null(cfg.AptRefreshed); Assert.True(vm.Failed);
    }
    [Theory]
    [InlineData("W: Some index files failed to download")]
    [InlineData("E: Incomplete package data")]
    [InlineData("Err:1 https://example.invalid stable InRelease")]
    public async Task ProbeWarningsCannotClaimFreshOrCurrentEvenWithExitZeroAndValidSummary(string warning)
    {
        var cfg = new AppConfig { AptDistro = "Ubuntu", AptRefreshed = Now };
        var steps = new Steps { Run = (_, _) => Task.FromResult(Result(Probe(0, Now) + "\n" + warning)) };
        using var vm = new AptUpdateViewModel(cfg, () => { }, steps, () => Now) { Delay = (_, _) => Task.CompletedTask };
        await vm.CheckAsync();
        Assert.Equal("checkfailed", cfg.AptStatus); Assert.Null(cfg.AptRefreshed);
        Assert.True(vm.Failed); Assert.False(vm.CanUpdate); Assert.Contains(warning, vm.Details);
    }
    [Fact]
    public void OnlyUserWindowCloseIsDeferredDuringServicing()
    {
        using var vm = new SystemUpdateViewModel(new(), () => { }); vm.Apt.ShowFake("upgrading");
        Assert.False(vm.DeferClose(Avalonia.Controls.WindowCloseReason.OSShutdown, false, false));
        Assert.False(vm.DeferClose(Avalonia.Controls.WindowCloseReason.ApplicationShutdown, false, false));
        Assert.False(vm.DeferClose(Avalonia.Controls.WindowCloseReason.WindowClosing, true, false));
        Assert.False(vm.DeferClose(Avalonia.Controls.WindowCloseReason.WindowClosing, false, true));
        Assert.True(vm.DeferClose(Avalonia.Controls.WindowCloseReason.WindowClosing, false, false));
        Assert.True(vm.DeferExit()); // explicit tray Quit enters RequestExitAsync before shutdown
    }
    // Explicit local Windows transport check: no apt command, index refresh or package mutation.
    [WslPaneFact]
    public async Task WindowsWslAptTransportPreservesQuotesSpacesAndUtf8()
    {
        var distro = Environment.GetEnvironmentVariable("BOOSTERAI_TEST_WSL_DISTRO") ?? "Ubuntu";
        const string expected = "Booster transport \"quoted\" åäö";
        var result = await new WslUpdateSteps().RunAsync(
            AptUpdateLogic.Args(distro, """printf '%s' 'Booster transport "quoted" åäö'""", root: true),
            TimeSpan.FromSeconds(15), CancellationToken.None);
        Assert.True(result.Started); Assert.False(result.TimedOut); Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.Output);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposalRejectsLateRefreshOrUpgradeSuccessWithoutSavingOrStartingAnotherStep(bool lateUpgrade)
    {
        var cfg = new AppConfig(); var steps = new Steps(); var saves = 0;
        using var vm = new AptUpdateViewModel(cfg, () => saves++, steps, () => Now);
        await vm.CheckAsync();
        var entered = new TaskCompletionSource();
        var completion = new TaskCompletionSource<WslCommandResult>();
        steps.Run = (args, _) =>
        {
            if (lateUpgrade && args[^1] == AptUpdateLogic.Refresh) return Task.FromResult(Result());
            entered.SetResult(); return completion.Task; // Intentionally ignores cancellation to expose the teardown race.
        };
        var update = vm.UpdateAsync(true);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var beforeTeardown = saves;
            vm.Dispose(); completion.SetResult(Result());
            await update;
            Assert.Equal(beforeTeardown, saves); Assert.Null(cfg.AptRefreshed);
            Assert.Equal("failed", cfg.AptStatus); Assert.False(vm.IsBusy);
            Assert.Equal(lateUpgrade ? 3 : 2, steps.Calls.Count);
        }
        finally
        {
            vm.Dispose(); completion.TrySetResult(Result()); await update;
        }
    }
    [Fact]
    public void CommandsPreserveConfigAndAvoidRemovalAndPartialIndexSuccess()
    {
        Assert.Contains("--error-on=any", AptUpdateLogic.Refresh);
        Assert.Contains("--force-confold", AptUpdateLogic.Upgrade); Assert.DoesNotContain("--force-confdef", AptUpdateLogic.Upgrade);
        Assert.Contains("--no-remove", AptUpdateLogic.Upgrade); Assert.DoesNotContain("full-upgrade", AptUpdateLogic.Upgrade);
        Assert.DoesNotContain("update", AptUpdateLogic.Probe.Replace("update-success-stamp", ""));
        Assert.StartsWith("wsl.exe --distribution 'a''b$(whoami)'", AptUpdateLogic.Manual("a'b$(whoami)"));
    }
}
