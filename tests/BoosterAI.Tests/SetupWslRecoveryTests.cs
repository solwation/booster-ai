using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>Startup/setup WSL recovery (#549); every command and shutdown is injected.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class SetupWslRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-setup-wsl-" + Guid.NewGuid().ToString("N"));
    public SetupWslRecoveryTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }
    public void Dispose() => TestFolder.Delete(_root);
    private static WslCommandResult Done(string output = "", int exitCode = 0) => new(true, false, exitCode, output, TimeSpan.FromSeconds(1));
    private static WslCommandResult Timeout() => new(true, true, -1, "", TimeSpan.FromSeconds(15));
    private static SetupStatus Down(string distro) => new(WslState.Unknown, [], [], false, false)
    {
        WslProblem = new(WslProbeKind.Timeout, distro, TimeSpan.FromSeconds(15)) { Diagnostics = "sample diagnostics" },
    };
    private static SetupStatus Healthy() => new(WslState.Ok, ["Ubuntu"], [new("claude", "file", "/sample/claude")], true, false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedDistributionListHasRecoveryAndDiagnosticsInsteadOfInstall(bool timeout)
    {
        var calls = new List<string>();
        var result = Prerequisites.Detect("Ubuntu", true, (psi, limit) =>
        {
            Assert.InRange(limit.TotalSeconds, 1, 15);
            calls.Add(string.Join(' ', psi.ArgumentList));
            return calls.Count == 1 ? timeout ? Timeout() : Done("Error code: Wsl/Service/E_FAIL", -1) : Done();
        });
        Assert.Equal(WslState.Unknown, result.Wsl);
        Assert.False(result.Checked);
        Assert.Equal(timeout ? WslProbeKind.Timeout : WslProbeKind.Error, result.WslProblem!.Kind);
        Assert.Contains("wsl.exe -l -q", result.WslProblem.Diagnostics);
        Assert.Contains("wsl --status", result.WslProblem.Diagnostics);
        Assert.Contains("wsl -l -v", result.WslProblem.Diagnostics);
        Assert.Equal(["-l -q", "--status", "-l -v"], calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0\r\n")]
    [InlineData("Debian\r\n")]
    public void AnsweringDistributionOverridesAnIncompleteList(string output)
    {
        var calls = 0;
        var result = Prerequisites.Detect("Ubuntu", true, (psi, limit) =>
        {
            switch (++calls)
            {
                case 1:
                    Assert.Equal(["-l", "-q"], psi.ArgumentList);
                    return Done(output);
                case 2:
                    Assert.Equal(WslHealth.ProbeArgs("Ubuntu"), psi.ArgumentList);
                    Assert.Equal(WslHealth.ProbeLimit, limit);
                    return Done();
                default:
                    Assert.Equal("bash", psi.ArgumentList[3]);
                    return Done("bsdetect codex file /sample/codex\n");
            }
        });
        Assert.Equal(WslState.Ok, result.Wsl);
        Assert.Equal(3, calls);
        Assert.Null(result.WslProblem);
        Assert.True(result.Cli("codex")!.Installed);
        Assert.Contains("Ubuntu", result.Distros);
        if (output.Contains("Debian")) Assert.Contains("Debian", result.Distros);
        var setup = new SetupViewModel();
        setup.Apply(result, "Ubuntu");
        Assert.False(setup.WslVisible);
        Assert.False(setup.CanInstallWsl);
    }

    [Fact]
    public void TimeoutAfterEmptyListOffersDiagnosticsInsteadOfInstallation()
    {
        var calls = 0;
        var result = Prerequisites.Detect("Ubuntu", true, (_, _) => ++calls == 2 ? Timeout() : Done());
        Assert.Equal(WslState.Unknown, result.Wsl);
        Assert.Equal(WslProbeKind.Timeout, result.WslProblem!.Kind);
        Assert.Contains("wsl --status", result.WslProblem.Diagnostics);
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData(2, WslState.Missing)]
    [InlineData(3, WslState.Missing)]
    [InlineData(5, WslState.Unknown)]
    [InlineData(1450, WslState.Unknown)]
    public void OnlyMissingFilesOrPathsWarrantInstallOnLaunchFailure(int error, WslState expected)
    {
        var result = Prerequisites.Detect("Ubuntu", true, (_, _) =>
            new(false, false, -1, "", TimeSpan.Zero) { StartError = error });
        Assert.Equal(expected, result.Wsl);
        if (expected == WslState.Unknown)
        {
            Assert.Equal(WslProbeKind.Error, result.WslProblem!.Kind);
            Assert.Contains($"Win32 {error}", result.WslProblem.Diagnostics);
        }
    }

    [Theory]
    [InlineData(false, "", WslState.Missing)]
    [InlineData(true, "", WslState.Missing)]
    [InlineData(true, "Debian", WslState.DistroMissing)]
    public void MissingWslOrDistributionKeepsSetupGuidance(bool started, string output, WslState expected)
    {
        var calls = 0;
        var result = Prerequisites.Detect("Ubuntu", true, (_, _) => ++calls == 1
            ? Done(output) with { Started = started }
            : Done("Error code: Wsl/Service/WSL_E_DISTRO_NOT_FOUND", -1));
        Assert.Equal(expected, result.Wsl);
        Assert.False(result.Checked);
        Assert.Equal(started ? 2 : 1, calls);
        using var vm = new MainViewModel(new AppConfig { Tabs = [] });
        vm.Setup.Apply(result, "Ubuntu");
        vm.ApplySetupWslResult(result);
        Assert.True(vm.Setup.WslVisible);
        Assert.False(vm.WslDown.IsVisible);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedLoginShellRequiresIndependentWslFailureBeforeRecovery(bool wslDown)
    {
        var calls = new List<string>();
        var result = Prerequisites.Detect("Ubuntu", true, (psi, limit) =>
        {
            var args = string.Join(' ', psi.ArgumentList);
            calls.Add(args);
            if (calls.Count == 1) return Done("Ubuntu");
            if (calls.Count == 2) return Timeout() with { Output = "bsdetect claude file /sample/claude\n" };
            if (calls.Count == 3) { Assert.Equal(WslHealth.ProbeArgs("Ubuntu"), psi.ArgumentList); return wslDown ? Timeout() : Done(); }
            Assert.Equal(WslHealth.DiagnosticLimit, limit);
            return Done();
        });
        Assert.Equal(wslDown ? WslState.Unknown : WslState.Ok, result.Wsl);
        Assert.Equal(wslDown, result.WslProblem is not null);
        Assert.False(result.Checked);
        Assert.Equal(wslDown ? 5 : 3, calls.Count);
        Assert.Empty(Prerequisites.MissingToOffer(result, ["codex"]));
    }

    [Fact]
    public void SingleCliVersionFailureDoesNotTriggerAWslProbe()
    {
        var calls = 0;
        var result = Prerequisites.Detect("Ubuntu", true, (_, _) => ++calls == 1 ? Done("Ubuntu") : Done(
            "bsdetect claude file /sample/claude\nbsdetect-version claude \nbsdetect codex none -\n"));
        Assert.Equal(2, calls);
        Assert.Equal(WslState.Ok, result.Wsl);
        Assert.Null(result.WslProblem);
        Assert.True(result.Cli("claude")!.Installed);
        Assert.Null(result.Cli("claude")!.Version);
    }

    [Fact]
    public void LinuxFailureRunsNoWslProcess()
    {
        var calls = 0;
        var result = Prerequisites.Detect("Ubuntu", false, (psi, _) =>
        {
            calls++;
            Assert.Equal("bash", psi.FileName);
            return Timeout();
        });
        Assert.Equal(1, calls);
        Assert.Null(result.WslProblem);
        Assert.Equal(WslState.Ok, result.Wsl);
    }

    private static async Task Start(MainViewModel vm)
    {
        await vm.InitTask.WaitAsync(TimeSpan.FromSeconds(60));
        vm.StartSetupChecks();
    }

    [Fact]
    public async Task StartupRetryRefreshesSetupWithoutStartingAnyProject()
    {
        var name = "sample-" + Guid.NewGuid().ToString("N");
        var calls = 0;
        using var vm = new MainViewModel(new AppConfig { Notifications = false, Tabs = [new() { Name = name, Directory = "~/sample", Llm = "claude", Enabled = true }] })
        {
            DetectSetupAsync = d => Task.FromResult(++calls == 1 ? Down(d) : Healthy()),
        };
        await Start(vm);
        await vm.SetupCheckTask;
        Assert.Equal(PrimaryBanner.WslDown, vm.PrimaryBanner);
        Assert.True(vm.WslDown.IsSetupCheck);
        Assert.Equal(Loc.Get("wslDown.setupRetry.tip"), vm.WslDown.RetryTip);
        Assert.Equal("sample diagnostics", vm.WslDown.Diagnostics);
        Assert.Equal(Loc.Format("wslDown.setupText", vm.WslDown.Outcome!.Cause), vm.WslDown.Text);
        Assert.False(vm.Setup.MissingVisible);
        Assert.All(vm.Setup.Agents, a => Assert.False(a.ShowCardInstall));
        vm.WslDown.Retry();
        await vm.SetupCheckTask;
        Assert.Equal(2, calls);
        Assert.False(vm.WslDown.IsVisible);
        Assert.Equal(Loc.Get("wslDown.retry.tip"), vm.WslDown.RetryTip);
        Assert.True(vm.Setup.Status.Checked);
        Assert.Empty(TestTerminal.For(name));
    }

    [Fact]
    public async Task StartupRestartRequiresConfirmationAndRefreshesSetupWithoutLaunching()
    {
        var healthy = false;
        var shutdowns = 0;
        var name = "sample-" + Guid.NewGuid().ToString("N");
        using var vm = new MainViewModel(new AppConfig { Notifications = false, Tabs = [new() { Name = name, Directory = "~/sample", Llm = "claude" }] })
        {
            DetectSetupAsync = d => Task.FromResult(healthy ? Healthy() : Down(d)),
            ProbeWsl = d => WslProbeOutcome.Answered(d, TimeSpan.Zero),
            ShutdownWsl = () => { shutdowns++; healthy = true; return ""; },
            RunWslWork = work => Task.FromResult(work()),
        };
        await Start(vm);
        await vm.SetupCheckTask;
        await vm.RestartWslAsync(false);
        Assert.Equal(0, shutdowns);
        await vm.RestartWslAsync(true);
        Assert.Equal(1, shutdowns);
        Assert.False(vm.WslDown.IsVisible);
        Assert.True(vm.Setup.Status.Checked);
        Assert.Empty(TestTerminal.For(name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateStartupFailureIsIgnoredAfterDistributionChangeOrDispose(bool dispose)
    {
        var config = new AppConfig { Tabs = [], WslDistro = "Ubuntu" };
        var gate = new TaskCompletionSource<SetupStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var vm = new MainViewModel(config)
        {
            DetectSetupAsync = _ => ++calls == 1 ? gate.Task : Task.FromResult(Healthy()),
        };
        await Start(vm);
        vm.CheckSetup();
        if (dispose) vm.Dispose(); else config.WslDistro = "Debian";
        gate.SetResult(Down("Ubuntu"));
        await vm.SetupCheckTask;
        Assert.False(vm.WslDown.IsVisible);
        Assert.Equal(dispose ? 1 : 2, calls);
        Assert.Equal(!dispose, vm.Setup.Status.Checked);
    }

    [Fact]
    public async Task LateRestartResultDoesNotRestoreOldDistributionBanner()
    {
        var config = new AppConfig { Tabs = [], WslDistro = "Ubuntu" };
        var gate = new TaskCompletionSource<WslProbeOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = new MainViewModel(config) { RunWslWork = _ => gate.Task };
        vm.ApplySetupWslResult(Down("Ubuntu"));
        var restarting = vm.RestartWslAsync(true);
        config.WslDistro = "Debian";
        gate.SetResult(Down("Ubuntu").WslProblem!);
        await restarting;
        Assert.False(vm.WslDown.IsVisible);
    }

    [Fact]
    public void FailedRefreshDoesNotOfferPreviouslyMissingAgentsAsCurrentlyVerified()
    {
        var setup = new SetupViewModel();
        setup.RowsChanged(["codex"]);
        setup.Apply(new(WslState.Ok, ["Ubuntu"], [new("codex", "none", null)], false, false), "Ubuntu");
        Assert.True(setup.MissingVisible);
        setup.Apply(Down("Ubuntu"), "Ubuntu");
        Assert.False(setup.MissingVisible);
        Assert.All(setup.Agents, a => Assert.False(a.ShowCardInstall));
    }
}
