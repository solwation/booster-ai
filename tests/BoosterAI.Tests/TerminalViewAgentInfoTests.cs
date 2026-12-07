using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The agent and model in the terminal view's header (#392): "claude · opus", no model and no separator without one, live.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewAgentInfoTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview-agent").FullName;
    private readonly string _language = Loc.Language;

    public TerminalViewAgentInfoTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("claude", "claude-opus-5-5", "claude · claude-opus-5-5")]
    [InlineData("codex", "gpt-6.2-sol", "codex · gpt-6.2-sol")]
    [InlineData("claude", "standard", "claude · standard")]
    [InlineData("claude", "  claude-opus-5-5 ", "claude · claude-opus-5-5")]
    [InlineData("claude", "", "claude")]
    [InlineData("claude", "   ", "claude")]
    [InlineData("claude", null, "claude")]
    [InlineData(Catalog.ShellOnly, "standard", "skal")]
    public void TheModelFollowsTheAgentWithoutADanglingSeparator(string llm, string? model, string expected)
    {
        Assert.Equal(expected, TerminalViewModel.AgentModel(llm, model));
        Assert.False(expected.EndsWith(" · ") || expected.EndsWith("·"));
    }

    [Fact]
    public void TheTextFollowsTheTabsModelAndAgent()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Llm = "claude", Model = "" }] });
        var tab = vm.Tabs[0];
        using var view = new TerminalViewModel(tab, () => null);
        var raised = new List<string?>();
        view.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        // A tab saved without a model starts as the main window's "standard".
        Assert.Equal("claude · standard", view.AgentModelText);
        tab.Model = "";
        Assert.False(view.HasModel);
        Assert.Equal("claude", view.AgentModelText);

        tab.Model = "claude-opus-5-5";
        Assert.True(view.HasModel);
        Assert.Equal("claude-opus-5-5", view.ModelText);
        Assert.Equal("claude · claude-opus-5-5", view.AgentModelText);
        Assert.Contains(nameof(TerminalViewModel.ModelText), raised);

        tab.Model = "";
        Assert.False(view.HasModel);
        Assert.Equal("claude", view.AgentModelText);
    }
}
