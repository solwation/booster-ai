using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class WslUpdateTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
    private const string Stable = "{\"tag_name\":\"2.6.1\",\"draft\":false,\"prerelease\":false}";
    private static WslCommandResult Result(string text = "WSL version: 2.5.0.0", int code = 0, bool started = true, bool timeout = false) =>
        new(started, timeout, code, text, TimeSpan.FromSeconds(1));

    private sealed class Steps : IWslUpdateSteps
    {
        public bool Supported { get; set; } = true;
        public List<string> Calls { get; } = [];
        public int Fetches;
        public Func<string[], CancellationToken, Task<WslCommandResult>> Command = (_, _) => Task.FromResult(Result());
        public Func<CancellationToken, Task<string>> Network = _ => Task.FromResult(Stable);
        public Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation)
        {
            Calls.Add(string.Join(' ', args));
            return Command(args, cancellation);
        }
        public Task<string> LatestAsync(CancellationToken cancellation) { Fetches++; return Network(cancellation); }
    }

    [Theory]
    [InlineData("WSL-version: 2.6.1.0\nKernelversion: 6.6.87.2", "2.6.1.0")]
    [InlineData("\uFEFFW\0S\0L\0 version: 2.6.1.0\r\nKernel: 6.6.87.2", "2.6.1.0")]
    [InlineData("WSL version: 2.6.1\nWindows version: 10.0.19045.0", "2.6.1.0")]
    [InlineData("WSL is not installed\nWindows version: 10.0.19045.0", null)]
    [InlineData("Invalid command line option: --version", null)]
    public void ReadsOnlyTheFirstVersionLine(string text, string? expected) =>
        Assert.Equal(expected, WslUpdateLogic.Installed(text)?.ToString());

    [Theory]
    [InlineData("{\"tag_name\":\"2.7.0\",\"draft\":false,\"prerelease\":true}")]
    [InlineData("{\"tag_name\":\"2.7.0\",\"draft\":true,\"prerelease\":false}")]
    [InlineData("{\"tag_name\":\"2.7.0-pre.1\",\"draft\":false,\"prerelease\":false}")]
    [InlineData("{\"tag_name\":\"2.7.0\"}")]
    public void DoesNotOfferDraftsPrereleasesOrUnrecognizedResponses(string json) => Assert.Null(WslUpdateLogic.Stable(json));

    [Theory]
    [InlineData(0, "BOOSTER_WSL_RESTART_REQUIRED", true)]
    [InlineData(3010, "BOOSTER_WSL_RESTART_REQUIRED", false)]
    [InlineData(0, "No restart required for WSL.", false)]
    public async Task WindowsRebootIsNeverOfferedAsWslRestart(int exit, string output, bool offer)
    {
        var cfg = new AppConfig();
        var steps = new Steps();
        using var vm = new WslUpdateViewModel(cfg, () => { }, steps, () => Now);
        var offers = 0;
        vm.RestartRequired += () => offers++;
        await vm.CheckAsync();
        steps.Command = (args, _) => Task.FromResult(args[0] == "--update" ? Result(output, exit) : Result("WSL version: 2.6.1.0"));
        await vm.UpdateAsync(true);
        Assert.Equal(offer ? 1 : 0, offers);
        if (exit == 3010) Assert.Contains("Windows", vm.Text);
    }

    [Fact]
    public async Task DailyCacheSurvivesRestartsAndLaterSuppressesOffer()
    {
        var cfg = new AppConfig();
        var steps = new Steps();
        var now = Now;
        var saves = 0;
        using (var vm = new WslUpdateViewModel(cfg, () => saves++, steps, () => now))
        {
            await vm.CheckAsync();
            Assert.True(vm.IsVisible);
            Assert.True(vm.CanUpdate);
            Assert.Single(steps.Calls);
            vm.Later();
            Assert.False(vm.IsVisible);
        }
        // Round-trip the persisted configuration, rather than sharing the old model's transient fields.
        cfg = ConfigStore.Copy(cfg);
        using var restarted = new WslUpdateViewModel(cfg, () => saves++, steps, () => now);
        now += TimeSpan.FromHours(23);
        await restarted.CheckAsync();
        Assert.False(restarted.IsVisible);
        Assert.Single(steps.Calls);
        now += TimeSpan.FromHours(1);
        await restarted.CheckAsync();
        Assert.True(restarted.CanUpdate);
        Assert.Equal(2, steps.Fetches);
        Assert.Equal(2, steps.Calls.Count);
        Assert.True(saves >= 5);
    }

    [Fact]
    public async Task CachedOfferReturnsWithoutAnotherNetworkOrProcessCall()
    {
        var cfg = new AppConfig();
        var steps = new Steps();
        using (var vm = new WslUpdateViewModel(cfg, () => { }, steps, () => Now)) await vm.CheckAsync();
        using var next = new WslUpdateViewModel(ConfigStore.Copy(cfg), () => { }, steps, () => Now);
        await next.CheckAsync();
        Assert.True(next.CanUpdate);
        Assert.Single(steps.Calls);
        Assert.Equal(1, steps.Fetches);
    }

    [Fact]
    public async Task DecliningNeverStartsUpdater()
    {
        var steps = new Steps();
        using var vm = new WslUpdateViewModel(new(), () => { }, steps, () => Now);
        await vm.CheckAsync();
        await vm.UpdateAsync(false);
        Assert.Equal(new[] { "--version" }, steps.Calls);
        Assert.True(vm.CanUpdate);
    }

    [Theory]
    [InlineData("2.6.1.0", 0, false)]
    [InlineData("2.6.1.0", 3010, false)]
    [InlineData("2.5.0.0", 0, true)]
    [InlineData("2.6.1.0", 5, true)]
    public async Task ConfirmsOutcomeFromExitAndActualInstalledVersion(string version, int exit, bool failed)
    {
        var cfg = new AppConfig();
        var steps = new Steps();
        using var vm = new WslUpdateViewModel(cfg, () => { }, steps, () => Now);
        await vm.CheckAsync();
        steps.Command = (args, _) => Task.FromResult(args[0] == "--update" ? Result("Update result", exit) : Result("WSL version: " + version));
        await vm.UpdateAsync(true);
        Assert.Equal(new[] { "--version", "--update --web-download", "--version" }, steps.Calls);
        Assert.Equal(failed, vm.Failed);
        Assert.False(vm.IsBusy);
        Assert.False(vm.CanUpdate);
        Assert.True(vm.IsVisible);
        if (!failed) Assert.Equal(version, cfg.WslUpdateInstalled);
    }

    [Fact]
    public async Task AppInstallationBlocksWslEvenAfterAnEarlierConfirmation()
    {
        var steps = new Steps();
        using var vm = new WslUpdateViewModel(new(), () => { }, steps, () => Now);
        await vm.CheckAsync();
        vm.MayInstall = () => false;
        await vm.UpdateAsync(true);
        Assert.Equal(new[] { "--version" }, steps.Calls);
        Assert.True(vm.CanUpdate);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task TimeoutDoesNotClaimSuccessEvenWhenVersionWasApplied()
    {
        var steps = new Steps();
        using var vm = new WslUpdateViewModel(new(), () => { }, steps, () => Now);
        await vm.CheckAsync();
        steps.Command = (args, _) => Task.FromResult(args[0] == "--update" ? Result(timeout: true) : Result("WSL version: 2.6.1.0"));
        await vm.UpdateAsync(true);
        Assert.True(vm.Failed);
        Assert.Equal(Loc.Get("wslUpdate.timeout"), vm.Text);
        Assert.Equal(vm.Text, vm.Progress.Phase);
    }

    [Fact]
    public async Task NetworkFailureIsNotCurrentAndHasDailyBackoff()
    {
        var cfg = new AppConfig();
        var steps = new Steps { Network = _ => throw new HttpRequestException("offline") };
        using var vm = new WslUpdateViewModel(cfg, () => { }, steps, () => Now);
        await vm.CheckAsync();
        Assert.True(vm.Failed);
        Assert.Null(cfg.WslUpdateLatest);
        Assert.Null(cfg.WslUpdateInstalled);
        await vm.CheckAsync();
        Assert.Single(steps.Calls);
        Assert.Equal(1, steps.Fetches);
    }

    [Theory]
    [InlineData(false, false, 0, "")]
    [InlineData(true, true, 0, "")]
    [InlineData(true, false, 1, "not installed")]
    [InlineData(true, false, 0, "unknown command")]
    public async Task MissingOldOrUnresponsiveWslNeverFetchesOrUpdates(bool started, bool timeout, int exit, string output)
    {
        var steps = new Steps { Command = (_, _) => Task.FromResult(Result(output, exit, started, timeout)) };
        using var vm = new WslUpdateViewModel(new(), () => { }, steps, () => Now);
        await vm.CheckAsync();
        Assert.True(vm.Failed);
        Assert.Equal(0, steps.Fetches);
        await vm.UpdateAsync(true);
        Assert.Single(steps.Calls);
    }

    [Theory]
    [InlineData("2.6.1.0")]
    [InlineData("2.7.0.0")]
    [InlineData("2.6.1.1")]
    public async Task CurrentAndNewerVersionsShowNoOffer(string version)
    {
        var steps = new Steps { Command = (_, _) => Task.FromResult(Result("WSL version: " + version)) };
        using var vm = new WslUpdateViewModel(new(), () => { }, steps, () => Now);
        await vm.CheckAsync();
        Assert.False(vm.IsVisible);
        Assert.False(vm.CanUpdate);
    }

    [Fact]
    public async Task OtherPlatformsPerformNoProcessOrNetworkWork()
    {
        var steps = new Steps { Supported = false };
        using var vm = new WslUpdateViewModel(new(), () => { }, steps);
        await vm.CheckAsync();
        await vm.UpdateAsync(true);
        Assert.Empty(steps.Calls);
        Assert.Equal(0, steps.Fetches);
    }

    [Fact]
    public async Task ConcurrentChecksAreCoalescedAndDisposalCancelsPendingWork()
    {
        var entered = new TaskCompletionSource();
        var steps = new Steps { Command = async (_, ct) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, ct); return Result(); } };
        var vm = new WslUpdateViewModel(new(), () => { }, steps);
        var check = vm.CheckAsync();
        await entered.Task;
        await vm.CheckAsync();
        vm.Dispose();
        await check;
        Assert.Single(steps.Calls);
        Assert.False(vm.IsVisible);
    }

    [Fact]
    public void BackwardClockPermitsRecovery() => Assert.True(WslUpdateLogic.Due(Now + TimeSpan.FromDays(2), Now));
}
