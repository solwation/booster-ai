using Avalonia.Automation;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>"Show the tab in the terminal" (#213): the command built for a row, its index, and who gets the action.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalFocusTests : IDisposable
{
    private readonly string _language = Loc.Language;
    private readonly bool _supported = TerminalFocus.Supported;
    public TerminalFocusTests() { Loc.Use("sv"); TerminalFocus.Supported = true; }
    public void Dispose() { Loc.Use(_language); TerminalFocus.Supported = _supported; }

    [Fact]
    public void WindowsBuildsFocusTabForTheSessionWindow()
    {
        var command = TerminalFocus.Build("BoosterAI-20260101-120000", 2, windows: true)!;
        Assert.Equal("wt.exe", command.Exe);
        Assert.Equal(["-w", "BoosterAI-20260101-120000", "focus-tab", "-t", "2"], command.Args);
        Assert.Equal("wt.exe -w BoosterAI-20260101-120000 focus-tab -t 2", TerminalFocus.Describe(command));
    }

    [Fact]
    public void LinuxAndUnknownPositionsBuildNothing()
    {
        Assert.Null(TerminalFocus.Build("BoosterAI-x", 0, windows: false));
        Assert.Null(TerminalFocus.Build("BoosterAI-x", null, windows: true));
        Assert.Null(TerminalFocus.Build("", 0, windows: true));
    }

    private static List<(string Id, string Title)> Own(params (string Id, string Title)[] own) => own.ToList();

    [Fact]
    public void ClosedAndReopenedTabIsFoundWhereTheWindowHasIt()
    {
        // #336: Atlas(tab1) Borealis(tab2) Cirrus(tab3); Borealis closed and reopened as tab4, appended by Windows Terminal.
        var own = Own(("tab1", "Atlas"), ("tab4", "Borealis"), ("tab3", "Cirrus"));
        Assert.Equal(2, TerminalFocus.Locate(["Atlas", "Cirrus", "Borealis"], "tab4", own));
        Assert.Equal(1, TerminalFocus.Locate(["Atlas", "Cirrus", "Borealis"], "tab3", own));
        // ... and after the arrange (#254) moved Cirrus behind it: the start order (tab4 last) no longer says anything.
        Assert.Equal(1, TerminalFocus.Locate(["Atlas", "Borealis", "Cirrus"], "tab4", own));
        Assert.Equal(2, TerminalFocus.Locate(["Atlas", "Borealis", "Cirrus"], "tab3", own));
    }

    [Fact]
    public void HandDraggedAndForeignTabsCountAtTheirRealPlace()
    {
        var own = Own(("tab1", "Atlas"), ("tab2", "Borealis"), ("tab3", "Cirrus"));
        // Cirrus dragged to the front by hand.
        Assert.Equal(0, TerminalFocus.Locate(["Cirrus", "Atlas", "Borealis"], "tab3", own));
        Assert.Equal(2, TerminalFocus.Locate(["Cirrus", "Atlas", "Borealis"], "tab2", own));
        // The user's own PowerShell tab between them, and a tab whose CLI set its own title for a moment: both still count.
        string[] window = ["Atlas", "Windows PowerShell", "✳ Claude Code", "Cirrus"];
        Assert.Equal(3, TerminalFocus.Locate(window, "tab3", own));
        Assert.Null(TerminalFocus.Locate(window, "tab2", own)); // Borealis's title is not in the window: not certain
    }

    [Fact]
    public void EqualTitlesAreMatchedInTheLastKnownOrderAndAForeignTwinIsNotGuessed()
    {
        // Two subtabs of different projects both named "review", last known as tab5 then tab2.
        var own = Own(("tab5", "review"), ("tab2", "review"), ("tab1", "Atlas"));
        Assert.Equal(1, TerminalFocus.Locate(["Atlas", "review", "review"], "tab5", own));
        Assert.Equal(2, TerminalFocus.Locate(["Atlas", "review", "review"], "tab2", own));
        // A tab the user opened shares Atlas's title: either could be it, so nothing is focused.
        Assert.Null(TerminalFocus.Locate(["Atlas", "Atlas", "review", "review"], "tab1", own));
        Assert.Equal(2, TerminalFocus.Locate(["Atlas", "Atlas", "review", "review"], "tab5", own));
    }

    [Fact]
    public void RenamedTabIsFoundByEitherName()
    {
        // #281: Atlas was started as Old and shows that name until the status poll retitles it.
        var own = Own(("tab1", "Atlas"), ("tab1", "Old"), ("tab2", "Borealis"));
        Assert.Equal(1, TerminalFocus.Locate(["Borealis", "Old"], "tab1", own));
        Assert.Equal(1, TerminalFocus.Locate(["Borealis", "Atlas"], "tab1", own));
    }

    /// <summary>The window of #341 after the arrange: Codex titles lunden-3d-apartment "spinner thread | project".</summary>
    private static readonly List<(string Id, string Title)> IssueTabs =
        Own(("tab23", "mlqs-controlled-llm"), ("tab24", "lunden-3d-apartment"), ("tab25", "kvarteret-lunden"), ("tab21", "booster-ai"), ("tab22", "untappdbolaget"));

    private static TerminalFocus.Request IssueRequest(string id, params string?[] saved) =>
        new("BoosterAI-20261127-170718", id, IssueTabs, saved, ["tab21", "tab22", "tab23", "tab24", "tab25"]);

    [Fact]
    public void AgentTitledTabOfTheReportIsShown()
    {
        // #341: the click on lunden-3d-apartment did nothing; its title ends with its name after " | ".
        string[] titles = ["mlqs-controlled-llm", "⠙ /orkester | lunden-3d-apartment", "kvarteret-lunden", "booster-ai", "untappdbolaget"];
        var resolution = TerminalFocus.Resolve(IssueRequest("tab24", "tab23", null, "tab25", "tab21", "tab22"), _ => new(titles, 0), windows: true);
        Assert.Equal(["-w", "BoosterAI-20261127-170718", "focus-tab", "-t", "1"], resolution.Command!.Args);
        Assert.Equal(["tab23", "tab24", "tab25", "tab21", "tab22"], resolution.Seen); // the "-" in the saved order is repaired
        Assert.Equal(3, TerminalFocus.Locate(titles, "tab21", IssueTabs));
        // booster-ai is never found by a booster-ai-docs title.
        Assert.Null(TerminalFocus.Locate(["mlqs-controlled-llm", "⠙ t | booster-ai-docs"], "tab21", IssueTabs));
    }

    [Fact]
    public void AgentTitlesAreCertainOnlyWhenNoOtherTabCouldBeIt()
    {
        var own = Own(("tab1", "booster-ai"), ("tab2", "docs"));
        // The exact title wins: a Codex subtab in the same folder that shows the project's name does not make it uncertain.
        Assert.Equal(1, TerminalFocus.Locate(["⠙ t | booster-ai", "booster-ai", "docs"], "tab1", own));
        // Found by its agent's title alone.
        Assert.Equal(0, TerminalFocus.Locate(["⠙ t | booster-ai", "docs"], "tab1", own));
        Assert.Equal(2, TerminalFocus.Locate(["⠙ t | booster-ai", "docs", "booster-ai"], "tab1", own));
        // Two titles end with booster-ai (a foreign tab or another agent in the folder): either could be it.
        Assert.Null(TerminalFocus.Locate(["⠙ t | booster-ai", "⠹ u | booster-ai", "docs"], "tab1", own));
    }

    [Fact]
    public void ShowFillsInAnUnrecognisedTabFromTheSavedOrderOnlyWhenCertain()
    {
        // #338/#341: lunden-3d-apartment's title has no name at all; the saved order has it at 1 and the window its shape.
        string[] titles = ["mlqs-controlled-llm", "⠙ /orkester", "kvarteret-lunden", "booster-ai", "untappdbolaget"];
        var filled = TerminalFocus.Resolve(IssueRequest("tab24", "tab23", "tab24", "tab25", "tab21", "tab22"), _ => new(titles, 0), windows: true);
        Assert.Equal(["-w", "BoosterAI-20261127-170718", "focus-tab", "-t", "1"], filled.Command!.Args);
        Assert.Equal(["tab23", "tab24", "tab25", "tab21", "tab22"], filled.Seen);
        // The report's saved order (tab23,-,tab25,tab21,tab22) has no place for it: no guess.
        var unknown = TerminalFocus.Resolve(IssueRequest("tab24", "tab23", null, "tab25", "tab21", "tab22"), _ => new(titles, 0), windows: true);
        Assert.Null(unknown.Command);
        Assert.Null(unknown.Seen);
        // A recognised tab where the saved order does not have it (dragged by hand): no fill-in either.
        string[] dragged = ["kvarteret-lunden", "⠙ /orkester", "mlqs-controlled-llm", "booster-ai", "untappdbolaget"];
        Assert.Null(TerminalFocus.Resolve(IssueRequest("tab24", "tab23", "tab24", "tab25", "tab21", "tab22"), _ => new(dragged, 0), windows: true).Command);
        // Another tab still shows its exact name at its real place.
        Assert.Equal(["-w", "BoosterAI-20261127-170718", "focus-tab", "-t", "0"],
            TerminalFocus.Resolve(IssueRequest("tab25", "tab23", "tab24", "tab25", "tab21", "tab22"), _ => new(dragged, 0), windows: true).Command!.Args);
    }

    [Fact]
    public void WithoutSnapshotOnlyASavedPositionIsUsed()
    {
        // Saved: Atlas, a foreign tab, Borealis(tab2, since closed), Cirrus.
        string?[] saved = ["tab1", null, "tab2", "tab3"];
        Assert.Equal(2, TerminalFocus.Saved(saved, ["tab1", "tab3", "tab4"], "tab3"));
        Assert.Null(TerminalFocus.Saved(saved, ["tab1", "tab3", "tab4"], "tab4")); // no recorded position: no start-order guess
        Assert.Null(TerminalFocus.Saved([], ["tab1"], "tab1"));
    }

    [Fact]
    public void ResolvePrefersTheSnapshotAndKeepsWhatItSaw()
    {
        var request = new TerminalFocus.Request("BoosterAI-x", "tab4", Own(("tab1", "Atlas"), ("tab4", "Borealis"), ("tab3", "Cirrus")),
            ["tab1", "tab4", "tab3"], ["tab1", "tab4", "tab3"]);
        // The saved order says 1, the window (Borealis dragged last, a foreign tab first) says 3.
        var seen = TerminalFocus.Resolve(request, _ => new(["pwsh", "Atlas", "Cirrus", "Borealis"], 0), windows: true);
        Assert.Equal(["-w", "BoosterAI-x", "focus-tab", "-t", "3"], seen.Command!.Args);
        Assert.Equal([null, "tab1", "tab3", "tab4"], seen.Seen);
        // Not in the window: no command, and an incomplete view is not kept.
        var missing = TerminalFocus.Resolve(request, _ => new(["Atlas", "Cirrus"], 0), windows: true);
        Assert.Null(missing.Command);
        Assert.Null(missing.Seen);
        // No snapshot: the saved order.
        Assert.Equal(["-w", "BoosterAI-x", "focus-tab", "-t", "1"], TerminalFocus.Resolve(request, _ => null, windows: true).Command!.Args);
        // Off Windows nothing is read or built.
        Assert.Null(TerminalFocus.Resolve(request, _ => throw new InvalidOperationException(), windows: false).Command);
    }

    [Fact]
    public void RowCommandUsesItsSessionsLiveTabsOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "bs-focus-" + Guid.NewGuid().ToString("N"));
        try
        {
            var session = new TabSession(root, new DateTime(2026, 1, 1, 12, 0, 0));
            var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas" }, new() { Name = "Borealis" }, new() { Name = "Cirrus" }] });
            for (var i = 0; i < 3; i++) { vm.Tabs[i].Session = session; vm.Tabs[i].Track = session.Track("tab" + (i + 1)); }
            session.WindowOrder = ["tab1", "tab2", "tab3"]; // no snapshot in tests: the saved order
            vm.Tabs[0].SetState(TabState.Closed, null);
            vm.Tabs[1].SetState(TabState.Running, null);
            vm.Tabs[2].SetState(TabState.Running, null);
            Assert.False(vm.Tabs[0].CanShowTerminal);
            Assert.True(vm.Tabs[2].CanShowTerminal);
            // Windows-only: the command itself is built for Windows only; on Linux the row builds none.
            var command = vm.Tabs[2].ShowTerminalCommand;
            if (OperatingSystem.IsWindows()) Assert.Equal(["-w", session.WindowName, "focus-tab", "-t", "1"], command!.Args);
            else Assert.Null(command);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void NeverStartedClosedAndUnsupportedRowsDoNotOfferIt()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas" }] });
        var tab = vm.Tabs[0];
        Assert.False(tab.CanShowTerminal);
        tab.SetState(TabState.Running, null);
        Assert.True(tab.CanShowTerminal);
        tab.SetState(TabState.Closed, null);
        Assert.False(tab.CanShowTerminal);
        tab.SetState(TabState.Running, null);
        TerminalFocus.Supported = false;
        Assert.False(tab.CanShowTerminal);
    }

    [Fact]
    public void TextsExistInBothLanguages()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas" }] });
        Assert.Null(vm.Tabs[0].ShowTerminalHelp); // never started: no terminal tab to show
        vm.Tabs[0].SetState(TabState.Running, null);
        Assert.Equal("Enter visar Atlas i terminalen", vm.Tabs[0].ShowTerminalHelp);
        Loc.Use("en");
        Assert.Equal("Enter shows Atlas in the terminal", vm.Tabs[0].ShowTerminalHelp);
    }

    /// <summary>
    /// The focus tests below cover Windows Terminal's path, so their configs show the WSL window (#393: <c>ShowWsl</c>, off by
    /// default). With the default the window is hidden and a click opens the terminal view instead, with no wt command.
    /// </summary>
    [Fact]
    public async Task WithTheDefaultHiddenWindowAClickOpensTheTerminalViewAndRunsNoCommand()
    {
        var root = Path.Combine(Path.GetTempPath(), "bs-focus-" + Guid.NewGuid().ToString("N"));
        var ran = new List<TerminalFocus.Command>();
        var previous = TerminalFocus.Run;
        var hider = TerminalHider.Supported;
        try
        {
            TerminalFocus.Run = ran.Add;
            TerminalHider.Supported = true; // as on Windows, on every platform
            var session = new TabSession(root, new DateTime(2026, 1, 1, 12, 0, 1));
            var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas" }] });
            vm.TerminalHider.Find = _ => 0;
            var tab = vm.Tabs[0];
            tab.Session = session; tab.Track = session.Track("tab1");
            tab.SetState(TabState.Running, null);
            session.WindowOrder = ["tab1"];
            var opened = new List<TabViewModel>();
            vm.EmbeddedTerminalRequested += opened.Add;
            Assert.True(vm.TerminalsHidden);
            Assert.True(vm.ShowTerminal(tab));
            await vm.ShowTask;
            Assert.Equal([tab], opened);
            Assert.Empty(ran);
        }
        finally { TerminalFocus.Run = previous; TerminalHider.Supported = hider; Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ClickRunsTheCommandOnWindows()
    {
        var root = Path.Combine(Path.GetTempPath(), "bs-focus-" + Guid.NewGuid().ToString("N"));
        var ran = new List<TerminalFocus.Command>();
        var previous = TerminalFocus.Run;
        try
        {
            TerminalFocus.Run = ran.Add;
            var session = new TabSession(root, new DateTime(2026, 1, 1, 12, 0, 1));
            var vm = new MainViewModel(new AppConfig { ShowWsl = true, Tabs = [new() { Name = "Atlas" }] });
            var tab = vm.Tabs[0];
            tab.Session = session; tab.Track = session.Track("tab1");
            tab.SetState(TabState.Running, null);
            session.WindowOrder = ["tab1"];
            Assert.Equal(OperatingSystem.IsWindows(), vm.ShowTerminal(tab));
            await vm.ShowTask;
            Assert.Equal(OperatingSystem.IsWindows() ? 1 : 0, ran.Count);
        }
        finally { TerminalFocus.Run = previous; Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ClickAfterCloseReopenAndHandDragFocusesTheRealTab()
    {
        var root = Path.Combine(Path.GetTempPath(), "bs-focus-" + Guid.NewGuid().ToString("N"));
        var ran = new List<TerminalFocus.Command>();
        var (run, read, windows) = (TerminalFocus.Run, TerminalOrder.Read, TerminalFocus.Windows);
        try
        {
            TerminalFocus.Run = ran.Add;
            TerminalFocus.Windows = true;
            var session = new TabSession(root, new DateTime(2026, 1, 1, 12, 0, 2));
            var vm = new MainViewModel(new AppConfig { ShowWsl = true, Tabs = [new() { Name = "Atlas" }, new() { Name = "Borealis" }, new() { Name = "Cirrus" }] });
            // Borealis was closed and reopened as tab4; the saved order still has it appended last.
            string[] ids = ["tab1", "tab4", "tab3"];
            for (var i = 0; i < 3; i++)
            {
                vm.Tabs[i].Session = session;
                vm.Tabs[i].Track = session.Track(ids[i]);
                vm.Tabs[i].SetState(TabState.Running, null);
            }
            session.WindowOrder = ["tab1", "tab3", "tab4"];
            // The window as it really is: arranged (#254), then Atlas dragged last by hand and a PowerShell tab opened first.
            TerminalOrder.Read = _ => new(["Windows PowerShell", "Borealis", "Cirrus", "Atlas"], 1);
            Assert.True(vm.ShowTerminal(vm.Tabs[1]));
            await vm.ShowTask;
            Assert.Equal(["-w", session.WindowName, "focus-tab", "-t", "1"], Assert.Single(ran).Args);
            Assert.Equal([null, "tab4", "tab3", "tab1"], session.WindowOrder);
            ran.Clear();
            Assert.True(vm.ShowTerminal(vm.Tabs[0]));
            await vm.ShowTask;
            Assert.Equal(["-w", session.WindowName, "focus-tab", "-t", "3"], Assert.Single(ran).Args);

            // Cirrus shows its CLI's title for a moment, without its name: the window has the saved shape, so the saved
            // order says which tab it is (#338, #341).
            var notFound = new List<TabViewModel>();
            vm.TerminalNotFound += notFound.Add;
            ran.Clear();
            TerminalOrder.Read = _ => new(["Windows PowerShell", "Borealis", "✳ Claude Code", "Atlas"], 1);
            Assert.True(vm.ShowTerminal(vm.Tabs[2]));
            await vm.ShowTask;
            Assert.Equal(["-w", session.WindowName, "focus-tab", "-t", "2"], Assert.Single(ran).Args);
            Assert.Empty(notFound);

            // ... but with another tab the user opened, it is not certain: nothing is focused, the status line says so,
            // the row's status popup opens with the explanation (#341) and the saved order stays.
            ran.Clear();
            TerminalOrder.Read = _ => new(["Windows PowerShell", "Borealis", "✳ Claude Code", "Atlas", "pwsh"], 1);
            Assert.True(vm.ShowTerminal(vm.Tabs[2]));
            await vm.ShowTask;
            Assert.Empty(ran);
            Assert.Equal("Hittade inte Cirrus i terminalfönstret, så ingen flik visades. Fliken kan ha en annan titel just nu eller dela namn med en annan flik; försök igen om en stund.", vm.Status);
            Assert.Same(vm.Tabs[2], Assert.Single(notFound));
            Assert.True(vm.Tabs[2].HasShowTerminalProblem);
            Assert.StartsWith("Kunde inte visa Cirrus i terminalen", vm.Tabs[2].ShowTerminalProblem);
            Assert.Equal([null, "tab4", "tab3", "tab1"], session.WindowOrder);

            // No snapshot (no owned window): the saved order, which now knows the dragged tabs.
            TerminalOrder.Read = _ => null;
            Assert.True(vm.ShowTerminal(vm.Tabs[2]));
            await vm.ShowTask;
            Assert.Equal(["-w", session.WindowName, "focus-tab", "-t", "2"], Assert.Single(ran).Args);
            Assert.False(vm.Tabs[2].HasShowTerminalProblem); // a later show clears the explanation
            Assert.Single(notFound);
        }
        finally
        {
            (TerminalFocus.Run, TerminalOrder.Read, TerminalFocus.Windows) = (run, read, windows);
            Directory.Delete(root, recursive: true);
        }
    }
    [Fact]
    public async Task AFailedReadExplainsTheClickInsteadOfDoingNothing()
    {
        var root = Path.Combine(Path.GetTempPath(), "bs-focus-" + Guid.NewGuid().ToString("N"));
        var ran = new List<TerminalFocus.Command>();
        var (run, read, windows) = (TerminalFocus.Run, TerminalOrder.Read, TerminalFocus.Windows);
        try
        {
            TerminalFocus.Run = ran.Add;
            TerminalFocus.Windows = true;
            var session = new TabSession(root, new DateTime(2026, 1, 1, 12, 0, 3));
            var vm = new MainViewModel(new AppConfig { ShowWsl = true, Tabs = [new() { Name = "Atlas" }] });
            var tab = vm.Tabs[0];
            tab.Session = session; tab.Track = session.Track("tab1");
            tab.SetState(TabState.Running, null);
            session.WindowOrder = ["tab1"];
            var notFound = new List<TabViewModel>();
            vm.TerminalNotFound += notFound.Add;
            // An unexpected failure while reading the window (#343): the click says why it did nothing.
            TerminalOrder.Read = _ => throw new System.Runtime.InteropServices.COMException("automation fault");
            Assert.True(vm.ShowTerminal(tab));
            await vm.ShowTask.ContinueWith(_ => { });
            Assert.Empty(ran);
            Assert.StartsWith("Hittade inte Atlas i terminalfönstret", vm.Status);
            Assert.Same(tab, Assert.Single(notFound));
            Assert.StartsWith("Kunde inte visa Atlas i terminalen", tab.ShowTerminalProblem);
            Assert.Equal(["tab1"], session.WindowOrder);
        }
        finally
        {
            (TerminalFocus.Run, TerminalOrder.Read, TerminalFocus.Windows) = (run, read, windows);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
