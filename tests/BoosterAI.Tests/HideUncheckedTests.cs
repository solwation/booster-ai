using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The "Hide unchecked" toggle (#345): unticked rows (subtabs too) leave the list, a running one never does.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class HideUncheckedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-hide-unchecked-" + Guid.NewGuid().ToString("N"));

    public HideUncheckedTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static AppConfig Config(bool hide = false) => new()
    {
        HideUnchecked = hide,
        Tabs =
        [
            new() { Name = "Atlas", Enabled = true, SubTabs = [new() { Name = "Atlas docs", Enabled = false }, new() { Name = "Atlas api", Enabled = true }] },
            new() { Name = "Borg", Enabled = false },
            new() { Name = "Ceres", Enabled = true },
        ],
    };

    private static string[] Shown(MainViewModel vm) => vm.VisibleTabs.Select(t => t.Name).ToArray();

    [Fact]
    public void OffByDefaultAndWithoutTheValueInTheConfig()
    {
        Assert.False(new AppConfig().HideUnchecked);
        File.WriteAllText(ConfigStore.PathOnDisk, "{\"MainZoomPercent\": 125}");
        Assert.False(new MainViewModel(ConfigStore.Load()).HideUnchecked);
        Assert.Equal(["Atlas", "Atlas docs", "Atlas api", "Borg", "Ceres"], Shown(new MainViewModel(Config())));
    }

    [Fact]
    public void OnHidesUncheckedRowsAndSubtabs()
    {
        var vm = new MainViewModel(Config(hide: true));
        Assert.Equal(["Atlas", "Atlas api", "Ceres"], Shown(vm));
    }

    [Fact]
    public void AnUncheckedProjectStaysWhileOneOfItsSubtabsIsShown()
    {
        var cfg = Config(hide: true);
        cfg.Tabs[0].Enabled = false;
        var vm = new MainViewModel(cfg);
        Assert.Equal(["Atlas", "Atlas api", "Ceres"], Shown(vm)); // #346: the card keeps its project row
        vm.Tabs.Single(t => t.Name == "Atlas api").Enabled = false;
        Assert.Equal(["Ceres"], Shown(vm));
        var docs = vm.Tabs.Single(t => t.Name == "Atlas docs");
        docs.SetState(TabState.Running, null);
        Assert.Equal(["Atlas", "Atlas docs", "Ceres"], Shown(vm));
    }

    [Fact]
    public void ARunningTabStaysVisibleWhileUnchecked()
    {
        var vm = new MainViewModel(Config(hide: true));
        var borg = vm.Tabs.Single(t => t.Name == "Borg");
        borg.SetState(TabState.Running, null);
        Assert.Equal(["Atlas", "Atlas api", "Borg", "Ceres"], Shown(vm));
        borg.SetState(TabState.Closed, 0);
        Assert.Equal(["Atlas", "Atlas api", "Ceres"], Shown(vm));
    }

    [Fact]
    public void TogglingAndUntickingChangesTheListAtOnce()
    {
        var vm = new MainViewModel(Config());
        vm.HideUnchecked = true;
        Assert.Equal(["Atlas", "Atlas api", "Ceres"], Shown(vm));
        vm.Tabs.Single(t => t.Name == "Ceres").Enabled = false;
        Assert.Equal(["Atlas", "Atlas api"], Shown(vm));
        vm.Tabs.Single(t => t.Name == "Borg").Enabled = true;
        Assert.Equal(["Atlas", "Atlas api", "Borg"], Shown(vm));
        vm.HideUnchecked = false;
        Assert.Equal(5, vm.VisibleTabs.Count);
    }

    [Fact]
    public void TheChoiceIsSavedAtOnceAndSurvivesARestart()
    {
        ConfigStore.Save(Config());
        var vm = new MainViewModel(ConfigStore.Load());
        vm.HideUnchecked = true;
        Assert.Contains("\"HideUnchecked\": true", File.ReadAllText(ConfigStore.PathOnDisk));
        var again = new MainViewModel(ConfigStore.Load());
        Assert.True(again.HideUnchecked);
        Assert.Equal(["Atlas", "Atlas api", "Ceres"], Shown(again));
        again.HideUnchecked = false;
        Assert.False(ConfigStore.Load().HideUnchecked);
    }

    [Fact]
    public void BothLanguagesHaveTheTexts()
    {
        var language = Loc.Language;
        try
        {
            foreach (var l in new[] { "sv", "en" })
            {
                Loc.Use(l);
                Assert.NotEqual("hideUnchecked.button", Loc.Get("hideUnchecked.button"));
                Assert.NotEqual("hideUnchecked.tip", Loc.Get("hideUnchecked.tip"));
            }
        }
        finally { Loc.Use(language); }
    }
}
