using BoosterAI;
using Xunit;

[Collection(ConfigFileCollection.Name)]
public sealed class SubTabTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-subtabs-" + Guid.NewGuid().ToString("N"));

    public SubTabTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose() => TestFolder.Delete(_root);

    [Fact]
    public void OnlyTheProjectRowOffersToInstallTheOrchestra()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "A", Llm = "claude" }] }, null, checkOrkester: false);
        var project = vm.Tabs[0];
        var child = vm.AddSubTab(project);
        project.HasOrkester = child.HasOrkester = false;
        Assert.True(project.CanInstallOrkester);
        Assert.False(child.CanInstallOrkester);
        project.HasOrkester = child.HasOrkester = true;
        Assert.True(project.CanOrkester);
        Assert.True(child.CanOrkester);
    }

    [Fact]
    public void StatusRefreshKeepsVisibleRowsStableUntilMembershipOrOrderChanges()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "A" }, new() { Name = "B" }] });
        var a = vm.Tabs[0];
        var initial = vm.VisibleTabs;
        var changes = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.VisibleTabs)) changes++; };
        a.SetState(TabState.Running, null, activity: Activity.Busy);
        vm.TabsChanged();
        a.SetState(TabState.Running, null, activity: Activity.Idle);
        vm.TabsChanged();
        a.Enabled = false;
        Assert.Same(initial, vm.VisibleTabs);
        Assert.Equal(0, changes);

        var child = vm.AddSubTab(a);
        Assert.Contains(child, vm.VisibleTabs);
        a.Expanded = false; // kept for compatibility only (#196): it hides nothing
        Assert.Contains(child, vm.VisibleTabs);
        vm.MoveTabRelative(vm.Tabs.Single(t => t.Name == "B"), a, after: false);
        Assert.Equal(["B", "A", child.Name], vm.VisibleTabs.Select(t => t.Name));
        Assert.True(vm.RemoveSubTab(child));
        Assert.DoesNotContain(child, vm.VisibleTabs);
        Assert.True(changes > 0);
    }

    [Fact]
    public void StatusRefreshKeepsProjectsRowsStableUntilMembershipOrOrderChanges()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "A" }, new() { Name = "B" }] });
        var a = vm.Tabs[0];
        var initial = vm.Projects;
        var changes = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Projects)) changes++; };
        a.SetState(TabState.Running, null, activity: Activity.Busy);
        vm.TabsChanged();
        a.SetState(TabState.Running, null, activity: Activity.Idle);
        vm.TabsChanged();
        a.Enabled = false;
        a.Name = "A Renamed";
        Assert.Same(initial, vm.Projects);
        Assert.Equal(0, changes);

        var child = vm.AddSubTab(a);
        Assert.Same(initial, vm.Projects);
        Assert.Equal(0, changes);
        Assert.True(vm.RemoveSubTab(child));
        Assert.Same(initial, vm.Projects);
        Assert.Equal(0, changes);

        vm.AddTab();
        Assert.NotSame(initial, vm.Projects);
        Assert.Equal(1, changes);
        Assert.Equal(3, vm.Projects.Count);

        vm.MoveTabRelative(vm.Tabs.Single(t => t.Name == "B"), a, after: false);
        Assert.Equal(2, changes);
        Assert.Equal("B", vm.Projects[0].Name);
    }

    [Fact]
    public void LegacyProjectsKeepAllChoicesAndAcquireStableIdsWithoutExtraTabs()
    {
        var config = ConfigStore.Parse("""{"Tabs":[{"Name":"Alpha","Directory":"~/alpha","Enabled":false,"Llm":"codex","Model":"custom-model","Orkester":true,"NonInteractive":true}]}""")!;
        var vm = new MainViewModel(config);
        var root = Assert.Single(vm.Tabs);
        Assert.True(root.IsProject);
        Assert.False(root.Enabled);
        Assert.Equal("~/alpha", root.Directory);
        Assert.Equal("codex", root.Llm);
        Assert.Equal("custom-model", root.Model);
        Assert.True(root.Orkester);
        Assert.True(root.NonInteractive);
        Assert.NotEmpty(root.Id);
        vm.Save();
        var restored = new MainViewModel(ConfigStore.Load());
        Assert.Equal(root.Id, Assert.Single(restored.Tabs).Id);
        Assert.Empty(Assert.Single(ConfigStore.Load().Tabs).SubTabs);
    }

    [Fact]
    public void ACollapsedConfigShowsAllSubtabsAndKeepsItsExpandedValue()
    {
        var config = ConfigStore.Parse("""{"Tabs":[{"Name":"Alpha","Directory":"~/alpha","Expanded":false,"SubTabs":[{"Name":"a1"},{"Name":"a2"}]},{"Name":"Beta","Expanded":true}]}""")!;
        var vm = new MainViewModel(config);
        Assert.Equal(["Alpha", "a1", "a2", "Beta"], vm.VisibleTabs.Select(t => t.Name));
        vm.Save();
        var saved = ConfigStore.Load().Tabs;
        Assert.False(saved[0].Expanded);
        Assert.True(saved[1].Expanded);
        Assert.Equal(["a1", "a2"], saved[0].SubTabs.Select(t => t.Name));
    }

    /// <summary>The group card (#196): a project with subtabs is the card's top, its last subtab the bottom; a project without subtabs is no group.</summary>
    [Fact]
    public void GroupFlagsFollowSubtabsMovesAndRemoval()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "A" }, new() { Name = "B" }] });
        var (a, b) = (vm.Tabs[0], vm.Tabs[1]);
        string Flags() => string.Join(" ", vm.Tabs.Select(t => (t.InGroup ? "g" : "-") + (t.GroupTop ? "t" : "") + (t.GroupBottom ? "b" : "")));
        Assert.Equal("- -", Flags());

        var raised = new List<string?>();
        a.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        var one = vm.AddSubTab(a);
        Assert.Contains(nameof(TabViewModel.InGroup), raised);
        Assert.Equal("gt gb -", Flags());
        var two = vm.AddSubTab(one); // from a subtab's menu: a sibling, last in the same project
        Assert.Same(a, two.Parent);
        Assert.Equal(["A", one.Name, two.Name, "B"], vm.Tabs.Select(t => t.Name));
        Assert.Equal("gt g gb -", Flags());

        vm.MoveTabRelative(b, a, after: false);
        Assert.Equal("- gt g gb", Flags());
        Assert.True(vm.MoveStep(two, -1));
        Assert.Equal("- gt g gb", Flags());
        Assert.True(one.GroupBottom);
        Assert.False(two.GroupBottom);

        var childRaised = new List<string?>();
        one.PropertyChanged += (_, e) => childRaised.Add(e.PropertyName);
        a.NextColor();
        Assert.Contains(nameof(TabViewModel.GroupColorBrush), childRaised);
        Assert.All(new[] { a, one, two }, t => Assert.Equal(Avalonia.Media.Color.Parse(a.Color), ((Avalonia.Media.ISolidColorBrush)t.GroupColorBrush).Color));

        Assert.True(vm.RemoveSubTab(one));
        Assert.Equal("- gt gb", Flags());
        Assert.True(vm.RemoveSubTab(two));
        Assert.Equal("- -", Flags());
    }

    [Fact]
    public void RemoveExplainsWhyItIsInactiveWhileTheTabIsOpen()
    {
        var language = Loc.Language;
        try
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", SubTabs = [new() { Name = "Atlas-api" }] }] });
            var child = vm.Tabs[1];
            Assert.True(child.CanRemoveSubTab);
            Assert.Equal("Ta bort underfliken. Mappen påverkas inte.", child.RemoveSubTabTip);
            Assert.Equal("Ta bort underflik", child.RemoveSubTabMenu);
            Assert.Equal("Ta bort underfliken Atlas-api", child.RemoveSubTabName);
            Assert.Equal("Underflik i Atlas", child.SubTabOfName);
            Assert.Equal("Fler val för Atlas", vm.Tabs[0].MoreName);
            var raised = new List<string?>();
            child.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
            child.Track = new TabTrack("/tmp/none-lib", "/tmp/none", "track-1");
            child.SetState(TabState.Running, null);
            Assert.False(child.CanRemoveSubTab);
            Assert.Contains(nameof(TabViewModel.RemoveSubTabTip), raised);
            Assert.Equal("Stäng terminalfliken först, sedan kan underfliken tas bort.", child.RemoveSubTabTip);
            Assert.Equal("Ta bort underflik (fliken är öppen)", child.RemoveSubTabMenu);
            Assert.False(vm.RemoveSubTab(child));
            vm.Tabs[0].Name = "Boreal";
            Assert.Contains(nameof(TabViewModel.SubTabOfName), raised);
            Assert.Equal("Underflik i Boreal", child.SubTabOfName);
        }
        finally { Loc.Use(language); }
    }

    [Fact]
    public void SubtabsShareOneFolderButKeepIndependentChoicesAndSavedExpansion()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Alpha", Directory = "~/alpha", Llm = "claude", Model = "main-model", Orkester = true }] });
        var parent = vm.Tabs[0];
        var one = vm.AddSubTab(parent);
        var two = vm.AddSubTab(parent);
        one.Llm = "codex";
        one.Model = "other-model";
        one.Orkester = false;
        two.NonInteractive = true;
        two.Enabled = false;
        one.Directory = "~/ignored";
        Assert.Equal("~/alpha", one.Directory);
        parent.Directory = "~/moved";
        Assert.Equal("~/moved", one.Directory);
        Assert.Equal("~/moved", two.Directory);
        vm.Save();
        var saved = Assert.Single(ConfigStore.Load().Tabs);
        Assert.Equal("~/moved", saved.Directory);
        Assert.All(saved.SubTabs, t => Assert.Equal("", t.Directory));
        Assert.True(saved.Expanded);
        var restored = new MainViewModel(ConfigStore.Load());
        Assert.Equal(3, restored.Tabs.Count);
        Assert.Equal(3, restored.VisibleTabs.Count());
        Assert.Equal([parent.Id, one.Id, two.Id], restored.Tabs.Select(t => t.Id));
        Assert.Equal("claude", restored.Tabs[0].Llm);
        Assert.Equal("main-model", restored.Tabs[0].Model);
        Assert.True(restored.Tabs[0].Orkester);
        Assert.Equal("codex", restored.Tabs[1].Llm);
        Assert.Equal("other-model", restored.Tabs[1].Model);
        Assert.False(restored.Tabs[1].Orkester);
        Assert.True(restored.Tabs[2].NonInteractive);
        Assert.False(restored.Tabs[2].Enabled);
        Assert.All(restored.Tabs, t => Assert.Equal("~/moved", t.Directory));
        restored.Tabs[0].Expanded = false;
        Assert.Equal(3, restored.VisibleTabs.Count);
        Assert.Equal(2, restored.EnabledCount);
    }

    [Fact]
    public void MovingProjectMovesItsChildrenAndChildMovesStayWithinTheirGroup()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "A" }, new() { Name = "B" }, new() { Name = "C" }] });
        var a = vm.Tabs[0];
        var one = vm.AddSubTab(a);
        var two = vm.AddSubTab(a);
        vm.MoveTab(0, 4);
        Assert.Equal(["B", "C", "A", one.Name, two.Name], vm.Tabs.Select(t => t.Name));
        vm.MoveTab(4, 3);
        Assert.Equal(["B", "C", "A", two.Name, one.Name], vm.Tabs.Select(t => t.Name));
        vm.MoveTab(4, 0);
        Assert.Same(one, vm.Tabs[4]);
        var restored = new MainViewModel(ConfigStore.Load());
        Assert.Equal(vm.Tabs.Select(t => t.Id), restored.Tabs.Select(t => t.Id));
        Assert.Equal(["B", "C", "A"], restored.Projects.Select(t => t.Name));
    }

    [Fact]
    public void DragDropBeforeAndAfterMainRowsMovesWholeGroupsInBothDirections()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "A", SubTabs = [new() { Name = "a1" }] }, new() { Name = "B", SubTabs = [new() { Name = "b1" }] }, new() { Name = "C" }] });
        var a = vm.Tabs[0];
        var b = vm.Tabs[2];
        vm.MoveTabRelative(b, a, after: true);
        Assert.Equal(["A", "a1", "B", "b1", "C"], vm.Tabs.Select(t => t.Name));
        vm.MoveTabRelative(b, a, after: false);
        Assert.Equal(["B", "b1", "A", "a1", "C"], vm.Tabs.Select(t => t.Name));
        vm.MoveTabRelative(b, a, after: true);
        Assert.Equal(["A", "a1", "B", "b1", "C"], vm.Tabs.Select(t => t.Name));
        var a2 = vm.AddSubTab(a);
        vm.MoveTabRelative(a2, vm.Tabs[1], after: false);
        Assert.Same(a2, vm.Tabs[1]);
        vm.MoveTabRelative(a2, vm.Tabs[2], after: true);
        Assert.Same(a2, vm.Tabs[2]);
        vm.MoveTabRelative(a2, b, after: true);
        Assert.Same(a2, vm.Tabs[2]);
    }

    [Fact]
    public void StartUsesGroupOrderAndIndependentEnabledChoicesWithUniqueTracks()
    {
        var name = "group-start-" + Guid.NewGuid().ToString("N");
        var vm = new MainViewModel(new AppConfig { Notifications = false, Tabs = [new() { Name = name, Directory = "~/alpha" }, new() { Name = "next" }] });
        var first = vm.AddSubTab(vm.Tabs[0]);
        var second = vm.AddSubTab(vm.Tabs[0]);
        first.Llm = "codex";
        first.Model = "custom";
        second.Llm = Catalog.ShellOnly;
        Assert.True(vm.Launch());
        var request = Assert.Single(TestTerminal.For(name));
        Assert.Equal([name, first.Name, second.Name, "next"], request.Tabs.Select(t => t.Name));
        Assert.Equal(["~/alpha", "~/alpha", "~/alpha", "~"], request.Tabs.Select(t => t.Directory));
        Assert.Equal("codex", request.Tabs[1].Llm);
        Assert.Equal("custom", request.Tabs[1].Model);
        Assert.Equal(4, request.Tracks.Select(t => t!.Id).Distinct().Count());
        first.SetState(TabState.Running, null);
        second.SetState(TabState.CliExited, 0);
        Assert.True(first.IsAlive);
        Assert.False(second.IsAlive);
        Assert.True(second.CanRestart);
        Assert.False(first.CanRemoveSubTab);
    }

    [Fact]
    public void LauncherAlsoFlattensDiskConfigAndUsesParentsFolderForChildren()
    {
        var cfg = new AppConfig { Tabs = [new() { Name = "main", Directory = "~/a", Enabled = false, SubTabs = [new() { Name = "child", Directory = "~/wrong" }] }, new() { Name = "next" }] };
        Launcher.TerminalRequest? result = null;
        Assert.Equal("", Launcher.Launch(cfg, r => result = r));
        Assert.Equal(["child", "next"], result!.Tabs.Select(t => t.Name));
        Assert.Equal("~/a", result.Tabs[0].Directory);
    }

    [Fact]
    public void RecoveryUsesIdentityEvenAfterRenameAndCannotStealAnotherSameNameTab()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "same", Directory = "~/a", SubTabs = [new() { Name = "same" }, new() { Name = "same" }] }] });
        var configs = vm.Tabs.Select(t => t.ToConfig(true)).ToList();
        vm.Tabs[1].Name = "renamed";
        Assert.Same(vm.Tabs[1], vm.Match(configs[1]));
        vm.Tabs[1].LaunchedAs = configs[1];
        Assert.Null(vm.Match(configs[1]));
        Assert.Same(vm.Tabs[2], vm.Match(configs[2]));
        Assert.Null(vm.Match(new() { Id = "deleted-tab", Name = "same", Directory = "~/a" }));
        Assert.Same(vm.Tabs[0], vm.Match(new() { Name = "same", Directory = "~/a" }));
        vm.Tabs[0].LaunchedAs = configs[0];
        Assert.Null(vm.Match(new() { Name = "same", Directory = "~/a" }));
    }

    [Fact]
    public void SharedCliHistoryCannotResumeASiblingsLatestConversation()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Llm = "claude", Directory = "~/a", SubTabs = [new() { Llm = "claude" }] }] });
        var main = vm.Tabs[0];
        var child = vm.Tabs[1];
        main.LaunchedAs = main.ToConfig(true);
        main.SetState(TabState.Running, null);
        main.Model = "another-model";
        Assert.True(main.IsChanged);
        Assert.False(main.RestartResumes);
        main.SetState(TabState.Closed, null);
        Assert.False(main.CanContinueClosed);
        child.Llm = "codex";
        Assert.True(main.CanContinueClosed);
        main.SetState(TabState.Running, null);
        Assert.True(main.RestartResumes);
        child.LaunchedAs = new() { Llm = "claude" };
        Assert.False(main.RestartResumes);
    }

    [Fact]
    public void DuplicateIdsAreRepairedAndRemovingAClosedChildKeepsItsSiblings()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Id = "same", SubTabs = [new() { Id = "same" }, new() { Id = "same" }] }] });
        Assert.Equal(3, vm.Tabs.Select(t => t.Id).Distinct().Count());
        var first = vm.Tabs[1];
        var last = vm.Tabs[2];
        Assert.True(vm.RemoveSubTab(first));
        Assert.Equal(2, vm.Tabs.Count);
        Assert.Same(last, vm.Tabs[1]);
        Assert.Single(Assert.Single(ConfigStore.Load().Tabs).SubTabs);
        Assert.False(vm.RemoveSubTab(vm.Tabs[0]));
    }

    [Fact]
    public void OnlyTabsNeverOpenedOfferStartAndRowsWithRestartDoNot()
    {
        var vm = new MainViewModel(new AppConfig { Notifications = false, Tabs = [new() { Name = "A" }, new() { Name = "B", Enabled = false }] });
        var (a, b) = (vm.Tabs[0], vm.Tabs[1]);
        // Before any start every row can start alone, ticked or not, and the status column shows only ▷.
        Assert.All(vm.Tabs, t => Assert.True(t.CanStart && t.ShowStatusColumn && !t.HasStatus));
        Assert.Equal(Loc.Format("tab.start.name", "A"), a.StartName);
        a.LaunchedAs = a.ToConfig(forLaunch: true);
        foreach (var state in new[] { TabState.Starting, TabState.Running, TabState.Closed, TabState.CliExited, TabState.NotStarted, TabState.Lost })
        {
            a.SetState(state, null);
            Assert.False(a.CanStart); // Opened once: ↻ (or nothing while it runs), never ▷ as well.
            Assert.True(a.ShowStatusColumn);
        }
        Assert.True(a.CanRestart);
        Assert.True(b.CanStart);
    }

    [Fact]
    public void StartTabOpensOnlyThatNewSubtabInTheRunningSessionsWindow()
    {
        var name = "start-one-" + Guid.NewGuid().ToString("N");
        var vm = new MainViewModel(new AppConfig { Notifications = false, Tabs = [new() { Name = name, Directory = "~/alpha" }, new() { Name = "idle-" + name, Enabled = false }] });
        var project = vm.Tabs[0];
        var idle = vm.Tabs[1];
        Assert.True(vm.Launch());
        var first = Assert.Single(TestTerminal.For(name));
        Assert.False(project.CanStart);
        var child = vm.AddSubTab(project);
        child.Name = "child-" + name;
        child.Llm = "codex";
        Assert.True(child.Enabled); // A new subtab inherits the project's tick: Start would also open it.
        Assert.True(child.CanStart && child.ShowStatusColumn);
        child.Enabled = false; // ▷ ignores the tick.

        vm.StartTab(child);
        var request = Assert.Single(TestTerminal.For(child.Name));
        Assert.Equal([child.Name], request.Tabs.Select(t => t.Name));
        Assert.Equal("~/alpha", request.Tabs[0].Directory);
        Assert.Equal("codex", request.Tabs[0].Llm);
        Assert.Equal(first.Window, request.Window); // Joins the open terminal window.
        Assert.NotEqual("new", request.Window);
        Assert.Single(request.Tracks);
        Assert.Single(TestTerminal.For(name)); // The running project is not opened again.
        Assert.Empty(TestTerminal.For(idle.Name)); // Nor is the other unticked tab.
        Assert.False(child.Enabled);
        Assert.True(child.IsAlive);
        Assert.False(child.CanStart);
        Assert.True(idle.CanStart);

        vm.StartTab(child); // A second click while it starts opens nothing more.
        Assert.Single(TestTerminal.For(child.Name));
    }

    [Fact]
    public void StartTabBeforeAnySessionOpensOnlyThatTabInANewWindow()
    {
        var name = "start-first-" + Guid.NewGuid().ToString("N");
        var vm = new MainViewModel(new AppConfig { Notifications = false, Tabs = [new() { Name = "other-" + name }, new() { Name = name, Enabled = false }] });
        vm.StartTab(vm.Tabs[1]);
        var request = Assert.Single(TestTerminal.For(name));
        Assert.Equal([name], request.Tabs.Select(t => t.Name));
        Assert.Empty(TestTerminal.For("other-" + name));
        Assert.True(vm.Tabs[0].CanStart);
        Assert.Equal(1, vm.ToStartCount); // Start still opens the ticked tab, now joining the same window.
        Assert.True(vm.Launch());
        Assert.Equal(request.Window, Assert.Single(TestTerminal.For("other-" + name)).Window);
    }
}
