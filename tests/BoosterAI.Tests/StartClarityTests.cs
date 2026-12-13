using System.Xml.Linq;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#151: the Start button tooltip lists what Start opens, the row checkbox names say what ticking means
/// (and why a running row is left alone), and the accent-filled boxes are exactly the ones Start counts.</summary>
[Collection(ConfigFileCollection.Name)]
public class StartClarityTests : IDisposable
{
    private readonly string _language = Loc.Language;

    public StartClarityTests() => Loc.Use("sv");
    public void Dispose() => Loc.Use(_language);

    private static MainViewModel Build(params string[] names) =>
        new(new AppConfig { Tabs = names.Select(n => new TabConfig { Name = n, Directory = "/srv/" + n, Enabled = true }).ToList() });

    [Fact]
    public void StartTooltipListsTheTabsStartOpens()
    {
        var vm = Build("Atlas", "Boreal", "Cirrus", "Delta");
        vm.Tabs[0].SetState(TabState.Running, null, activity: Activity.Busy);
        vm.Tabs[1].Enabled = false;
        vm.TabsChanged();
        Assert.Equal("Öppnar Cirrus, Delta", vm.LaunchTip);
        Assert.Equal(vm.ToStartCount, vm.Tabs.Count(t => t.WillStart));
        Assert.Equal("Starta 2 flikar", vm.LaunchLabel);
    }

    [Fact]
    public void StartTooltipFollowsRenamesAndIsEmptyWhenNothingStarts()
    {
        var vm = Build("A", "B");
        Assert.Equal("Öppnar A, B", vm.LaunchTip);
        vm.Tabs[1].Name = "Beta";
        Assert.Equal("Öppnar A, Beta", vm.LaunchTip);
        foreach (var t in vm.Tabs) t.Enabled = false;
        Assert.Null(vm.LaunchTip);
    }

    [Fact]
    public void StartTooltipIsEnglishToo()
    {
        Loc.Use("en");
        Assert.Equal("Opens A, B", Build("A", "B").LaunchTip);
    }

    [Fact]
    public void CheckboxNameSaysWhatTickingMeansOrThatUntickingARunningRowClosesIt()
    {
        var vm = Build("Cirrus");
        var tab = vm.Tabs[0];
        Assert.Equal("Ta med Cirrus vid Starta", tab.OpenTip);
        Assert.True(tab.WillStart);
        tab.SetState(TabState.Running, null, activity: Activity.Busy);
        Assert.Equal("Cirrus körs. Kryssa ur för att stänga fliken: en agent sparar, committar och pushar först, och arbetar fliken frågar BoosterAI innan.", tab.OpenTip);
        Assert.False(tab.WillStart);
        tab.SetState(TabState.Closed, null, activity: Activity.Unknown);
        Assert.Equal("Ta med Cirrus vid Starta", tab.OpenTip);
    }

    [Fact]
    public void CheckboxNameIsRaisedWhenTheRowStartsRunning()
    {
        var tab = Build("Cirrus").Tabs[0];
        var raised = new List<string?>();
        tab.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        tab.SetState(TabState.Running, null, activity: Activity.Busy);
        Assert.Contains(nameof(TabViewModel.OpenTip), raised);
        Assert.Contains(nameof(TabViewModel.WillStart), raised);
    }

    [Fact]
    public void RowCheckboxUsesTheNameForTooltipAndAutomationAndMarksLiveRows()
    {
        var src = Path.Combine(RepoRoot(), "src", "BoosterAI");
        var check = XDocument.Load(Path.Combine(src, "MainWindow.axaml")).Descendants()
            .Single(e => e.Name.LocalName == "CheckBox" && (string?)e.Attribute("IsChecked") == "{Binding Enabled, Mode=OneWay}");
        Assert.Equal("{Binding OpenTip}", (string?)check.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding OpenTip}", (string?)check.Attribute("ToolTip.Tip"));
        Assert.Equal("{Binding IsAlive}", (string?)check.Attribute("Classes.alive"));
        var styles = File.ReadAllText(Path.Combine(src, "Styles.axaml"));
        Assert.Contains("CheckBox.alive:checked /template/ Border#NormalRectangle", styles);
        Assert.Contains("CheckBox.alive:checked /template/ Path#CheckGlyph", styles);
    }

    [Fact]
    public void RowGripAndCheckboxAreCentredOnTheWholeRowIncludingTheAgentStatus()
    {
        // #388: the grip and the check box sit in their own grid spanning all rows of the row's content (controls, the unfolding agent
        // status and boost question #525), so it stays centred on the whole row; it comes first so it keeps its place in the tab order.
        var check = XDocument.Load(Path.Combine(RepoRoot(), "src", "BoosterAI", "MainWindow.axaml")).Descendants()
            .Single(e => e.Name.LocalName == "CheckBox" && (string?)e.Attribute("IsChecked") == "{Binding Enabled, Mode=OneWay}");
        Assert.Equal("Center", (string?)check.Attribute("VerticalAlignment"));
        var overlay = check.Parent!;
        Assert.Equal("Grid", overlay.Name.LocalName);
        Assert.Equal("3", (string?)overlay.Attribute("Grid.RowSpan"));
        Assert.Null(overlay.Attribute("Background"));
        var content = overlay.Parent!;
        Assert.Equal("Auto,Auto,Auto", (string?)content.Attribute("RowDefinitions"));
        Assert.Same(overlay, content.Elements().First());
        Assert.Contains(content.Elements(), e => e.Name.LocalName == "ExpandPanel" && (string?)e.Attribute("Grid.Row") == "1");
        // The drag grip shares that grid (column 1, before the check box), so both stay aligned on an expanded row.
        var grip = Assert.Single(overlay.Elements(), e => ((string?)e.Attribute("Classes"))?.Split(' ').Contains("grip") == true);
        Assert.Equal("1", (string?)grip.Attribute("Grid.Column"));
        Assert.Equal("Center", (string?)grip.Attribute("VerticalAlignment"));
        Assert.True(grip.IsBefore(check));
        Assert.DoesNotContain(content.Descendants(), e => e != grip && ((string?)e.Attribute("Classes"))?.Split(' ').Contains("grip") == true);
    }

    [Fact]
    public void ColumnHeaderIsStartaInSwedish()
    {
        Assert.Equal("Starta", Loc.Get("col.with"));
        Loc.Use("en");
        Assert.Equal("Start", Loc.Get("col.with"));
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BoosterAI.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
