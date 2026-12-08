using Activity = BoosterAI.Activity;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#339: ticking a tab that is not open while a session runs starts it at once through Start one tab (#198).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TickStartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-tickstart-" + Guid.NewGuid().ToString("N"));
    private readonly string _id = Guid.NewGuid().ToString("N");

    public TickStartTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose() => TestFolder.Delete(_root);

    private string Atlas => "atlas-" + _id;
    private string Docs => "docs-" + _id;
    private string Boreal => "boreal-" + _id;

    /// <summary>Atlas runs with Start; Boreal (a project with a subtab, both unticked) has never been opened.</summary>
    private MainViewModel Vm() => new(new AppConfig
    {
        Notifications = false,
        Tabs =
        [
            new() { Name = Atlas, Directory = "~/atlas", Llm = "claude", Enabled = true },
            new() { Name = Boreal, Directory = "~/boreal", Llm = "claude", Enabled = false, SubTabs = [new() { Name = Docs, Llm = "codex", Enabled = false }] },
        ],
    });

    private TabViewModel Row(MainViewModel vm, string name) => vm.Tabs.Single(t => t.Name == name);

    [Fact]
    public void TickingWhileASessionRunsStartsOnlyThatRowInTheSessionWindow()
    {
        var vm = Vm();
        Assert.True(vm.Launch());
        var first = Assert.Single(TestTerminal.For(Atlas));
        var boreal = Row(vm, Boreal);
        var docs = Row(vm, Docs);
        Assert.True(vm.SessionRunning);
        Assert.Equal(0, vm.ToStartCount);
        var restartable = vm.RestartableCount;

        boreal.RequestTick();

        var request = Assert.Single(TestTerminal.For(Boreal));
        Assert.Equal([Boreal], request.Tabs.Select(t => t.Name)); // The project row alone, not its subtab.
        Assert.Empty(request.Tabs[0].SubTabs);
        Assert.Equal(first.Window, request.Window); // Joins the open terminal window.
        Assert.Single(TestTerminal.For(Atlas)); // Nothing else is touched.
        Assert.Empty(TestTerminal.For(Docs));
        Assert.True(boreal.Enabled);
        Assert.True(boreal.IsAlive);
        Assert.False(docs.Enabled);
        Assert.False(docs.IsAlive);
        Assert.Equal(Loc.Format("status.startingTicked", Boreal), vm.Status);
        // Start's count and Restart all's count are what they would be after ▷.
        Assert.Equal(0, vm.ToStartCount);
        Assert.Equal(Loc.Get("launch.allRunning"), vm.LaunchLabel);
        Assert.Equal(restartable, vm.RestartableCount);

        // The subtab is its own checkbox: ticking it starts it alone.
        docs.RequestTick();
        var sub = Assert.Single(TestTerminal.For(Docs));
        Assert.Equal([Docs], sub.Tabs.Select(t => t.Name));
        Assert.Single(TestTerminal.For(Boreal));
        Assert.Equal(first.Window, sub.Window);
    }

    [Fact]
    public void WithoutARunningSessionTickingOnlyChangesWhatStartIncludes()
    {
        var vm = Vm();
        var boreal = Row(vm, Boreal);
        Assert.False(vm.SessionRunning);
        var status = vm.Status;
        Assert.Equal(1, vm.ToStartCount);
        Assert.Equal(Loc.Format("tab.open.tip", Boreal), boreal.OpenTip);

        boreal.RequestTick();

        Assert.Empty(TestTerminal.For(Boreal));
        Assert.True(boreal.Enabled);
        Assert.False(boreal.IsAlive);
        Assert.Equal(2, vm.ToStartCount);
        Assert.Equal(Loc.FormatCount("launch", 2), vm.LaunchLabel);
        Assert.Equal(status, vm.Status);
    }

    [Fact]
    public void AClosedSessionWindowMeansNoRunningSession()
    {
        var vm = Vm();
        Assert.True(vm.Launch());
        var atlas = Row(vm, Atlas);
        atlas.SetState(TabState.Closed, null);
        Assert.False(vm.SessionRunning);
        var boreal = Row(vm, Boreal);
        Assert.Equal(Loc.Format("tab.open.tip", Boreal), boreal.OpenTip);
        boreal.RequestTick();
        Assert.Empty(TestTerminal.For(Boreal));
        Assert.True(boreal.Enabled);
        Assert.Equal(2, vm.ToStartCount);
    }

    [Fact]
    public void ASecondTickOrAnUntickWhileStartingNeverOpensOrClosesTheWrongTab()
    {
        var vm = Vm();
        Assert.True(vm.Launch());
        var boreal = Row(vm, Boreal);
        boreal.RequestTick();
        Assert.Single(TestTerminal.For(Boreal));
        Assert.True(boreal.IsActiveForClose); // Starting…

        boreal.RequestTick(); // A second tick while it starts.
        Assert.Single(TestTerminal.For(Boreal));

        // Unticking while Starting… follows #272: it asks first and keeps the tick; cancelling leaves the one tab starting.
        Assert.Equal(UntickOutcome.Confirm, boreal.RequestUntick());
        Assert.True(boreal.Enabled);
        Assert.Empty(vm.TabCloses);
        boreal.CancelUntick();
        boreal.RequestTick();
        Assert.Single(TestTerminal.For(Boreal));
        Assert.Single(TestTerminal.For(Atlas));
    }

    [Fact]
    public void UntickingThenTickingARestingTabWhileItClosesStartsNothing()
    {
        var vm = Vm();
        Assert.True(vm.Launch());
        var atlas = Row(vm, Atlas);
        atlas.SetState(TabState.Running, null, activity: Activity.Idle);
        try
        {
            Assert.Equal(UntickOutcome.Closing, atlas.RequestUntick());
            Assert.True(atlas.IsClosing);
            atlas.RequestTick(); // Ticked again before the tab has closed: it is still open, so nothing starts.
            Assert.True(atlas.Enabled);
            Assert.Single(TestTerminal.For(Atlas));
        }
        finally { foreach (var op in vm.TabCloses.ToList()) op.Cancel(); }
    }

    [Fact]
    public void AClosedTabTickedAgainWhileOthersRunStartsAgain()
    {
        var vm = Vm();
        var boreal = Row(vm, Boreal);
        boreal.Enabled = true;
        Assert.True(vm.Launch());
        Assert.Single(TestTerminal.For(Boreal));
        // Unticked and closed (#272), while Atlas runs on.
        boreal.SetState(TabState.Closed, null);
        Assert.Equal(UntickOutcome.Unticked, boreal.RequestUntick());
        Assert.True(vm.SessionRunning);
        Assert.Equal(Loc.Format("tab.open.live", Boreal), boreal.OpenTip);

        boreal.RequestTick();

        Assert.Equal(2, TestTerminal.For(Boreal).Count);
        Assert.Equal(TestTerminal.For(Atlas)[0].Window, TestTerminal.For(Boreal)[1].Window);
        Assert.True(boreal.IsAlive);
        Assert.Equal(Loc.Format("tab.open.alive", Boreal), boreal.OpenTip);
    }

    [Theory]
    [InlineData(TabState.CliExited)]
    [InlineData(TabState.CliMissing)]
    public void ATabWithItsTerminalStillOpenIsNotOpenedTwice(TabState state)
    {
        var vm = Vm();
        var boreal = Row(vm, Boreal);
        boreal.Enabled = true;
        Assert.True(vm.Launch());
        boreal.SetState(state, 0);
        try
        {
            Assert.Equal(UntickOutcome.Closing, boreal.RequestUntick());
            Assert.Equal(Loc.Format("tab.open.tip", Boreal), boreal.OpenTip);
            boreal.RequestTick();
            Assert.Single(TestTerminal.For(Boreal));
            Assert.True(boreal.Enabled);
        }
        finally { foreach (var op in vm.TabCloses.ToList()) op.Cancel(); }
    }

    [Fact]
    public void TheTipSaysTickingStartsTheTabOnlyWhileASessionRuns()
    {
        var vm = Vm();
        var boreal = Row(vm, Boreal);
        Assert.Equal(Loc.Format("tab.open.tip", Boreal), boreal.OpenTip);
        var raised = 0;
        boreal.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TabViewModel.OpenTip)) raised++; };
        Assert.True(vm.Launch());
        Assert.True(raised > 0); // Another row's start updates this row's tip.
        Assert.Equal(Loc.Format("tab.open.live", Boreal), boreal.OpenTip);
        Assert.Contains(Boreal, boreal.OpenTip);
    }

    [Fact]
    public void ProgrammaticEnabledChangesStartNothing()
    {
        var vm = Vm();
        Assert.True(vm.Launch());
        Row(vm, Boreal).Enabled = true;
        Assert.Empty(TestTerminal.For(Boreal));
    }

    [Theory]
    [InlineData("sv", "Kryssa i för att starta Atlas-docs nu", "Startar Atlas-docs …")]
    [InlineData("en", "Tick to start Atlas-docs now", "Starting Atlas-docs …")]
    public void StringsSayTickingStartsTheTab(string language, string tip, string status)
    {
        var strings = Loc.Table(language);
        Assert.StartsWith(tip, string.Format(strings["tab.open.live"], "Atlas-docs"));
        Assert.Equal(status, string.Format(strings["status.startingTicked"], "Atlas-docs"));
    }
}
