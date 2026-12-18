using Avalonia.Threading;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

public class OrchestraRefreshTests
{
    private static void Settle(MainViewModel vm)
    {
        // A generous deadline: under the full suite's load a pooled directory check can take seconds to start (#190).
        var deadline = Environment.TickCount64 + 30000;
        while ((!vm.InitTask.IsCompleted || vm.OrkesterChecksInFlight > 0) && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert.True(vm.InitTask.IsCompleted, "Initial WSL/directory discovery did not complete within thirty seconds.");
        vm.InitTask.GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, vm.OrkesterChecksInFlight);
    }

    [Fact]
    public void RefreshPicksUpAnOrchestraCreatedLater()
    {
        var dir = Directory.CreateTempSubdirectory("booster-orch-refresh").FullName;
        try
        {
            var result = UiSession.Run(() =>
            {
                using var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Directory = dir }] });
                Settle(vm);
                vm.RefreshOrkester();
                Settle(vm);
                var before = vm.Tabs[0].HasOrkester;
                Directory.CreateDirectory(Path.Combine(dir, ".orchestra"));
                vm.RefreshOrkester();
                Settle(vm);
                return (before, vm.Tabs[0].HasOrkester);
            });
            Assert.False(result.before);
            Assert.True(result.Item2);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void MissingDirectoryChangesNothingAndDoesNotThrow()
    {
        var missing = Path.Combine(Path.GetTempPath(), "booster-orch-missing-" + Guid.NewGuid().ToString("N"));
        var result = UiSession.Run(() =>
        {
            using var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Directory = missing }] });
            Settle(vm);
            vm.RefreshOrkester();
            Settle(vm);
            return vm.Tabs[0].HasOrkester;
        });
        Assert.Null(result);
    }

    [Fact]
    public void ADirectoryAlreadyBeingCheckedIsSkipped()
    {
        var dir = Directory.CreateTempSubdirectory("booster-orch-inflight").FullName;
        try
        {
            var inFlight = UiSession.Run(() =>
            {
                using var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Directory = dir }, new TabConfig { Directory = dir }] });
                Settle(vm);
                vm.RefreshOrkester();
                vm.RefreshOrkester();
                var count = vm.OrkesterChecksInFlight;
                Settle(vm);
                return (count, vm.OrkesterChecksInFlight);
            });
            Assert.Equal(1, inFlight.count);
            Assert.Equal(0, inFlight.Item2);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void WithoutTheCheckTheValueSetByTheCallerStays()
    {
        // Tests that set HasOrkester themselves turn the check off, so a result finishing in the background cannot overwrite theirs (#669).
        var dir = Directory.CreateTempSubdirectory("booster-orch-off").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, ".orchestra"));
            var result = UiSession.Run(() =>
            {
                using var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Directory = dir }] }, null, checkOrkester: false);
                var tab = vm.Tabs[0];
                tab.HasOrkester = false;
                vm.RefreshOrkester();
                tab.Directory = dir + "/";
                var inFlight = vm.OrkesterChecksInFlight;
                Settle(vm);
                return (inFlight, tab.HasOrkester);
            });
            Assert.Equal(0, result.inFlight);
            Assert.False(result.HasOrkester);
        }
        finally { Directory.Delete(dir, true); }
    }
}
