using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>A shown offer follows newer releases, Install checks once more first (#565).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class UpdateReplaceTests : IDisposable
{
    private readonly string _language = Loc.Language;

    public UpdateReplaceTests() => Loc.Use("sv");

    public void Dispose() => Loc.Use(_language);

    private static readonly string Rid = UpdateLogic.RuntimeId(OperatingSystem.IsWindows(), System.Runtime.InteropServices.RuntimeInformation.OSArchitecture) ?? "linux-x64";

    private sealed class Steps : IUpdateSteps
    {
        public bool IsInstalledCopy => true;
        public string MarkerFile { get; } = Path.Combine(Path.GetTempPath(), "boosterai-565-" + Guid.NewGuid().ToString("N") + ".marker");
        public List<string> Staged { get; } = [];
        public TaskCompletionSource? Gate { get; set; }
        public async Task StageAsync(ReleaseInfo release, ReleaseAsset asset, IProgress<UpdateProgress> progress)
        {
            Staged.Add(asset.Name);
            if (Gate is { } g) await g.Task;
        }
        public void Launch(ReleaseInfo release) { }
    }

    private static ReleaseInfo Rel(string version, string? sv = null)
    {
        var v = AppVersion.Parse(version)!;
        var name = $"BoosterAI-{v}-{Rid}{(Rid.StartsWith("win-") ? ".zip" : ".tar.gz")}";
        return new("v" + v, v, false, "https://example.test/" + v, [new(name, "https://example.test/" + name), new(UpdateLogic.SumsName, "https://example.test/sums")], sv, sv);
    }

    private static (UpdateViewModel vm, Steps steps, AppConfig cfg, List<ReleaseInfo?> next) Make(string offered)
    {
        var steps = new Steps();
        var cfg = new AppConfig { CheckForUpdates = true };
        var vm = new UpdateViewModel(cfg, () => { }, steps) { Marshal = a => a() };
        var next = new List<ReleaseInfo?>();
        vm.LatestSource = _ => Task.FromResult(next.Count > 0 ? next[0] : null);
        vm.Offer(Rel(offered, "Summary " + offered), installedCopy: true);
        return (vm, steps, cfg, next);
    }

    [Fact]
    public async Task NewerReleaseReplacesTheShownOffer()
    {
        var (vm, _, cfg, next) = Make("9.1.0");
        next.Add(Rel("9.2.0", "Summary 9.2.0"));
        await vm.CheckAsync();
        Assert.Equal(UpdateBarPhase.Offer, vm.Phase);
        Assert.True(vm.IsVisible);
        Assert.Contains("9.2.0", vm.Text);
        Assert.Equal("Summary 9.2.0", vm.Summary);
        Assert.Equal("9.2.0", vm.OfferedRelease!.Version.ToString());
        Assert.Contains("9.2.0", vm.InstallTip);
        Assert.Contains("9.2.0", vm.PageUrl);
        Assert.Equal("9.2.0", vm.MoreRange.To?.ToString());
        Assert.True(vm.ShowInstall);
        Assert.NotNull(cfg.LastUpdateCheck);
    }

    [Theory]
    [InlineData("9.1.0")]
    [InlineData("9.0.5")]
    public async Task SameOrOlderReleaseLeavesTheOfferAlone(string found)
    {
        var (vm, _, _, next) = Make("9.1.0");
        var range = vm.MoreRange;
        next.Add(Rel(found, "Other"));
        await vm.CheckAsync();
        Assert.Equal("9.1.0", vm.OfferedRelease!.Version.ToString());
        Assert.Equal("Summary 9.1.0", vm.Summary);
        Assert.Equal(range, vm.MoreRange);
        Assert.Equal(UpdateBarPhase.Offer, vm.Phase);
    }

    [Fact]
    public async Task NoCheckWhileBusyOrAfterAFailure()
    {
        var (vm, steps, _, next) = Make("9.1.0");
        var calls = 0;
        vm.LatestSource = ct => { calls++; return Task.FromResult<ReleaseInfo?>(Rel("9.2.0")); };
        steps.Gate = new TaskCompletionSource();
        var install = vm.InstallAsync(); // pauses in staging
        Assert.True(vm.IsBusy);
        var callsAtStart = calls;
        await vm.CheckAsync();
        Assert.Equal(callsAtStart, calls);
        Assert.Equal("9.2.0", vm.OfferedRelease!.Version.ToString()); // the last check before Install had found it
        steps.Gate.SetResult();
        await install;
        Assert.Single(steps.Staged);
    }

    [Fact]
    public async Task SkippedOrSnoozedOlderVersionDoesNotSilenceANewerOne()
    {
        var x = AppVersion.Parse("9.1.0")!;
        var y = Rel("9.2.0");
        var now = DateTime.UtcNow;
        Assert.True(UpdateLogic.ShouldOffer(y, UpdateLogic.Current, "9.1.0"));
        Assert.False(UpdateLogic.ShouldOffer(Rel("9.1.0"), UpdateLogic.Current, "9.1.0"));
        Assert.False(UpdateLogic.IsSnoozed(y.Version, x, now, now));
        Assert.True(UpdateLogic.IsSnoozed(x, x, now, now));

        // Through the view model: X skipped or snoozed (bar hidden), then Y arrives.
        var (vm, _, cfg, next) = Make("9.1.0");
        vm.Skip();
        Assert.False(vm.IsVisible);
        next.Add(Rel("9.1.0"));
        await vm.CheckAsync();
        Assert.False(vm.IsVisible);
        next[0] = y;
        await vm.CheckAsync();
        Assert.True(vm.IsVisible);
        Assert.Equal("9.2.0", vm.OfferedRelease!.Version.ToString());
        Assert.Equal("9.1.0", cfg.SkippedVersion);

        var (vm2, _, _, next2) = Make("9.1.0");
        vm2.Later();
        next2.Add(Rel("9.1.0"));
        await vm2.CheckAsync();
        Assert.False(vm2.IsVisible);
        next2[0] = y;
        await vm2.CheckAsync();
        Assert.True(vm2.IsVisible);
        Assert.Equal("9.2.0", vm2.OfferedRelease!.Version.ToString());
    }

    [Fact]
    public async Task InstallDownloadsTheLatestReleaseAfterALastCheck()
    {
        var (vm, steps, _, next) = Make("9.1.0");
        next.Add(Rel("9.3.0", "Summary 9.3.0"));
        Assert.True(await vm.InstallAsync());
        Assert.Contains("9.3.0", Assert.Single(steps.Staged));
        Assert.Equal("9.3.0", vm.OfferedRelease!.Version.ToString());
    }

    [Fact]
    public async Task InstallFallsBackToTheOfferedReleaseWhenTheLastCheckFails()
    {
        var (vm, steps, _, _) = Make("9.1.0");
        vm.LatestSource = _ => throw new HttpRequestException("offline");
        Assert.True(await vm.InstallAsync());
        Assert.Contains("9.1.0", Assert.Single(steps.Staged));

        var (vm2, steps2, _, next2) = Make("9.1.0");
        next2.Add(null); // no answer
        Assert.True(await vm2.InstallAsync());
        Assert.Contains("9.1.0", Assert.Single(steps2.Staged));

        var (vm3, steps3, _, _) = Make("9.1.0");
        vm3.LastCheckTimeout = TimeSpan.FromMilliseconds(50);
        vm3.LatestSource = async ct => { await Task.Delay(Timeout.Infinite, ct); return null; };
        Assert.True(await vm3.InstallAsync());
        Assert.Contains("9.1.0", Assert.Single(steps3.Staged));
    }

    [Fact]
    public async Task NotAppliedWithoutReleaseStillLearnsTheRelease()
    {
        var steps = new Steps();
        new UpdateMarker("9.0.0", "9.1.0", DateTime.UtcNow).Write(steps.MarkerFile);
        var vm = new UpdateViewModel(new AppConfig { CheckForUpdates = true }, () => { }, steps);
        vm.LatestSource = _ => Task.FromResult<ReleaseInfo?>(Rel("9.1.0"));
        Assert.Equal(RestartOutcome.NotApplied, vm.ShowRestartResult(AppVersion.Parse("9.0.0")!, DateTime.UtcNow));
        await vm.CheckAsync();
        Assert.Equal(UpdateBarPhase.NotApplied, vm.Phase);
        Assert.True(vm.ShowRetry);
    }

    [Fact]
    public async Task PreparingBeforeInstallIsBusyAndBlocksDismissAndSettingChange()
    {
        var (vm, steps, cfg, _) = Make("9.1.0");
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var gate = new TaskCompletionSource<ReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        vm.LatestSource = _ => { calls++; return gate.Task; };

        var install = vm.InstallAsync();
        Assert.False(install.IsCompleted);
        Assert.True(vm.IsBusy);
        Assert.True(vm.ShowProgress);
        Assert.False(vm.ShowInstall);
        Assert.False(vm.ShowRetry);
        Assert.False(vm.ShowDismiss);
        Assert.Contains(nameof(UpdateViewModel.IsBusy), changed);
        Assert.Contains(nameof(UpdateViewModel.ShowInstall), changed);
        Assert.Contains(nameof(UpdateViewModel.ShowDismiss), changed);

        // Dismissals, turning off CheckForUpdates, and a second Install click are ignored while preparing.
        vm.Later();
        vm.Skip();
        cfg.CheckForUpdates = false;
        vm.SettingChanged();
        Assert.False(await vm.InstallAsync());
        Assert.Equal(1, calls);
        Assert.True(vm.IsVisible);
        Assert.Null(cfg.SkippedVersion);
        Assert.True(vm.IsBusy);

        gate.SetResult(Rel("9.2.0", "Summary 9.2.0"));
        Assert.True(await install);
        Assert.Contains("9.2.0", Assert.Single(steps.Staged));
        Assert.True(vm.IsVisible);
        Assert.Null(cfg.SkippedVersion);
    }

    [Fact]
    public async Task MayInstallTurningFalseDuringLastCheckAbortsAndRestoresOffer()
    {
        var (vm, steps, _, _) = Make("9.1.0");
        var allow = true;
        vm.MayInstall = () => allow;
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var gate = new TaskCompletionSource<ReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.LatestSource = _ => gate.Task;

        var install = vm.InstallAsync();
        Assert.True(vm.IsBusy);
        Assert.False(vm.ShowInstall);
        Assert.False(vm.ShowDismiss);
        // Later during pre-install check must not record a snooze.
        vm.Later();

        changed.Clear();
        allow = false;
        gate.SetResult(null);
        Assert.False(await install);

        Assert.Empty(steps.Staged);
        Assert.False(vm.IsBusy);
        Assert.False(vm.ShowProgress);
        Assert.Equal(UpdateBarPhase.Offer, vm.Phase);
        Assert.True(vm.IsVisible);
        Assert.True(vm.ShowInstall);
        Assert.True(vm.ShowDismiss);
        Assert.Contains(nameof(UpdateViewModel.IsBusy), changed);
        Assert.Contains(nameof(UpdateViewModel.ShowInstall), changed);
        Assert.Contains(nameof(UpdateViewModel.ShowDismiss), changed);

        // Bar remains usable: no snooze was recorded and Install succeeds once MayInstall is true again.
        vm.Close();
        Assert.False(vm.IsVisible);
        vm.LatestSource = _ => Task.FromResult<ReleaseInfo?>(Rel("9.1.0"));
        await vm.CheckAsync();
        Assert.True(vm.IsVisible);
        allow = true;
        Assert.True(await vm.InstallAsync());
        Assert.Contains("9.1.0", Assert.Single(steps.Staged));
    }

    [Fact]
    public async Task RetryHidesButtonWhilePreparingAndRestoresWhenMayInstallTurnsFalse()
    {
        var steps = new Steps();
        new UpdateMarker("9.0.0", "9.1.0", DateTime.UtcNow).Write(steps.MarkerFile);
        var vm = new UpdateViewModel(new AppConfig { CheckForUpdates = true }, () => { }, steps) { Marshal = a => a() };
        var allow = true;
        vm.MayInstall = () => allow;
        vm.LatestSource = _ => Task.FromResult<ReleaseInfo?>(Rel("9.1.0"));
        Assert.Equal(RestartOutcome.NotApplied, vm.ShowRestartResult(AppVersion.Parse("9.0.0")!, DateTime.UtcNow));
        await vm.CheckAsync();
        Assert.True(vm.ShowRetry);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var gate = new TaskCompletionSource<ReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.LatestSource = _ => gate.Task;

        var install = vm.InstallAsync();
        Assert.True(vm.IsBusy);
        Assert.False(vm.ShowRetry);
        Assert.False(vm.ShowDismiss);
        Assert.Contains(nameof(UpdateViewModel.ShowRetry), changed);

        changed.Clear();
        allow = false;
        gate.SetResult(null);
        Assert.False(await install);

        Assert.Empty(steps.Staged);
        Assert.False(vm.IsBusy);
        Assert.Equal(UpdateBarPhase.NotApplied, vm.Phase);
        Assert.True(vm.ShowRetry);
        Assert.True(vm.ShowDismiss);
        Assert.Contains(nameof(UpdateViewModel.ShowRetry), changed);
    }
}
