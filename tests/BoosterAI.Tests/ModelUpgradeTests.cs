using BoosterAI;
using BoosterAI.Tests;
using Xunit;

/// <summary>Newer models in the same family and with the same agent are offered per upgrade (#779).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ModelUpgradeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-upgrade-" + Guid.NewGuid().ToString("N"));

    public ModelUpgradeTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        Catalog.SetDiscovered(new Dictionary<string, string[]>());
        TestFolder.Delete(_root);
    }

    [Theory]
    [InlineData("claude-opus-5-5", "claude-opus-#", "5.5")]
    [InlineData("claude-fable-5-1", "claude-fable-#", "5.1")]
    [InlineData("gpt-6.1-sol", "gpt-#-sol", "6.1")]
    [InlineData("gpt-6-sol", "gpt-#-sol", "6")]
    [InlineData("gemini-4-neon-high", "gemini-#-neon-high", "4")]
    [InlineData("gemini-3.8-flash-low", "gemini-#-flash-low", "3.8")]
    [InlineData("claude-opus-5-5-high", "claude-opus-#-high", "5.5")]
    [InlineData("Claude-Opus-5-5", "claude-opus-#", "5.5")]
    [InlineData("claude-3-7-sonnet", "claude-#-sonnet", "3.7")]
    public void ParsesFamilyAndVersion(string id, string family, string version)
    {
        var parsed = ModelUpgrades.Parse(id);
        Assert.NotNull(parsed);
        Assert.Equal(family, parsed.Family);
        Assert.Equal(version, string.Join('.', parsed.Version));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("standard")]
    [InlineData("opus")]                         // an alias, no version
    [InlineData("gpt-4o")]                        // the version is part of a word
    [InlineData("gpt-oss-120b-medium")]
    [InlineData("gemini-pro-orchestrator")]
    [InlineData("claude-sonnet-4-5-20250929")]    // a date is no version part
    [InlineData("model-1-x-2")]                   // two numbers: which is the version?
    [InlineData("5-5")]                           // nothing but a version
    [InlineData("ollama/qwen2.5-coder:7b")]
    [InlineData("claude--opus-5")]
    public void UnknownFormatsAreNotCompared(string? id) => Assert.Null(ModelUpgrades.Parse(id));

    [Fact]
    public void SuccessorStaysInTheFamilyAndTakesTheNewest()
    {
        string[] claude = ["standard", "claude-opus-5-6", "claude-sonnet-5-6", "claude-opus-5-5", "claude-sonnet-5-5", "claude-opus-5-4"];
        Assert.Equal("claude-opus-5-6", ModelUpgrades.Successor("claude-opus-5-4", claude));
        Assert.Equal("claude-sonnet-5-6", ModelUpgrades.Successor("claude-sonnet-5-5", claude));
        Assert.Null(ModelUpgrades.Successor("claude-opus-5-6", claude));       // already the newest
        Assert.Null(ModelUpgrades.Successor("claude-haiku-5-5", claude));      // no newer haiku: never another family
        Assert.Null(ModelUpgrades.Successor("opus", claude));

        string[] codex = ["gpt-6.2-sol", "gpt-6.1-sol", "gpt-6-sol", "gpt-6.1-terra", "gpt-5.6-terra", "gpt-6-luna", "gpt-5.6-luna", "gpt-6.2-astra"];
        Assert.Equal("gpt-6.2-sol", ModelUpgrades.Successor("gpt-6-sol", codex));
        Assert.Equal("gpt-6.1-terra", ModelUpgrades.Successor("gpt-5.6-terra", codex));
        Assert.Equal("gpt-6-luna", ModelUpgrades.Successor("gpt-5.6-luna", codex));

        // A level suffix stays: low only goes to a newer low.
        string[] agy = ["claude-opus-5-6-high", "claude-opus-5-5-low", "claude-opus-5-5-high", "gemini-3.8-flash-low", "gemini-4-neon-low"];
        Assert.Equal("claude-opus-5-6-high", ModelUpgrades.Successor("claude-opus-5-5-high", agy));
        Assert.Null(ModelUpgrades.Successor("claude-opus-5-5-low", agy));
        Assert.Null(ModelUpgrades.Successor("gemini-3.8-flash-low", agy));
    }

    [Fact]
    public void GroupsTabsPerAgentAndUpgrade()
    {
        var models = new Dictionary<string, IReadOnlyList<string>>
        {
            ["claude"] = ["standard", "claude-opus-5-6", "claude-sonnet-5-6", "claude-opus-5-5", "claude-sonnet-5-5"],
            ["agy"] = ["standard", "claude-opus-5-5-high", "gemini-4-neon-high"],
            ["codex"] = ["standard", "gpt-6.2-sol", "gpt-6.1-sol"],
        };
        UpgradeTab[] tabs =
        [
            new("1", "Alfa", "claude", "claude-opus-5-5"),
            new("2", "Beta", "claude", "claude-sonnet-5-5"),
            new("3", "Gamma", "claude", "claude-opus-5-5", Running: true),
            new("4", "Delta", "agy", "claude-opus-5-5-high"),      // agy knows no newer Opus: never across agents
            new("5", "Epsilon", "claude", "standard"),             // the agent's default is left alone
            new("6", "Zeta", "codex", "gpt-6.1-sol"),
            new("7", "Eta", "claude", "my-own-model"),
            new("8", "Theta", "skal", "standard"),
            new("9", "Iota", "claude", "claude-opus-5-6"),
            new("10", "Kappa", "claude", "claude-opus-5-5"),
        ];
        var offers = ModelUpgrades.Find(tabs, llm => models.GetValueOrDefault(llm) ?? ["standard"]);

        Assert.Collection(offers,
            o =>
            {
                Assert.Equal(("claude", "claude-opus-5-5", "claude-opus-5-6"), (o.Llm, o.From, o.To));
                Assert.Equal(["Alfa", "Gamma", "Kappa"], o.Tabs.Select(t => t.Name));
            },
            o =>
            {
                Assert.Equal(("claude", "claude-sonnet-5-5", "claude-sonnet-5-6"), (o.Llm, o.From, o.To));
                Assert.Equal(["Beta"], o.Tabs.Select(t => t.Name));
            },
            o => Assert.Equal(("codex", "gpt-6.1-sol", "gpt-6.2-sol"), (o.Llm, o.From, o.To)));

        var skip = new HashSet<string> { offers[0].Key };
        Assert.Equal(["claude-sonnet-5-5", "gpt-6.1-sol"], ModelUpgrades.Find(tabs, llm => models.GetValueOrDefault(llm) ?? ["standard"], skip).Select(o => o.From));
    }

    [Fact]
    public void RowTellsThatRunningTabsKeepTheirModelUntilTheNextStart()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Use("en");
            var offer = new ModelUpgradeOffer("claude", "claude-opus-5-5", "claude-opus-5-6",
                [new("1", "Alfa", "claude", "claude-opus-5-5", Running: true), new("2", "Beta", "claude", "claude-opus-5-5")]);
            var row = new ModelUpgradeRow(offer);
            Assert.Equal("2 tabs use claude-opus-5-5 (claude). Switch to claude-opus-5-6?", row.Text);
            Assert.Equal("Tabs: Alfa, Beta", row.TabNames);
            Assert.True(row.HasRunning);
            Assert.Contains("next start", row.RunningText);
            Assert.False(new ModelUpgradeRow(offer with { Tabs = [offer.Tabs[1]] }).HasRunning);
        }
        finally { Loc.Use(previous); }
    }

    [Fact]
    public void SwitchSavesAllTabsOfTheUpgradeAndNotNowAsksAgainNextStart()
    {
        var cfg = new AppConfig
        {
            Tabs =
            [
                new() { Id = "a", Name = "Alfa", Llm = "claude", Model = "claude-opus-5-5", SubTabs = [new() { Id = "b", Name = "Beta", Llm = "claude", Model = "claude-opus-5-5" }] },
                new() { Id = "c", Name = "Gamma", Llm = "claude", Model = "claude-sonnet-5-5" },
                new() { Id = "d", Name = "Delta", Llm = "claude", Model = Catalog.StandardModel },
            ],
        };
        ConfigStore.Save(cfg);
        var vm = new MainViewModel(ConfigStore.Load());
        vm.CheckModelUpgrades();
        Assert.True(vm.ModelUpgrade.IsVisible);
        Assert.Equal(2, vm.ModelUpgrade.Items.Count);
        Assert.False(vm.ModelUpgradePrimary); // two offers: neither is the primary action

        vm.PostponeModelUpgrade(vm.ModelUpgrade.Items[1]);
        // One offer left: it takes the primary button unless a banner ranked above it has it, as on a CI
        // machine without WSL or agent CLIs (the order itself is ErrorBannerTests' ChoosePrimary check).
        Assert.True(vm.ModelUpgradePrimary || vm.PrimaryBanner is not (PrimaryBanner.None or PrimaryBanner.ModelUpgrade));
        vm.CheckModelUpgrades(); // a later check in the same run does not ask again
        Assert.Single(vm.ModelUpgrade.Items);

        vm.ApplyModelUpgrade(vm.ModelUpgrade.Items[0]);
        Assert.False(vm.ModelUpgrade.IsVisible);
        var saved = TabGroups.All(ConfigStore.Load().Tabs).ToDictionary(t => t.Id, t => t.Model);
        Assert.Equal("claude-opus-5-6", saved["a"]);
        Assert.Equal("claude-opus-5-6", saved["b"]);
        Assert.Equal("claude-sonnet-5-5", saved["c"]);
        Assert.Equal(Catalog.StandardModel, saved["d"]);

        // The next start asks again about what Not now put off.
        var next = new MainViewModel(ConfigStore.Load());
        next.CheckModelUpgrades();
        Assert.Equal(["claude-sonnet-5-5"], next.ModelUpgrade.Items.Select(r => r.Offer.From));
    }
}
