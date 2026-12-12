using BoosterAI;
using Xunit;

public class SetupCheckTests
{
    private static SetupStatus Installed(string version = "1.0") => new(WslState.Ok, [],
        [new("claude", "file", "/sample/bin/claude") { Version = version }], true, false);

    // On Windows a new view model first queries the WSL home and then runs its own explicit lifecycle check. Under load
    // that late check could land while a test's check runs and queue one more (#190), so start only after it finished.
    private static async Task StartChecks(MainViewModel vm)
    {
        await vm.InitTask.WaitAsync(TimeSpan.FromSeconds(60));
        vm.StartSetupChecks();
    }

    [Fact]
    public void ConstructorsAndPageOpeningDoNotEnableDetection()
    {
        var calls = 0;
        var vm = new MainViewModel(new AppConfig { Tabs = [] })
        {
            DetectSetupAsync = _ => { calls++; return Task.FromResult(Installed()); },
        };
        vm.SetupAgentsOpened();
        vm.SetupWindowActive();
        vm.CheckSetup();
        Assert.Equal(0, calls);
        Assert.False(vm.Setup.IsChecking);
        Assert.Equal(Loc.Get("agents.status.unknown"), vm.Setup.CheckNotice);
        Assert.All(vm.Setup.Agents, a => Assert.Equal(Loc.Get("agents.status.unknown.short"), a.StatusText));
    }

    [Fact]
    public async Task OpeningAndActivationShareTenMinuteCacheAndNeverOverlap()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var pending = new TaskCompletionSource<SetupStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var vm = new MainViewModel(new AppConfig { Tabs = [] })
        {
            SetupUtcNow = () => now,
            DetectSetupAsync = _ => { calls++; return pending.Task; },
        };
        await StartChecks(vm);
        Assert.True(vm.Setup.IsChecking);
        Assert.Equal(Loc.Get("agents.status.checking"), vm.Setup.CheckNotice);
        now = now.AddMinutes(1);
        vm.SetupAgentsOpened();
        vm.SetupWindowActive();
        Assert.Equal(1, calls);
        now = now.AddMinutes(10);
        pending.SetResult(Installed());
        await vm.SetupCheckTask;
        Assert.False(vm.Setup.IsChecking);

        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.SetupAgentsOpened();
        Assert.Equal(2, calls);
        pending.SetResult(Installed("2.0"));
        await vm.SetupCheckTask;
        now = now.AddMinutes(9).AddSeconds(59);
        vm.SetupWindowActive();
        Assert.Equal(2, calls);
        now = now.AddSeconds(1);
        vm.SetupWindowActive();
        await vm.SetupCheckTask;
        Assert.Equal(3, calls);
        Assert.Equal("2.0", vm.Setup.Agents.Single(a => a.Cli == "claude").VersionText);
    }

    [Fact]
    public async Task ExplicitCheckDuringRunningCheckRunsExactlyOneMoreAfterIt()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var config = new AppConfig { Tabs = [], WslDistro = "Sample-A" };
        var gate = new TaskCompletionSource<SetupStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var distros = new List<string>();
        var vm = new MainViewModel(config)
        {
            SetupUtcNow = () => now,
            DetectSetupAsync = d => { distros.Add(d); return distros.Count == 1 ? gate.Task : Task.FromResult(Installed("2.0")); },
        };
        await StartChecks(vm);
        vm.CheckSetup();
        vm.CheckSetup();
        vm.SetupWindowActive(); // throttled calls are not queued
        Assert.Single(distros);
        gate.SetResult(Installed("1.0"));
        await vm.SetupCheckTask;
        Assert.Equal(["Sample-A", "Sample-A"], distros);
        Assert.False(vm.Setup.IsChecking);
        Assert.Equal("2.0", vm.Setup.Agents.Single(a => a.Cli == "claude").VersionText);
    }

    [Fact]
    public async Task ThrottledCheckDuringRunningCheckIsNotQueued()
    {
        var gate = new TaskCompletionSource<SetupStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var vm = new MainViewModel(new AppConfig { Tabs = [] })
        {
            DetectSetupAsync = _ => { calls++; return gate.Task; },
        };
        await StartChecks(vm);
        vm.SetupAgentsOpened();
        gate.SetResult(Installed());
        await vm.SetupCheckTask;
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRefreshKeepsPreviousFactsAndRetriesAfterCache(bool throws)
    {
        var now = DateTime.UtcNow;
        var calls = 0;
        var vm = new MainViewModel(new AppConfig { Tabs = [] })
        {
            SetupUtcNow = () => now,
            DetectSetupAsync = _ => Task.FromResult(Installed()),
        };
        await StartChecks(vm);
        await vm.SetupCheckTask;
        var status = vm.Setup.Status;
        var agent = vm.Setup.Agents.Single(a => a.Cli == "claude");
        vm.Setup.SelectedAgent = agent;
        agent.Section = 1;
        vm.DetectSetupAsync = _ =>
        {
            calls++;
            return throws ? Task.FromException<SetupStatus>(new IOException("sample failure"))
                : Task.FromResult(SetupStatus.Empty);
        };
        now = now.AddMinutes(10);
        vm.SetupAgentsOpened();
        await vm.SetupCheckTask;
        Assert.Same(status, vm.Setup.Status);
        Assert.Same(agent, vm.Setup.SelectedAgent);
        Assert.True(agent.IsInstalled);
        Assert.Equal("1.0", agent.VersionText);
        Assert.Equal(1, agent.Section);
        Assert.False(vm.Setup.IsChecking);
        Assert.Equal(Loc.Get("agents.status.failed.previous"), vm.Setup.CheckNotice);
        Assert.Equal(Loc.Get("setup.summary.failed"), vm.Setup.WslInstallationStatus);
        Assert.Equal(Loc.Get("wsl.info.unknown"), vm.Setup.InstalledWslDistros);
        Assert.Equal(Loc.Get("setup.summary.failed"), vm.Setup.Summary);
        vm.SetupAgentsOpened();
        Assert.Equal(1, calls);
        vm.DetectSetupAsync = _ => { calls++; return Task.FromResult(Installed("2.0")); };
        now = now.AddMinutes(10);
        vm.SetupAgentsOpened();
        await vm.SetupCheckTask;
        Assert.Equal(2, calls);
        Assert.Equal("2.0", agent.VersionText);
        Assert.Equal("", vm.Setup.CheckNotice);
    }

    [Fact]
    public async Task ChangedDistributionDiscardsInflightResultAndBypassesOldCache()
    {
        var config = new AppConfig { Tabs = [], WslDistro = "Sample-A" };
        var first = new TaskCompletionSource<SetupStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<SetupStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var distros = new List<string>();
        var vm = new MainViewModel(config)
        {
            DetectSetupAsync = distro => { distros.Add(distro); return distro == "Sample-A" ? first.Task : second.Task; },
        };
        await StartChecks(vm);
        var initial = vm.SetupCheckTask;
        // Change the shared config directly to avoid querying a real WSL home in this scheduler test.
        config.WslDistro = "Sample-B";
        vm.SetupAgentsOpened();
        first.SetResult(Installed("old"));
        // The task covers the follow-up check too, so hold it open to observe the discarded first result.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (distros.Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(5);
        Assert.Equal(2, distros.Count);
        Assert.Equal(new[] { "Sample-A", "Sample-B" }, distros);
        Assert.False(vm.Setup.Status.Checked);
        Assert.True(vm.Setup.IsChecking);
        second.SetResult(Installed("new"));
        await initial;
        Assert.Equal("new", vm.Setup.Agents.Single(a => a.Cli == "claude").VersionText);
    }

    [Fact]
    public async Task StartupChecksOnceAndActivationsAMinuteApartAddNoCalls()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var calls = 0;
        var vm = new MainViewModel(new AppConfig { Tabs = [] })
        {
            SetupUtcNow = () => now,
            DetectSetupAsync = _ => { calls++; return Task.FromResult(Installed()); },
        };
        await StartChecks(vm);
        await vm.SetupCheckTask;
        Assert.Equal(1, calls);
        now = now.AddSeconds(60);
        vm.SetupWindowActive();
        now = now.AddSeconds(60);
        vm.SetupWindowActive();
        await vm.SetupCheckTask;
        Assert.Equal(1, calls);
        // After a long time the activation checks again; an explicit request always does.
        now = now.AddMinutes(10);
        vm.SetupWindowActive();
        await vm.SetupCheckTask;
        Assert.Equal(2, calls);
        vm.CheckSetup();
        await vm.SetupCheckTask;
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task OpeningTheAgentsTabAMinuteAfterACheckChecksButActivationDoesNot()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var calls = 0;
        var vm = new MainViewModel(new AppConfig { Tabs = [] })
        {
            SetupUtcNow = () => now,
            DetectSetupAsync = _ => { calls++; return Task.FromResult(Installed()); },
        };
        await StartChecks(vm);
        await vm.SetupCheckTask;
        now = now.AddSeconds(60);
        vm.SetupWindowActive();
        Assert.Equal(1, calls);
        vm.SetupAgentsOpened();
        await vm.SetupCheckTask;
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ChangingTheDistributionChecksTheNewOneOnce()
    {
        var distros = new List<string>();
        var vm = new MainViewModel(new AppConfig { Tabs = [], WslDistro = "Sample-A" })
        {
            DetectSetupAsync = d => { distros.Add(d); return Task.FromResult(Installed()); },
        };
        await StartChecks(vm);
        await vm.SetupCheckTask;
        vm.WslDistro = "Sample-B";
        await vm.InitTask.WaitAsync(TimeSpan.FromSeconds(60));
        await vm.SetupCheckTask;
        Assert.Equal(["Sample-A", "Sample-B"], distros);
    }

    [Fact]
    public async Task ExplicitPostInstallCheckBypassesFreshCache()
    {
        var calls = 0;
        var vm = new MainViewModel(new AppConfig { Tabs = [] })
        {
            DetectSetupAsync = _ => { calls++; return Task.FromResult(Installed()); },
        };
        await StartChecks(vm);
        await vm.SetupCheckTask;
        vm.SetupAgentsOpened();
        Assert.Equal(1, calls);
        vm.CheckSetup();
        await vm.SetupCheckTask;
        Assert.Equal(2, calls);
    }
    [Fact]
    public async Task FailureWithoutFactsShowsUnknownAndDoesNotLeakOtherDistributionFacts()
    {
        var config = new AppConfig { Tabs = [], WslDistro = "Sample-A" };
        var vm = new MainViewModel(config)
        {
            DetectSetupAsync = _ => Task.FromException<SetupStatus>(new IOException("sample failure")),
        };
        await StartChecks(vm);
        await vm.SetupCheckTask;
        Assert.Equal(Loc.Get("agents.status.failed"), vm.Setup.CheckNotice);
        Assert.All(vm.Setup.Agents, a => Assert.Equal(Loc.Get("agents.status.unknown.short"), a.StatusText));
        vm.DetectSetupAsync = _ => Task.FromResult(Installed());
        vm.CheckSetup();
        await vm.SetupCheckTask;
        Assert.True(vm.Setup.Status.Checked);
        config.WslDistro = "Sample-B";
        vm.DetectSetupAsync = _ => Task.FromException<SetupStatus>(new IOException("sample failure"));
        vm.SetupAgentsOpened();
        await vm.SetupCheckTask;
        Assert.False(vm.Setup.Status.Checked);
        Assert.Equal(Loc.Get("agents.status.failed"), vm.Setup.CheckNotice);
        Assert.All(vm.Setup.Agents, a => Assert.False(a.IsInstalled));
    }
}
