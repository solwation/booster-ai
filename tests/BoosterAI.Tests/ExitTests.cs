using Avalonia.Controls;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>Exiting BoosterAI with tabs open (#393): the question, its three choices and what each one does.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ExitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-exit-" + Guid.NewGuid().ToString("N"));
    private readonly bool _supported = TerminalHider.Supported;

    public ExitTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        TerminalHider.Supported = true;
    }

    public void Dispose()
    {
        TerminalHider.Supported = _supported;
        TestFolder.Delete(_root);
    }

    /// <summary>Two running tabs in one session window, as a Start leaves them; nothing runs for real.</summary>
    private (MainViewModel Vm, List<string> Calls) Running(bool? headless = null)
    {
        var vm = new MainViewModel(new AppConfig
        {
            Notifications = false,
            Tabs = [new() { Name = "Atlas", Directory = "~/atlas", Llm = "claude", Enabled = true }, new() { Name = "Boreal", Directory = "~/boreal", Llm = Catalog.ShellOnly, Enabled = true }],
        });
        var session = new TabSession(Path.Combine(_root, "sessions"), new DateTime(2026, 12, 7, 9, 0, 0));
        foreach (var (tab, i) in vm.Tabs.Select((t, i) => (t, i)))
        {
            tab.Session = session;
            tab.Track = new TabTrack("lib", session.Directory, "tab" + (i + 1), Headless: headless);
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null);
        }
        var calls = new List<string>();
        var open = true;
        vm.TerminalHider.Find = name => open && name == session.WindowName ? 5 : 0;
        vm.TerminalHider.IsVisible = _ => false;
        vm.TerminalHider.Show = h => calls.Add("show " + h);
        vm.TerminalHider.Hide = h => calls.Add("hide " + h);
        vm.TerminalHider.Close = h => { calls.Add("close " + h); open = false; };
        vm.TerminalHider.CloseEvery = TimeSpan.FromMilliseconds(5);
        vm.ExitWindowGrace = TimeSpan.FromMilliseconds(30);
        return (vm, calls);
    }

    private static Task<ChoiceAnswer> Answer(ChoiceAnswer answer, List<ChoiceQuestion> asked, ChoiceQuestion question)
    {
        asked.Add(question);
        return Task.FromResult(answer);
    }

    [Fact]
    public void TheQuestionOffersMinimizeAsTheDefaultThenQuitAndCancel()
    {
        var q = ChoiceQuestion.Exit();
        Assert.Equal(Loc.Get("exit.question"), q.Heading);
        Assert.Equal(Loc.Get("exit.body"), q.Body);
        Assert.Equal(Loc.Get("exit.minimize"), q.Confirm); // the primary button, and the default
        Assert.True(q.ConfirmIsDefault);
        Assert.Equal(Loc.Get("exit.quit"), q.Alternative);
        Assert.Equal(Loc.Get("cancel"), q.Cancel);
    }

    [Fact]
    public void TheSwedishQuestionSaysTheAgentsStopWorking()
    {
        var sv = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "BoosterAI", "Resources", "Strings.sv.json"))).RootElement;
        Assert.Equal("Vill du verkligen avsluta?", sv.GetProperty("exit.question").GetString());
        Assert.StartsWith("Dina agenter slutar då att arbeta.", sv.GetProperty("exit.body").GetString());
        Assert.Equal("Minimera till meddelandefältet", sv.GetProperty("exit.minimize").GetString());
        Assert.Equal("Avsluta", sv.GetProperty("exit.quit").GetString());
        Assert.Equal("Visa WSL-fönstret bakom BoosterAI", sv.GetProperty("settings.showWsl").GetString());
        Assert.False(sv.TryGetProperty("hideWsl.button", out _));
    }

    [Fact]
    public async Task WithoutOpenTabsExitIsImmediateAndAsksNothing()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Enabled = true }] });
        var asked = new List<ChoiceQuestion>();
        Assert.False(vm.AsksBeforeExit);
        Assert.Equal(ExitOutcome.Exit, await vm.RequestExitAsync(q => Answer(ChoiceAnswer.Cancel, asked, q), _ => throw new InvalidOperationException("no close")));
        Assert.Empty(asked);
    }

    [Fact]
    public async Task OnLinuxTheTabsKeepRunningInTheirOwnTerminalSoNothingIsAsked()
    {
        var (vm, _) = Running();
        TerminalHider.Supported = false;
        Assert.False(vm.AsksBeforeExit);
        Assert.Equal(ExitOutcome.Exit, await vm.RequestExitAsync(_ => throw new InvalidOperationException("no question"), _ => throw new InvalidOperationException("no close")));
    }

    [Fact]
    public async Task OnLinuxWithTheTerminalWindowOnTheTabsKeepRunningThereSoNothingIsAsked()
    {
        if (OperatingSystem.IsWindows()) return;
        var (vm, _) = Running();
        Assert.True(vm.AsksBeforeExit); // #566: hidden by default, the tabs run without a window (legacy track without Headless falls back to TerminalsHidden)
        vm.ShowWsl = true;
        Assert.False(vm.AsksBeforeExit);
        Assert.Equal(ExitOutcome.Exit, await vm.RequestExitAsync(_ => throw new InvalidOperationException("no question"), _ => throw new InvalidOperationException("no close")));
    }

    [Fact]
    public async Task OnLinuxAHeadlessTabStillAsksBeforeExitAfterTurningShowWslOn()
    {
        if (OperatingSystem.IsWindows()) return;
        var (vm, _) = Running(headless: true);
        Assert.True(vm.AsksBeforeExit);
        vm.ShowWsl = true;
        Assert.True(vm.AsksBeforeExit); // #576: toggling ShowWsl does not move already-running headless tabs into a terminal window
        var asked = new List<ChoiceQuestion>();
        Assert.Equal(ExitOutcome.Stay, await vm.RequestExitAsync(q => Answer(ChoiceAnswer.Cancel, asked, q), _ => throw new InvalidOperationException("no close")));
        Assert.Single(asked);
    }

    [Fact]
    public async Task OnLinuxATerminalWindowTabDoesNotAskBeforeExitAfterTurningShowWslOff()
    {
        if (OperatingSystem.IsWindows()) return;
        var (vm, _) = Running(headless: false);
        vm.ShowWsl = true;
        Assert.False(vm.AsksBeforeExit);
        vm.ShowWsl = false;
        Assert.False(vm.AsksBeforeExit); // #576: tabs already running in a visible terminal window stay there and do not prompt on exit
        Assert.Equal(ExitOutcome.Exit, await vm.RequestExitAsync(_ => throw new InvalidOperationException("no question"), _ => throw new InvalidOperationException("no close")));
    }

    [Fact]
    public async Task OnLinuxMixedTabsAskBeforeExitOnlyWhileAHeadlessTabIsOpen()
    {
        if (OperatingSystem.IsWindows()) return;
        var (vm, _) = Running(headless: false);
        vm.Tabs[0].Track = vm.Tabs[0].Track! with { Headless = true };
        vm.ShowWsl = true;
        Assert.True(vm.AsksBeforeExit);
        vm.ShowWsl = false;
        Assert.True(vm.AsksBeforeExit);
        // Once the headless tab closes, only the visible-terminal tab remains open, so quitting asks nothing.
        vm.Tabs[0].SetState(TabState.Closed, 0);
        Assert.False(vm.AsksBeforeExit);
        Assert.Equal(ExitOutcome.Exit, await vm.RequestExitAsync(_ => throw new InvalidOperationException("no question"), _ => throw new InvalidOperationException("no close")));
    }

    [Fact]
    public void HeadlessFlagRoundTripsThroughFlagsFileAndIsBackwardsCompatible()
    {
        var plain = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
        Assert.Equal("update-clis=0 auto-clear=0 logo=1 status-channel=0\n", TabSession.FormatFlags(plain));
        Assert.Null(TabSession.ParseFlags("update-clis=0 auto-clear=0 logo=1 status-channel=0\n", plain)!.Headless);

        var headless = plain with { Headless = true };
        Assert.Equal("update-clis=0 auto-clear=0 logo=1 status-channel=0 headless=1\n", TabSession.FormatFlags(headless));
        Assert.Equal(headless, TabSession.ParseFlags(TabSession.FormatFlags(headless), plain));

        var windowed = plain with { Headless = false };
        Assert.Equal("update-clis=0 auto-clear=0 logo=1 status-channel=0 headless=0\n", TabSession.FormatFlags(windowed));
        Assert.Equal(windowed, TabSession.ParseFlags(TabSession.FormatFlags(windowed), plain));

        var session = new TabSession(Path.Combine(_root, "sessions"), new DateTime(2026, 12, 15, 10, 0, 0));
        var t1 = session.NewTrack(headless: true)!;
        var t2 = session.NewTrack(headless: false)!;
        var t3 = session.NewTrack()!;
        var reopened = TabSession.Open(session.Directory);
        Assert.True(reopened.Track(t1.Id).Headless);
        Assert.False(reopened.Track(t2.Id).Headless);
        Assert.Null(reopened.Track(t3.Id).Headless);
    }

    [Fact]
    public void OnLinuxALegacySessionWithoutHeadlessFlagFallsBackToTerminalsHidden()
    {
        if (OperatingSystem.IsWindows()) return;
        var sessionsRoot = Path.Combine(_root, "legacy-sessions");
        var atlas = new TabConfig { Id = "atlas", Name = "Atlas", Directory = "~/atlas", Llm = "claude", Enabled = true };
        var session = new TabSession(sessionsRoot, new DateTime(2026, 12, 15, 10, 0, 0));
        var track = session.NewTrack()!; // legacy: no headless flag written
        session.SaveTab(track.Id, atlas);
        File.WriteAllText(Path.Combine(session.Directory, track.Id + ".log"), "1 start pid=10 starttime=100\n2 cli-start\n");

        using var vm = new MainViewModel(new AppConfig { Notifications = false, ShowWsl = false, Tabs = [atlas] });
        var rejoined = Assert.Single(vm.RestoreTabs(TabSession.FindRunning(sessionsRoot, pid => pid == 10 ? 100L : null)));
        Assert.Null(rejoined.Track!.Headless);
        Assert.True(vm.AsksBeforeExit);
        vm.ShowWsl = true;
        Assert.False(vm.AsksBeforeExit);
    }

    [Fact]
    public void OnLinuxStartedTabsPersistHeadlessPerTabAcrossRejoinAndInPlaceRestart()
    {
        if (OperatingSystem.IsWindows() || !Launcher.CanRunHeadless()) return;
        var atlas = new TabConfig { Id = "atlas-576", Name = "Atlas", Directory = "~/atlas", Llm = "claude", Enabled = true };
        var boreal = new TabConfig { Id = "boreal-576", Name = "Boreal", Directory = "~/boreal", Llm = Catalog.ShellOnly, Enabled = true };
        using var vm = new MainViewModel(new AppConfig { Notifications = false, ShowWsl = false, Tabs = [atlas, boreal] })
        {
            StopTabForeground = (_, _) => { },
        };
        string? createdSessionDir = null;
        try
        {
            // Start Atlas headless (ShowWsl = false), then toggle ShowWsl = true and start Boreal in a visible terminal window.
            vm.StartTab(vm.Tabs[0]);
            var atlasRow = vm.Tabs[0];
            Assert.True(atlasRow.Track!.Headless);
            createdSessionDir = atlasRow.Session!.Directory;

            vm.ShowWsl = true;
            vm.StartTab(vm.Tabs[1]);
            var borealRow = vm.Tabs[1];
            Assert.Same(atlasRow.Session, borealRow.Session);
            Assert.False(borealRow.Track!.Headless);
            Assert.True(vm.AsksBeforeExit); // Atlas is still headless even though ShowWsl is now on

            // In-place restart on Atlas keeps Headless = true even while ShowWsl is on.
            File.WriteAllText(Path.Combine(createdSessionDir, atlasRow.Track.Id + ".log"), "1 start pid=11 starttime=111\n2 cli-start\n");
            File.WriteAllText(Path.Combine(createdSessionDir, borealRow.Track.Id + ".log"), "1 start pid=12 starttime=222\n2 cli-start\n");
            atlasRow.ShellPid = 11;
            atlasRow.SetState(TabState.Running, null);
            atlasRow.Model = "claude-sonnet-4-6";
            vm.RestartChanged(atlasRow);
            Assert.True(atlasRow.Track!.Headless);
            Assert.True(TabSession.Open(createdSessionDir).Track(atlasRow.Track.Id).Headless);

            // Copy the session into an isolated root so FindRunning rejoins only this test's tabs.
            var copyRoot = Path.Combine(_root, "rejoin-sessions");
            var copyDir = Path.Combine(copyRoot, Path.GetFileName(createdSessionDir));
            Directory.CreateDirectory(copyDir);
            foreach (var file in Directory.GetFiles(createdSessionDir))
                File.Copy(file, Path.Combine(copyDir, Path.GetFileName(file)));

            // Rejoin both tabs with ShowWsl = true: still asks because Atlas was started headless.
            using var vmBoth = new MainViewModel(new AppConfig
            {
                Notifications = false,
                ShowWsl = true,
                Tabs = [ConfigStore.Copy(new AppConfig { Tabs = [atlas] }).Tabs[0], ConfigStore.Copy(new AppConfig { Tabs = [boreal] }).Tabs[0]],
            });
            var rejoinedBoth = vmBoth.RestoreTabs(TabSession.FindRunning(copyRoot, pid => pid == 11 ? 111L : pid == 12 ? 222L : null));
            Assert.Equal(2, rejoinedBoth.Count);
            Assert.True(vmBoth.Tabs[0].Track!.Headless);
            Assert.False(vmBoth.Tabs[1].Track!.Headless);
            Assert.True(vmBoth.AsksBeforeExit);

            // Rejoin only the visible-terminal tab with ShowWsl = false: does not ask.
            using var vmWindowedOnly = new MainViewModel(new AppConfig
            {
                Notifications = false,
                ShowWsl = false,
                Tabs = [ConfigStore.Copy(new AppConfig { Tabs = [atlas] }).Tabs[0], ConfigStore.Copy(new AppConfig { Tabs = [boreal] }).Tabs[0]],
            });
            vmWindowedOnly.RestoreTabs(TabSession.FindRunning(copyRoot, pid => pid == 12 ? 222L : null));
            Assert.False(vmWindowedOnly.Tabs[0].HasOpenTerminal);
            Assert.False(vmWindowedOnly.Tabs[1].Track!.Headless);
            Assert.False(vmWindowedOnly.AsksBeforeExit);
        }
        finally
        {
            if (createdSessionDir is not null) TestFolder.Delete(createdSessionDir);
        }
    }

    [Theory]
    [InlineData(ChoiceAnswer.Confirm, ExitOutcome.Minimize)]
    [InlineData(ChoiceAnswer.Cancel, ExitOutcome.Stay)]
    public async Task MinimizeAndCancelLeaveTheTabsAndTheirWindowAlone(ChoiceAnswer answer, ExitOutcome expected)
    {
        var (vm, calls) = Running();
        var asked = new List<ChoiceQuestion>();
        Assert.True(vm.AsksBeforeExit);
        Assert.Equal(expected, await vm.RequestExitAsync(q => Answer(answer, asked, q), _ => throw new InvalidOperationException("no close")));
        Assert.Equal(Loc.Get("exit.question"), Assert.Single(asked).Heading);
        Assert.Null(vm.ClosingAll);
        Assert.Empty(calls);
        Assert.All(vm.Tabs, t => Assert.True(t.IsRunning));
    }

    [Fact]
    public async Task QuitClosesEveryTabThroughCloseAllThenTheirWindowAndNeverShowsIt()
    {
        var (vm, calls) = Running();
        CloseAllOperation? closing = null;
        var outcome = await vm.RequestExitAsync(q => Task.FromResult(ChoiceAnswer.Alternative), operation =>
        {
            closing = operation;
            operation.ShowSample(); // started, without process control
            foreach (var t in operation.Tabs) t.Phase = ClosePhase.Closed;
            operation.Cancel(); // ends it as the last closed tab does: not active any more
            return Task.CompletedTask;
        });
        Assert.Equal(ExitOutcome.Exit, outcome);
        Assert.NotNull(closing);
        Assert.Equal(["Atlas", "Boreal"], closing!.Tabs.Select(t => t.Name));
        Assert.Equal(["close 5"], calls); // the hidden window that was still there is closed, never shown
    }

    [Fact]
    public async Task ACancelledOrUnfinishedCloseKeepsBoosterAIOpenWithItsWindowHidden()
    {
        var (vm, calls) = Running();
        var outcome = await vm.RequestExitAsync(q => Task.FromResult(ChoiceAnswer.Alternative), operation =>
        {
            operation.ShowSample(); // one tab saving, one failed
            operation.Cancel(); // Cancel in the progress dialog
            return Task.CompletedTask;
        });
        Assert.Equal(ExitOutcome.Stay, outcome);
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData(WindowCloseReason.WindowClosing, false, false, true)] // the close button or Alt+F4
    [InlineData(WindowCloseReason.WindowClosing, true, false, false)] // After Start's Close
    [InlineData(WindowCloseReason.ApplicationShutdown, true, false, false)] // an update restart's Shutdown
    [InlineData(WindowCloseReason.OSShutdown, false, false, false)]
    [InlineData(WindowCloseReason.WindowClosing, false, true, false)] // already confirmed
    public void OnlyTheUsersOwnCloseAsks(WindowCloseReason reason, bool programmatic, bool quit, bool expected) =>
        Assert.Equal(expected, TrayPolicy.AsksOnClose(reason, programmatic, quit));
}
