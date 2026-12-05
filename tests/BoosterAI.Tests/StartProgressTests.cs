using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#383: Start all's blocking part (WSL, session files, the terminal) runs off the caller's thread with a progress line.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class StartProgressTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-startprogress-" + Guid.NewGuid().ToString("N"));
    private readonly string _id = Guid.NewGuid().ToString("N");

    public StartProgressTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static MainViewModel Vm(string name) => new(new AppConfig
    {
        Notifications = false,
        Tabs = [new() { Name = name, Directory = "~/atlas", Llm = "claude", Enabled = true }],
    });

    [Fact]
    public async Task TheTerminalOpensInTheBackgroundWhileTheProgressShowsAndStartAllIsOff()
    {
        var name = "atlas-" + _id;
        var vm = Vm(name);
        var gate = new TaskCompletionSource();
        var caller = Environment.CurrentManagedThreadId;
        int? worker = null;
        // The default runner is the thread pool; this one also holds the blocking part until the test lets it go, as a cold WSL would.
        vm.RunStartWork = work => Task.Run(async () =>
        {
            await gate.Task;
            worker = Environment.CurrentManagedThreadId;
            return work();
        });
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        var launch = vm.LaunchAsync();

        Assert.False(launch.IsCompleted);
        Assert.True(vm.IsStarting);
        Assert.Contains(nameof(MainViewModel.IsStarting), changed);
        Assert.Contains(nameof(MainViewModel.CanLaunch), changed);
        Assert.False(vm.CanLaunch);
        Assert.False(vm.CanCloseAll);
        Assert.Equal(Loc.Get("launch.starting"), vm.LaunchLabel);
        Assert.Equal(Loc.Get(OperatingSystem.IsWindows() ? "launch.waitingWsl" : "launch.waitingTerminal"), vm.StartingText);
        Assert.Empty(TestTerminal.For(name)); // The terminal opens in the held part, not on the caller's thread.
        Assert.False(await vm.LaunchAsync()); // A second press while it waits does nothing.

        gate.SetResult();
        Assert.True(await launch);

        Assert.False(vm.IsStarting);
        Assert.NotNull(worker);
        Assert.NotEqual(caller, worker);
        Assert.Single(TestTerminal.For(name));
        Assert.True(vm.Tabs[0].IsAlive);
        Assert.Equal(Loc.Get("launch.allRunning"), vm.LaunchLabel);
    }

    [Fact]
    public async Task AFailedStartEndsTheProgressAndShowsTheBannerAsBefore()
    {
        var name = TestTerminal.FailPrefix + _id;
        var vm = Vm(name);

        Assert.False(await vm.LaunchAsync());

        Assert.False(vm.IsStarting);
        Assert.True(vm.CanLaunch);
        Assert.True(vm.Error.IsVisible);
        Assert.Equal(ErrorKind.Launch, vm.Error.Kind);
        Assert.Contains("synthetic terminal failure", vm.Error.Text);
    }

    [Fact]
    public async Task AnotherStartWhileStartAllWaitsIsRefusedNotRunTwice()
    {
        var name = "boreal-" + _id;
        var vm = Vm(name);
        var gate = new TaskCompletionSource();
        vm.RunStartWork = work => Task.Run(async () => { await gate.Task; return work(); });
        var launch = vm.LaunchAsync();

        vm.StartTab(vm.Tabs[0]);

        Assert.Equal(ErrorKind.Launch, vm.Error.Kind);
        Assert.Equal(Loc.Get("err.launchBusy"), vm.Error.Text);
        gate.SetResult();
        Assert.True(await launch);
        Assert.Single(TestTerminal.For(name));
    }
}
