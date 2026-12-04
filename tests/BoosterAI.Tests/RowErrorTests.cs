using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#365: a row's start or restart error goes once that row logs a new cli-start and runs.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class RowErrorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-row-error-" + Guid.NewGuid().ToString("N"));

    public RowErrorTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static MainViewModel Two() => new(new AppConfig { Tabs = [
        new TabConfig { Name = "Atlas", Llm = "claude", Directory = "~/atlas", Enabled = true },
        new TabConfig { Name = "Beta", Llm = "codex", Directory = "~/beta", Enabled = true }] });

    private static TabLog Started(long at) => TabLog.Parse($"1000 start pid=1 starttime=2\n{at} cli-start\n");

    [Fact]
    public void ARestartErrorClearsAtTheRowsNextCliStart()
    {
        var vm = Two();
        var atlas = vm.Tabs[0];
        atlas.RefreshInputState(Started(2000), null);
        vm.ShowError(ErrorKind.Restart, Loc.Format("err.restartUndelivered", "Atlas"), () => { }, atlas);
        // The cli-start it already had, or a new one while the CLI has not come up as running, ends nothing.
        vm.ClearRowError(atlas, TabState.Running, Started(2000));
        vm.ClearRowError(atlas, TabState.CliExited, Started(9000));
        Assert.True(vm.Error.IsVisible);
        // In place, after a retry or in a new tab (a new track, whose log has its own cli-start): the row runs again.
        vm.ClearRowError(atlas, TabState.Running, Started(9000));
        Assert.False(vm.Error.IsVisible);
        Assert.False(vm.StatusIsError);
    }

    [Fact]
    public void AnotherRowsStartLeavesTheErrorAlone()
    {
        var vm = Two();
        vm.ShowError(ErrorKind.RestartUnavailable, Loc.Get("err.restartInPlace"), tab: vm.Tabs[0]);
        vm.ClearRowError(vm.Tabs[1], TabState.Running, Started(9000));
        Assert.True(vm.Error.IsVisible);
        Assert.Same(vm.Tabs[0], vm.Error.Tab);
    }

    [Fact]
    public void AnErrorAfterTheCliStartWaitsForTheNextOne()
    {
        var vm = Two();
        var atlas = vm.Tabs[0];
        atlas.RefreshInputState(Started(9000), null);
        vm.ShowError(ErrorKind.Restart, "x", () => { }, atlas);
        vm.ClearRowError(atlas, TabState.Running, Started(9000));
        Assert.True(vm.Error.IsVisible);
        vm.ClearRowError(atlas, TabState.Running, Started(12000));
        Assert.False(vm.Error.IsVisible);
    }

    [Fact]
    public void ErrorsThatBelongToNoRowStay()
    {
        var vm = Two();
        var atlas = vm.Tabs[0];
        vm.ShowError(ErrorKind.InvalidTab, "x");
        vm.ClearRowError(atlas, TabState.Running, Started(9000));
        Assert.True(vm.Error.IsVisible);
        // A newer error for another cause replaces the row's one, and with it the row link.
        vm.ShowError(ErrorKind.Restart, "x", () => { }, atlas);
        vm.ShowError(ErrorKind.Save, "y", () => { });
        vm.ClearRowError(atlas, TabState.Running, Started(12000));
        Assert.True(vm.Error.IsVisible);
        Assert.Equal(ErrorKind.Save, vm.Error.Kind);
    }
}
