using BoosterAI;
using BoosterAI.Tests;
using Avalonia.Controls;
using Xunit;

/// <summary>Model lists found from the agent CLIs are merged with the built-in ones (#265).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ModelDiscoveryTests : IDisposable
{
    public void Dispose() => Catalog.SetDiscovered(new Dictionary<string, string[]>());

    [Fact]
    public void AgyOutputSkipsTheFetchingLineGarbageAndUnsafeIds()
    {
        var ids = ModelDiscovery.ParseAgy("Fetching available models...\ngemini-4-neon-high\tGemini 4 Neon (High)\r\nno tab here\n\tNoId\nbad id;rm\tX\n$(x)\tY\ngemini-4-neon-high\tDup\nclaude-opus-5-5-low\tClaude\n");
        Assert.Equal(["gemini-4-neon-high", "claude-opus-5-5-low"], ids);
        Assert.Empty(ModelDiscovery.ParseAgy(null));
        Assert.Empty(ModelDiscovery.ParseAgy("Fetching available models..."));
    }

    [Fact]
    public void CodexCacheGivesListedModelsInPriorityOrder()
    {
        const string json = """
            {"models":[
              {"slug":"b","visibility":"list","priority":2},
              {"slug":"hidden","visibility":"hide","priority":0},
              {"slug":"a","visibility":"list","priority":1},
              {"slug":"bad;id","visibility":"list","priority":3},
              {"visibility":"list"},{"slug":5,"visibility":"list"},"x",
              {"slug":"a","visibility":"list","priority":9}]}
            """;
        Assert.Equal(["a", "b"], ModelDiscovery.ParseCodex(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"models\":5}")]
    [InlineData("{}")]
    public void BrokenCodexCacheGivesNothing(string json) => Assert.Empty(ModelDiscovery.ParseCodex(json));

    private const string Mark = "\nBOOSTER_CLAUDE_CATALOG\n";

    private static string ClaudeCatalog(string models) =>
        """{"version":2,"catalog":{"surface":"cc","config":{"id":"cc","models":[MODELS]}}}""".Replace("MODELS", models);

    [Fact]
    public void ClaudeCatalogGivesMainModelsFirstWithTheirNames()
    {
        var json = ClaudeCatalog("""
            {"id":"claude-old-1","name":"Old 1","section":"overflow"},
            {"id":"claude-new-9","name":" New 9 ","section":"main"},
            {"id":"claude-plain-9","section":"main"},
            {"id":"bad;id","name":"Bad","section":"main"},
            {"id":"claude-hidden-1","name":"Hidden","section":"secret"},
            {"id":"claude-nosection-1"},{"name":"No id","section":"main"},{"id":5,"section":"main"},"x",
            {"id":"claude-new-9","name":"Again","section":"main"}
            """);
        var (ids, names) = ModelDiscovery.ParseClaude("banner from .bashrc" + Mark + json + Mark + "logout noise");
        Assert.Equal(["claude-new-9", "claude-plain-9", "claude-old-1"], ids);
        Assert.Equal(new Dictionary<string, string> { ["claude-new-9"] = "New 9", ["claude-old-1"] = "Old 1" }, names);
        Assert.Equal(ids, ModelDiscovery.ParseClaude((Mark + json + Mark).Replace("\n", "\r\n")).Ids);
    }

    [Fact]
    public void ClaudeCatalogsOfSeveralAccountsAreMergedAndABrokenOneIsSkipped()
    {
        var first = ClaudeCatalog("""{"id":"claude-a","section":"main"},{"id":"claude-b","section":"overflow"}""");
        var second = ClaudeCatalog("""{"id":"claude-b","section":"main"},{"id":"claude-c","section":"overflow"}""");
        Assert.Equal(["claude-a", "claude-b", "claude-c"], ModelDiscovery.ParseClaude(Mark + first + Mark + "{broken" + Mark + second + Mark).Ids);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"catalog\":[]}")]
    [InlineData("{\"catalog\":{\"config\":{\"models\":5}}}")]
    [InlineData("{\"catalog\":{\"config\":{\"models\":[]}}}")]
    [InlineData("{\"models\":[{\"id\":\"claude-x\",\"section\":\"main\"}]}")]
    public void EmptyBrokenOrUnknownClaudeCatalogGivesNothing(string json)
    {
        Assert.Empty(ModelDiscovery.ParseClaude(Mark + json + Mark).Ids);
        Assert.Empty(ModelDiscovery.ParseClaude(json).Ids);
        Assert.Empty(ModelDiscovery.ParseClaude(null).Ids);
    }

    [Fact]
    public void ClaudeFallbackListHasTheCurrentModelsFirst()
    {
        Assert.Equal([Catalog.StandardModel, "claude-opus-5-6", "claude-sonnet-5-6", "claude-haiku-5-5", "claude-fable-5-2"], Catalog.ModelsFor("claude").Take(5));
        Assert.Equal([Catalog.StandardEffort, "low", "medium", "high", "xhigh", "max"], Catalog.EffortsFor("claude"));
        Catalog.SetDiscovered(new Dictionary<string, string[]> { ["claude"] = [] });
        Assert.Equal("claude-opus-5-6", Catalog.ModelsFor("claude")[1]);
        Assert.Null(Catalog.ModelName("claude-opus-5-6"));
    }

    [Fact]
    public void PickerTitleIsTheCatalogsNameWithTheIdBelow()
    {
        Catalog.SetDiscovered(new Dictionary<string, string[]> { ["claude"] = ["claude-new-9"] }, new Dictionary<string, string> { ["claude-new-9"] = "New 9" });
        Assert.Equal(("New 9", true), (new PickerModel("claude-new-9", false).Title, new PickerModel("claude-new-9", false).HasName));
        Assert.Equal(("claude-opus-5-6", false), (new PickerModel("claude-opus-5-6", false).Title, new PickerModel("claude-opus-5-6", false).HasName));
    }

    [LinuxFact]
    public void ClaudeScriptReadsTheNewestCatalogOfEveryAccount()
    {
        var home = Path.Combine(Path.GetTempPath(), "bs-claude-catalog-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Write(string dir, string file, string id, int minutesOld)
            {
                var path = Path.Combine(home, dir, "cache", "model-catalog", file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, ClaudeCatalog($$"""{"id":"{{id}}","section":"main"}"""));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesOld));
            }
            Write(".claude", "one-cc.json", "claude-stale", 60);
            Write(".claude", "two-cc.json", "claude-default", 5);
            Write(".claude", "two-other.json", "claude-other-surface", 0);
            Write(".claude-it's work", "x-cc.json", "claude-work", 5);
            var psi = Prerequisites.Hidden("bash", ["-c", ModelDiscovery.ClaudeScript(["~/.claude-it's work", "~/.claude-missing", "bad;dir"])]);
            psi.Environment["HOME"] = home;
            psi.Environment.Remove("CLAUDE_CONFIG_DIR");
            var (started, code, output) = Prerequisites.Run(psi, TimeSpan.FromSeconds(20));
            Assert.True(started);
            Assert.Equal(0, code);
            Assert.Equal(["claude-default", "claude-work"], ModelDiscovery.ParseClaude(output).Ids);
        }
        finally { TestFolder.Delete(home); }
    }

    [Fact]
    public void ModelsForMergesWithoutDuplicatesAndKeepsStandardFirst()
    {
        Catalog.SetDiscovered(new Dictionary<string, string[]>
        {
            ["codex"] = ["gpt-9-new", "gpt-6-sol", Catalog.StandardModel, "gpt-9-new", "bad id"],
        });
        var list = Catalog.ModelsFor("codex");
        Assert.Equal(Catalog.StandardModel, list[0]);
        Assert.Equal(list.Count, list.Distinct().Count());
        Assert.Equal("gpt-9-new", list[1]);
        Assert.Contains("gpt-6-luna", list);
        Assert.DoesNotContain("bad id", list);
        Assert.Equal(Catalog.ModelsFor("claude").Count, Catalog.ModelsFor("claude").Distinct().Count());
    }

    [Fact]
    public void CacheRoundTripsAndBrokenFileIsIgnored()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bs-models-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "models-cache.json");
            Assert.Null(ModelDiscovery.LoadCache(path));
            var at = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
            ModelDiscovery.SaveCache(path, at, new Dictionary<string, string[]> { ["agy"] = ["a-1", "b-2"] },
                new Dictionary<string, string> { ["a-1"] = "A 1" });
            var c = ModelDiscovery.LoadCache(path)!.Value;
            Assert.Equal(at, c.Fetched);
            Assert.Equal(["a-1", "b-2"], c.Models["agy"]);
            Assert.Equal("A 1", Assert.Single(c.Names).Value);
            // A cache from before #776 has no names.
            File.WriteAllText(path, """{"fetched":"2026-11-27T10:00:00.0000000Z","models":{"agy":["a-1"]}}""");
            Assert.Empty(ModelDiscovery.LoadCache(path)!.Value.Names);
            File.WriteAllText(path, "{broken");
            Assert.Null(ModelDiscovery.LoadCache(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}

/// <summary>A tab and its open picker keep their model when discovery refreshes the choices (#265, #548).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ModelListChangeUiTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-modellist-" + Guid.NewGuid().ToString("N"));

    public ModelListChangeUiTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        Catalog.SetDiscovered(new Dictionary<string, string[]>());
        TestFolder.Delete(_root);
    }

    [Fact]
    public void TabsAndSubTabsKeepTheirModelWhenTheListChanges()
    {
        var result = UiSession.Run(() =>
        {
            var vm = new MainViewModel(new AppConfig
            {
                Tabs =
                [
                    new TabConfig
                    {
                        Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "codex", Model = "gpt-6-sol",
                        SubTabs = [new TabConfig { Name = "Sub", Llm = "codex", Model = "my-own-model", Enabled = true }],
                    },
                    new TabConfig { Name = "Boreal", Directory = "/srv/boreal", Enabled = true, Llm = "codex", Model = "typed-id-9" },
                ],
            });
            var window = new MainWindow(vm);
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            try
            {
                Assert.Equal(3, vm.Tabs.Count); // sub-tabs are in the list, so RaiseModels reaches them
                var pickers = vm.Tabs.Select(t => new AgentModelPickerWindow(new(t))).ToList();
                foreach (var picker in pickers) picker.Show(window);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Catalog.SetDiscovered(new Dictionary<string, string[]> { ["codex"] = ["gpt-9-new"] });
                foreach (var t in vm.Tabs) t.RaiseModels();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.All(pickers, picker => Assert.Contains(picker.FindControl<ListBox>("ModelCards")!.Items.OfType<PickerModel>(), m => m.Id == "gpt-9-new"));
                return (vm.Tabs.Select(t => t.Model).ToList(), pickers.Select(p => p.FindControl<TextBox>("CustomModel")!.Text).ToList());
            }
            finally { window.Close(); }
        });
        Assert.Equal(["gpt-6-sol", "my-own-model", "typed-id-9"], result.Item1.Order());
        Assert.Equal(["gpt-6-sol", "my-own-model", "typed-id-9"], result.Item2.Order());
    }
}
