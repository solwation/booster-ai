using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The combined WSL/Linux package update prompt (#467): what it lists, the order it runs in and its shared outcome.</summary>
public sealed class SystemUpdateTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);

    private sealed class Steps : IWslUpdateSteps
    {
        public bool Supported { get; set; } = true;
        public List<string> Calls { get; } = [];
        public List<string> Headings { get; } = [];
        public List<string> Texts { get; } = [];
        public SystemUpdateViewModel? Vm;
        public WslCommandResult Wsl = Ok("Installing Windows Subsystem for Linux");
        public WslCommandResult Upgrade = Ok("Setting up sample (2.0) ...");
        public WslCommandResult Refresh = Ok("Reading package lists... Done");
        public Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation)
        {
            Headings.Add(Vm?.Heading ?? "");
            Texts.Add(Vm?.Text ?? "");
            var name = args[0] == "--update" ? "wsl-update" : args[0] == "--version" ? "wsl-version"
                : args[^1] == AptUpdateLogic.Refresh ? "apt-refresh" : args[^1] == AptUpdateLogic.Upgrade ? "apt-upgrade" : "other";
            Calls.Add(name);
            return Task.FromResult(name switch
            {
                "wsl-update" => Wsl,
                "wsl-version" => Ok("WSL version: 2.6.1.0"),
                "apt-refresh" => Refresh,
                "apt-upgrade" => Upgrade,
                _ => throw new InvalidOperationException("unexpected command " + string.Join(' ', args)),
            });
        }
        public Task<string> LatestAsync(CancellationToken cancellation) => throw new InvalidOperationException("no check is due");
    }

    private static WslCommandResult Ok(string output) => new(true, false, 0, output, TimeSpan.Zero);
    private static WslCommandResult Fail(string output) => new(true, false, 1, output, TimeSpan.Zero);

    /// <summary>Saved daily results, so restoring the offers runs no command.</summary>
    private static AppConfig Config(bool wsl, bool apt) => new()
    {
        WslDistro = "Ubuntu",
        LastWslUpdateCheck = Now.AddHours(-1), WslUpdateInstalled = "2.5.0.0", WslUpdateLatest = wsl ? "2.6.1.0" : "2.5.0.0",
        AptDistro = "Ubuntu", LastAptCheck = Now.AddHours(-1), AptRefreshed = Now.AddHours(-1),
        AptStatus = apt ? "available" : "current", AptCount = 12,
    };

    private static async Task<(SystemUpdateViewModel Vm, Steps Steps, AppConfig Cfg)> Restore(bool wsl, bool apt)
    {
        var cfg = Config(wsl, apt);
        var steps = new Steps();
        var vm = new SystemUpdateViewModel(cfg, () => { }, steps, () => Now);
        steps.Vm = vm;
        await vm.Wsl.CheckAsync();
        await vm.Apt.CheckAsync();
        Assert.Empty(steps.Calls);
        return (vm, steps, cfg);
    }

    private static string WslLine => Loc.Format("wslUpdate.offer", "2.5.0.0", "2.6.1.0");
    private static string AptLine => Loc.Format("apt.offer", "Ubuntu", Loc.FormatCount("apt.packages", 12));

    [Fact]
    public async Task OnlyWslListsAndRunsTheRuntimeUpdate()
    {
        var (vm, steps, _) = await Restore(wsl: true, apt: false);
        using var _ = vm;
        Assert.True(vm.IsVisible); Assert.True(vm.CanUpdate);
        Assert.Equal(Loc.Get("systemUpdate.heading"), vm.Heading);
        Assert.Equal("• " + WslLine, vm.Text);
        Assert.Equal(Loc.Get("update.later"), vm.DismissText);
        var plan = vm.Plan();
        Assert.Equal(new SystemUpdatePlan(true, null), plan);
        await vm.UpdateAsync(true, plan);
        Assert.Equal(["wsl-update", "wsl-version"], steps.Calls);
        Assert.All(steps.Headings, h => Assert.Equal("", h)); // one part needs no step count
        Assert.Equal(Loc.Get("wslUpdate.done"), vm.Text);
        Assert.False(vm.Failed); Assert.False(vm.CanUpdate); Assert.False(vm.IsBusy); Assert.False(vm.ShowManual);
        Assert.Equal(Loc.Get("update.close"), vm.DismissText);
    }

    [Fact]
    public async Task OnlyPackagesListsAndRunsThePackageUpdate()
    {
        var (vm, steps, cfg) = await Restore(wsl: false, apt: true);
        using var _ = vm;
        Assert.Equal("• " + AptLine, vm.Text);
        var plan = vm.Plan();
        Assert.Equal(new SystemUpdatePlan(false, "Ubuntu"), plan);
        await vm.UpdateAsync(true, plan);
        Assert.Equal(["apt-refresh", "apt-upgrade"], steps.Calls);
        Assert.Equal(Loc.Format("apt.done", "Ubuntu"), vm.Text);
        Assert.False(vm.Failed); Assert.Equal(Now, cfg.AptRefreshed);
    }

    [Fact]
    public async Task BothRunInOneSequenceWithSharedProgressAndOneRestartOffer()
    {
        var (vm, steps, _) = await Restore(wsl: true, apt: true);
        using var _ = vm;
        Assert.Equal("• " + WslLine + "\n• " + AptLine, vm.Text);
        steps.Wsl = Ok("Installing\nBOOSTER_WSL_RESTART_REQUIRED");
        steps.Upgrade = Ok("Setting up sample (2.0) ...\nBOOSTER_REBOOT_REQUIRED");
        var restarts = new List<(string Distro, bool Busy)>();
        vm.RestartRequired += d => restarts.Add((d, vm.IsBusy));
        var plan = vm.Plan();
        Assert.Equal(2, plan.Count);
        await vm.UpdateAsync(true, plan);
        // WSL first, then the packages that run inside it.
        Assert.Equal(["wsl-update", "wsl-version", "apt-refresh", "apt-upgrade"], steps.Calls);
        Assert.Equal([Loc.Format("systemUpdate.step", 1, 2), Loc.Format("systemUpdate.step", 1, 2),
            Loc.Format("systemUpdate.step", 2, 2), Loc.Format("systemUpdate.step", 2, 2)], steps.Headings);
        // The running phase is shown once, by the progress; the text only keeps the finished WSL step.
        Assert.Equal(["", "", Loc.Get("wslUpdate.done"), Loc.Get("wslUpdate.done")], steps.Texts);
        Assert.Equal(Loc.Get("wslUpdate.done") + "\n" + Loc.Format("apt.reboot", "Ubuntu"), vm.Text);
        Assert.Equal("", vm.Progress.Phase); // the outcome is not repeated as the output label
        Assert.Equal("", vm.Heading); Assert.False(vm.Failed);
        vm.Progress.Flush();
        Assert.Contains("Installing", vm.Progress.Output); // the package step kept the runtime's output
        Assert.Contains("Setting up sample", vm.Progress.Output);
        Assert.Equal([("Ubuntu", false)], restarts); // offered once, after the whole run
    }

    [Fact]
    public async Task AFailedRuntimeUpdateStillUpdatesPackagesAndShowsItsManualHelp()
    {
        var (vm, steps, _) = await Restore(wsl: true, apt: true);
        using var _ = vm;
        steps.Wsl = Fail("The requested operation requires elevation.");
        await vm.UpdateAsync(true, vm.Plan());
        Assert.Equal(["wsl-update", "wsl-version", "apt-refresh", "apt-upgrade"], steps.Calls);
        Assert.True(vm.Failed);
        Assert.Equal(Loc.Get("wslUpdate.failed"), vm.FailureText);
        Assert.Equal(Loc.Format("apt.done", "Ubuntu"), vm.Text);
        Assert.Equal(WslUpdateLogic.UpdateCommand, vm.ManualCommand);
        Assert.True(vm.ShowManual); Assert.True(vm.ShowHelp);
        Assert.Contains("requires elevation", vm.Details);
    }

    [Fact]
    public async Task AFailedPackageUpdateShowsItsCommandButNoWslHelp()
    {
        var (vm, steps, _) = await Restore(wsl: true, apt: true);
        using var _ = vm;
        steps.Upgrade = Fail("E: Could not get lock /var/lib/dpkg/lock-frontend");
        await vm.UpdateAsync(true, vm.Plan());
        Assert.True(vm.Failed);
        Assert.Equal(Loc.Format("apt.failed", "Ubuntu"), vm.FailureText);
        Assert.Equal(Loc.Get("wslUpdate.done"), vm.Text);
        Assert.Equal(AptUpdateLogic.Manual("Ubuntu"), vm.ManualCommand);
        Assert.False(vm.ShowHelp);
        Assert.Contains("lock-frontend", vm.Details);
    }

    [Fact]
    public async Task UnconfirmedOrChangedPlansRunNothingBeyondWhatWasApproved()
    {
        var (vm, steps, cfg) = await Restore(wsl: true, apt: true);
        using var _ = vm;
        var plan = vm.Plan();
        await vm.UpdateAsync(false, plan);
        Assert.Empty(steps.Calls); Assert.True(vm.CanUpdate);
        // A confirmation for WSL alone never adds the packages offered meanwhile, and a changed distribution is not approved.
        await vm.UpdateAsync(true, plan with { AptDistro = null });
        Assert.Equal(["wsl-update", "wsl-version"], steps.Calls);
        cfg.WslDistro = "Debian"; vm.DistroChanged();
        await vm.UpdateAsync(true, plan);
        Assert.Equal(["wsl-update", "wsl-version"], steps.Calls);
    }

    [Fact]
    public async Task LaterPausesEveryListedPartAndHidesThePrompt()
    {
        var (vm, steps, cfg) = await Restore(wsl: true, apt: true);
        using var _ = vm;
        vm.Later();
        Assert.False(vm.IsVisible);
        Assert.Equal(Now, cfg.WslUpdateLater); Assert.Equal(Now, cfg.AptLater);
        await vm.Wsl.CheckAsync(); await vm.Apt.CheckAsync();
        Assert.False(vm.IsVisible); Assert.Empty(steps.Calls);
    }

    [Fact]
    public async Task ACheckFailureBesideAnOfferIsShownAsAnErrorUnderTheList()
    {
        var cfg = Config(wsl: false, apt: true);
        cfg.LastWslUpdateCheck = null; // due: the check runs and fails
        var steps = new FailingCheck();
        using var vm = new SystemUpdateViewModel(cfg, () => { }, steps, () => Now);
        await vm.Wsl.CheckAsync(); await vm.Apt.CheckAsync();
        Assert.Equal(Loc.Get("systemUpdate.heading"), vm.Heading);
        Assert.Equal("• " + AptLine, vm.Text);
        Assert.Equal(Loc.Get("wslUpdate.unknown"), vm.FailureText);
        Assert.True(vm.CanUpdate); Assert.True(vm.ShowHelp);
        Assert.Equal(new SystemUpdatePlan(false, "Ubuntu"), vm.Plan());
    }

    private sealed class FailingCheck : IWslUpdateSteps
    {
        public bool Supported => true;
        public Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation) =>
            Task.FromResult(new WslCommandResult(false, false, -1, "", TimeSpan.Zero));
        public Task<string> LatestAsync(CancellationToken cancellation) => throw new InvalidOperationException();
    }

    [Fact]
    public void ExitWaitsForTheWholeRunWithOneNotice()
    {
        using var vm = new SystemUpdateViewModel(Config(true, true), () => { }, new Steps(), () => Now);
        vm.ShowFake("updating", "available");
        Assert.True(vm.IsBusy);
        Assert.Equal(Loc.Format("systemUpdate.step", 1, 2), vm.Heading);
        Assert.Equal("", vm.Text);
        Assert.Equal(Loc.Get("wslUpdate.updating"), vm.Progress.Phase);
        Assert.True(vm.DeferExit());
        Assert.Equal(Loc.Get("systemUpdate.closeBlocked"), vm.Heading);
    }
}
