using BoosterAI;
using Xunit;

/// <summary>The test run never reads or writes the user's real config folder (#282); see <see cref="TestConfig"/>.</summary>
public sealed class ConfigIsolationTests
{
    [Fact]
    public void TheRealFolderIsTheAppsOwnApplicationDataFolder()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BoosterAI");
        Assert.Equal(expected, TestConfig.RealFolder);
    }

    [Fact]
    public void TheConfigAndTheFilesNextToItAreOutsideTheRealFolder()
    {
        foreach (var path in new[] { ConfigStore.PathOnDisk, ConfigStore.FileNextToConfig("limit-levels.json"),
                     ConfigStore.FileNextToConfig("main-window.json"), ConfigStore.FileNextToConfig("models-cache.json") })
            Assert.False(Path.GetFullPath(path).StartsWith(TestConfig.RealFolder, StringComparison.OrdinalIgnoreCase), path);
    }

    [Fact]
    public void EveryWayIntoTheRealFolderThrows()
    {
        Assert.Throws<InvalidOperationException>(() => TestConfig.Probe(() => ConfigStore.Guard(ConfigStore.RealPath)));
        Assert.Throws<InvalidOperationException>(() => TestConfig.Probe(() => ConfigStore.Guard(TestConfig.RealFolder)));
        Assert.Throws<InvalidOperationException>(() => TestConfig.Probe(() => ConfigStore.Guard(Path.Combine(TestConfig.RealFolder, "releases-cache", "releases.json"))));
        Assert.Throws<InvalidOperationException>(() => TestConfig.Probe(() => { ConfigStore.UseFile(ConfigStore.RealPath); return 0; }));
        Assert.Throws<InvalidOperationException>(() => TestConfig.Probe(() => { Installer.WriteConfig(ConfigStore.RealPath, null, []); return 0; }));
        // A sibling folder that only shares the prefix is not the real folder.
        var sibling = TestConfig.RealFolder + "-other";
        Assert.Equal(sibling, ConfigStore.Guard(sibling));
    }

    [Fact]
    public void NoTestAccessedTheRealFolderUnexpectedly()
    {
        // Not a snapshot of the real folder: the user's own BoosterAI writes there concurrently (#340).
        Assert.Empty(TestConfig.Blocks.Unexpected);
    }

    [Fact]
    public void ABlockedAccessOutsideAProbeIsReportedAsALeak()
    {
        var log = new TestConfig.BlockLog();
        log.Record("probe", probing: true);
        Assert.Empty(log.Unexpected);
        log.Record(ConfigStore.RealPath, probing: false);
        Assert.Equal([ConfigStore.RealPath], log.Unexpected);
    }
}
