using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#389: a quick WSL check before WSL tabs start; when WSL does not answer, nothing starts and a banner offers the way out.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class WslHealthTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-wslhealth-" + Guid.NewGuid().ToString("N"));
    private readonly string _id = Guid.NewGuid().ToString("N");
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    public WslHealthTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose() => TestFolder.Delete(_root);

    private static WslCommandResult Finished(int code, string output = "") => new(true, false, code, output, Second);

    private sealed class SlowProc(ManualResetEventSlim gate) : ProcFiles
    {
        public override string ReadAllText(string path)
        {
            gate.Wait(TimeSpan.FromSeconds(10));
            return "";
        }

        public override bool Exists(string path) => false;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStalledPollChecksOnceAndIgnoresLateFailures(bool recovered)
    {
        using var gate = new ManualResetEventSlim();
        using var vm = Vm("Atlas", Down);
        var now = DateTime.UtcNow;
        vm.PollClock = () => now;
        vm.PollProcFiles = new SlowProc(gate);
        vm.WatchTabLogs = false;
        var row = vm.Tabs[0];
        var session = new TabSession(Path.Combine(_root, "sessions"), now);
        row.Session = session;
        row.Track = session.NewTrack()!;
        row.LaunchedAt = now;
        File.WriteAllText(Path.Combine(session.Directory, row.Track.Id + ".log"), "1 start pid=42 starttime=2\n2 cli-start\n");
        var result = new TaskCompletionSource<WslProbeOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        vm.RunWslWork = _ => { calls++; return result.Task; };
        try
        {
            vm.Poll();
            vm.Poll();
            Assert.Equal(0, calls);
            now += WslHealth.ProbeLimit;
            vm.Poll();
            now = now.AddMinutes(2);
            vm.Poll();
            Assert.Equal(1, calls);
            Assert.False(vm.IsStarting);
            if (recovered) { gate.Set(); await vm.PollTask; }
            result.SetResult(Down("Ubuntu"));
            await vm.RuntimeCheck;
            Assert.Equal(!recovered, vm.WslDown.IsVisible);
            if (recovered) return;
            Assert.True(vm.WslDown.IsRuntimeCheck);
            Assert.Equal("diag", vm.WslDown.Diagnostics);
            vm.RunWslWork = _ => Task.FromResult(WslProbeOutcome.Answered("Ubuntu", Second));
            vm.WslDown.Retry();
            await vm.RuntimeCheck;
            Assert.False(vm.WslDown.IsVisible);
            Assert.Same(session, row.Session);
        }
        finally
        {
            gate.Set();
            result.TrySetResult(Down("Ubuntu"));
            await vm.PollTask;
            await vm.RuntimeCheck;
        }
    }

    [Fact]
    public void ExitZeroIsAnAnswer()
    {
        var outcome = WslHealth.Classify(Finished(0), "Ubuntu");
        Assert.Equal(WslProbeKind.Ok, outcome.Kind);
        Assert.True(outcome.Ok);
    }

    [Fact]
    public void RunningPastTheLimitIsATimeout()
    {
        var outcome = WslHealth.Classify(new(true, true, -1, "", TimeSpan.FromSeconds(20)), "Ubuntu");
        Assert.Equal(WslProbeKind.Timeout, outcome.Kind);
        Assert.False(outcome.Ok);
        Assert.Equal(Loc.Format("wslDown.cause.timeout", WslHealth.Seconds(TimeSpan.FromSeconds(20))), outcome.Cause);
    }

    [Fact]
    public void AWslExeThatCannotStartIsNotFound()
    {
        Assert.Equal(WslProbeKind.NotFound, WslHealth.Classify(new(false, false, -1, "", TimeSpan.Zero), "Ubuntu").Kind);
    }

    [Fact]
    public void AnErrorKeepsTheErrorCodeWslPrinted()
    {
        var output = "Catastrophic failure\r\nError code: Wsl/Service/E_UNEXPECTED\r\n";
        var outcome = WslHealth.Classify(Finished(-1, output), "Ubuntu");
        Assert.Equal(WslProbeKind.Error, outcome.Kind);
        Assert.Equal("Wsl/Service/E_UNEXPECTED", outcome.Code);
        Assert.Contains("Wsl/Service/E_UNEXPECTED", outcome.Cause);
    }

    [Fact]
    public void ASwedishErrorLineAndUtf16NulsAreRead()
    {
        var output = string.Join("\0", "Felkod: Wsl/Service/0x8007274c".ToCharArray()) + "\0";
        Assert.Equal("Wsl/Service/0x8007274c", WslHealth.Classify(Finished(1, output), "Ubuntu").Code);
    }

    [Fact]
    public void WithoutACodeTheExitCodeIsShownInHex()
    {
        var outcome = WslHealth.Classify(Finished(-1, "something went wrong"), "Ubuntu");
        Assert.Equal(WslProbeKind.Error, outcome.Kind);
        Assert.Null(outcome.Code);
        Assert.Contains("0xFFFFFFFF", outcome.Cause);
    }

    [Fact]
    public void AMissingDistributionIsNamed()
    {
        var output = "There is no distribution with the supplied name.\r\nError code: Wsl/Service/WSL_E_DISTRO_NOT_FOUND";
        var outcome = WslHealth.Classify(Finished(-1, output), "Atlasix");
        Assert.Equal(WslProbeKind.DistroMissing, outcome.Kind);
        Assert.Contains("Atlasix", outcome.Cause);
    }

    [Fact]
    public void TheReportHasTheCheckEachCommandAndTheTimes()
    {
        var probe = new WslProbeOutcome(WslProbeKind.Timeout, "Ubuntu", TimeSpan.FromSeconds(20));
        var report = WslHealth.Report(probe,
        [
            ("wsl --status", new WslCommandResult(true, true, -1, "", TimeSpan.FromSeconds(5))),
            ("wsl -l -v", Finished(0, "  NAME STATE VERSION\r\n* Ubuntu Stopped 2\r\n")),
        ], new DateTime(2026, 12, 6, 10, 0, 0));
        Assert.Contains("2026-12-06 10:00:00", report);
        Assert.Contains("wsl.exe -d Ubuntu --exec /bin/sh -c exit 0", report);
        Assert.Contains(probe.Cause, report);
        Assert.Contains("$ wsl --status (" + Loc.Format("wslDown.report.timedOut", WslHealth.Seconds(TimeSpan.FromSeconds(5))) + ")", report);
        Assert.Contains("$ wsl -l -v (" + Loc.Format("wslDown.report.exit", "0", WslHealth.Seconds(Second)) + ")", report);
        Assert.Contains("* Ubuntu Stopped 2", report);
        Assert.DoesNotContain("\r", report);
    }

    private MainViewModel Vm(string name, Func<string, WslProbeOutcome> probe) => new(new AppConfig
    {
        Notifications = false, WslDistro = "Ubuntu",
        Tabs = [new() { Name = name, Directory = "~/atlas", Llm = "claude", Enabled = true }],
    })
    {
        ProbeWsl = probe,
        RunWslWork = work => Task.FromResult(work()),
        ShutdownWsl = () => throw new InvalidOperationException("not expected"),
    };

    private static WslProbeOutcome Down(string distro) => new WslProbeOutcome(WslProbeKind.Timeout, distro, TimeSpan.FromSeconds(20)) { Diagnostics = "diag" };

    [Fact]
    public async Task StartAllBlockedByWslStartsNoTabAndShowsTheBanner()
    {
        var name = "atlas-" + _id;
        var checkedOn = new List<string>();
        var caller = Environment.CurrentManagedThreadId;
        int? probeThread = null;
        var vm = Vm(name, d => { checkedOn.Add(d); probeThread = Environment.CurrentManagedThreadId; return Down(d); });

        Assert.False(await vm.LaunchAsync());

        Assert.Equal(["Ubuntu"], checkedOn);
        Assert.NotEqual(caller, probeThread); // The check runs in Start all's blocking part, off the caller's thread (#383).
        Assert.Empty(TestTerminal.For(name));
        Assert.False(vm.Tabs[0].IsAlive);
        Assert.False(vm.IsStarting);
        Assert.True(vm.WslDown.IsVisible);
        Assert.False(vm.Error.IsVisible);
        Assert.Equal("diag", vm.WslDown.Diagnostics);
        Assert.Equal(Loc.Format("wslDown.text", Down("Ubuntu").Cause), vm.WslDown.Text);
        Assert.Equal(PrimaryBanner.WslDown, vm.PrimaryBanner);
    }

    [Fact]
    public void StartingOneTabBlockedByWslStartsNothing()
    {
        var name = "boreal-" + _id;
        var vm = Vm(name, Down);

        vm.StartTab(vm.Tabs[0]);

        Assert.Empty(TestTerminal.For(name));
        Assert.False(vm.Tabs[0].IsAlive);
        Assert.True(vm.WslDown.IsVisible);
        Assert.False(vm.IsStarting);
    }

    [Fact]
    public async Task OneTabWaitsForTheCheckWithTheProgressShown()
    {
        var name = "cirrus-" + _id;
        var gate = new TaskCompletionSource();
        var vm = Vm(name, d => WslProbeOutcome.Answered(d, Second));
        vm.RunWslWork = work => Task.Run(async () => { await gate.Task; return work(); });
        var changed = new TaskCompletionSource();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.IsStarting) && !vm.IsStarting) changed.TrySetResult(); };

        vm.StartTab(vm.Tabs[0]);

        Assert.True(vm.IsStarting);
        Assert.False(vm.CanLaunch);
        Assert.Empty(TestTerminal.For(name));
        gate.SetResult();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 100 && TestTerminal.For(name).Count == 0; i++) await Task.Delay(20);
        Assert.Single(TestTerminal.For(name));
    }

    [Fact]
    public async Task WhenWslAnswersAgainTryAgainStartsTheTabs()
    {
        var name = "delta-" + _id;
        var up = false;
        var vm = Vm(name, d => up ? WslProbeOutcome.Answered(d, Second) : Down(d));
        Assert.False(await vm.LaunchAsync());
        Assert.Empty(TestTerminal.For(name));

        up = true;
        vm.WslDown.Retry();
        for (var i = 0; i < 100 && TestTerminal.For(name).Count == 0; i++) await Task.Delay(20);

        Assert.Single(TestTerminal.For(name));
        Assert.False(vm.WslDown.IsVisible);
    }

    [Fact]
    public async Task RestartWslNeedsTheConfirmationThenChecksAgainAndAllowsStarts()
    {
        var name = "atlas-r-" + _id;
        var up = false;
        var shutdowns = 0;
        var vm = Vm(name, d => up ? WslProbeOutcome.Answered(d, Second) : Down(d));
        vm.ShutdownWsl = () => { shutdowns++; up = true; return ""; };
        Assert.False(await vm.LaunchAsync());

        await vm.RestartWslAsync(confirmed: false);
        Assert.Equal(0, shutdowns);
        Assert.True(vm.WslDown.IsVisible);

        await vm.RestartWslAsync(confirmed: true);
        Assert.Equal(1, shutdowns);
        Assert.False(vm.WslDown.IsVisible);
        Assert.Equal(Loc.Get("wslDown.recovered"), vm.Status);
        Assert.Empty(TestTerminal.For(name)); // The restart itself starts nothing.

        Assert.True(await vm.LaunchAsync());
        Assert.Single(TestTerminal.For(name));
    }

    [Fact]
    public async Task ARestartThatDoesNotHelpShowsTheNewCause()
    {
        var name = "boreal-r-" + _id;
        var vm = Vm(name, d => new WslProbeOutcome(WslProbeKind.Error, d, Second, -1, "Wsl/Service/E_FAIL"));
        vm.ShutdownWsl = () => "";
        Assert.False(await vm.LaunchAsync());

        await vm.RestartWslAsync(confirmed: true);

        Assert.True(vm.WslDown.IsVisible);
        Assert.False(vm.WslDown.IsRestarting);
        Assert.Contains("Wsl/Service/E_FAIL", vm.WslDown.Text);
        Assert.Empty(TestTerminal.For(name));
    }

    [Fact]
    public async Task AFailedShutdownIsTheNewCause()
    {
        var name = "delta-s-" + _id;
        var vm = Vm(name, Down);
        vm.ShutdownWsl = () => "exit 1";
        Assert.False(await vm.LaunchAsync());

        await vm.RestartWslAsync(confirmed: true);

        Assert.True(vm.WslDown.IsVisible);
        Assert.False(vm.IsStarting);
        Assert.Equal(Loc.Format("wslDown.text", Loc.Format("wslDown.shutdownFailed", "exit 1")), vm.WslDown.Text);
    }

    [Fact]
    public async Task WithoutACheckStartsAreUnchanged()
    {
        var name = "cirrus-n-" + _id;
        var vm = new MainViewModel(new AppConfig { Notifications = false, Tabs = [new() { Name = name, Directory = "~/atlas", Llm = "claude", Enabled = true }] });
        Assert.Null(vm.ProbeWsl); // The test assembly turns the real check off; Linux never has one.
        Assert.True(await vm.LaunchAsync());
        Assert.Single(TestTerminal.For(name));
        Assert.False(vm.WslDown.IsVisible);
    }
}
