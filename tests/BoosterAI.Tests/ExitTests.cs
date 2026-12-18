using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
    public void TheQuestionsMinimizeFollowsTheCloseButtonSetting()
    {
        var taskbar = ChoiceQuestion.Exit(toTray: false); // #657: Exit and Minimize to the taskbar minimize to the taskbar
        Assert.Equal(Loc.Get("exit.minimize.taskbar"), taskbar.Confirm);
        Assert.Equal(Loc.Get("exit.body.taskbar"), taskbar.Body);
        Assert.True(taskbar.ConfirmIsDefault);
        using var vm = new MainViewModel(new AppConfig { Tabs = [], CheckForUpdates = false, CloseButton = CloseButtonPolicy.Tray });
        Assert.Equal(CloseButtonPolicy.TrayPlatform, vm.ExitMinimizesToTray); // the tray only where one exists
        vm.SelectedCloseButton = new CloseButtonChoice(CloseButtonPolicy.Minimize);
        Assert.False(vm.ExitMinimizesToTray);
    }

    [Fact]
    public void TheQuestionOffersMinimizeAsTheDefaultSaveAndQuitCancelAndNonDefaultForceClose()
    {
        var q = ChoiceQuestion.Exit(toTray: true);
        Assert.Equal(Loc.Get("exit.question"), q.Heading);
        Assert.Equal(Loc.Get("exit.body"), q.Body);
        Assert.Equal(Loc.Get("exit.minimize"), q.Confirm); // the primary button, and the default
        Assert.True(q.ConfirmIsDefault);
        Assert.False(q.CancelIsDefault);
        Assert.Equal(Loc.Get("exit.quit"), q.Alternative);
        Assert.Equal(Loc.Get("cancel"), q.Cancel);
        Assert.True(q.HasDanger);
        Assert.Equal(Loc.Get("close.force"), q.Danger);
        Assert.Equal(Loc.Get("exit.force.heading"), q.DangerHeading);
        Assert.Equal(Loc.Get("exit.force.body"), q.DangerBody);
    }

    [Fact]
    public void TheSwedishAndEnglishQuestionsExplainSaveAndQuitAndForceCloseRisk()
    {
        var resources = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "BoosterAI", "Resources");
        var sv = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(resources, "Strings.sv.json"))).RootElement;
        Assert.Equal("Vill du verkligen avsluta?", sv.GetProperty("exit.question").GetString());
        var svBody = sv.GetProperty("exit.body").GetString()!;
        Assert.StartsWith("Dina agenter slutar då att arbeta.", svBody);
        Assert.Contains("Spara och avsluta", svBody);
        Assert.Contains("Stäng alla", svBody);
        Assert.Equal("Minimera till meddelandefältet", sv.GetProperty("exit.minimize").GetString());
        Assert.Equal("Spara och avsluta", sv.GetProperty("exit.quit").GetString());
        Assert.Equal("Vill du inte vänta?", sv.GetProperty("exit.force.heading").GetString());
        var svForceBody = sv.GetProperty("exit.force.body").GetString()!;
        Assert.Contains("Tvångsstäng", svForceBody);
        Assert.Contains("Osparat arbete", svForceBody);
        Assert.Contains("Tvångsstäng", sv.GetProperty("close.force").GetString());
        Assert.Contains("utan att spara", sv.GetProperty("close.forcing").GetString());
        Assert.Equal("Visa WSL-fönstret bakom BoosterAI", sv.GetProperty("settings.showWsl").GetString());
        Assert.False(sv.TryGetProperty("hideWsl.button", out _));

        var en = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(resources, "Strings.en.json"))).RootElement;
        Assert.Equal("Do you really want to quit?", en.GetProperty("exit.question").GetString());
        var enBody = en.GetProperty("exit.body").GetString()!;
        Assert.StartsWith("Your agents will then stop working.", enBody);
        Assert.Contains("Save and quit", enBody);
        Assert.Contains("Close all", enBody);
        Assert.Equal("Minimize to the system tray", en.GetProperty("exit.minimize").GetString());
        Assert.Equal("Save and quit", en.GetProperty("exit.quit").GetString());
        Assert.Equal("Don't want to wait?", en.GetProperty("exit.force.heading").GetString());
        var enForceBody = en.GetProperty("exit.force.body").GetString()!;
        Assert.Contains("Force close", enForceBody);
        Assert.Contains("Unsaved work", enForceBody);
        Assert.Contains("without saving", en.GetProperty("close.forcing").GetString());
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

    [LinuxFact]
    public async Task OnLinuxWithTheTerminalWindowOnTheTabsKeepRunningThereSoNothingIsAsked()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (vm, _) = Running();
        Assert.True(vm.AsksBeforeExit); // #566: hidden by default, the tabs run without a window (legacy track without Headless falls back to TerminalsHidden)
        vm.ShowWsl = true;
        Assert.False(vm.AsksBeforeExit);
        Assert.Equal(ExitOutcome.Exit, await vm.RequestExitAsync(_ => throw new InvalidOperationException("no question"), _ => throw new InvalidOperationException("no close")));
    }

    [LinuxFact]
    public async Task OnLinuxAHeadlessTabStillAsksBeforeExitAfterTurningShowWslOn()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (vm, _) = Running(headless: true);
        Assert.True(vm.AsksBeforeExit);
        vm.ShowWsl = true;
        Assert.True(vm.AsksBeforeExit); // #576: toggling ShowWsl does not move already-running headless tabs into a terminal window
        var asked = new List<ChoiceQuestion>();
        Assert.Equal(ExitOutcome.Stay, await vm.RequestExitAsync(q => Answer(ChoiceAnswer.Cancel, asked, q), _ => throw new InvalidOperationException("no close")));
        Assert.Single(asked);
    }

    [LinuxFact]
    public async Task OnLinuxATerminalWindowTabDoesNotAskBeforeExitAfterTurningShowWslOff()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (vm, _) = Running(headless: false);
        vm.ShowWsl = true;
        Assert.False(vm.AsksBeforeExit);
        vm.ShowWsl = false;
        Assert.False(vm.AsksBeforeExit); // #576: tabs already running in a visible terminal window stay there and do not prompt on exit
        Assert.Equal(ExitOutcome.Exit, await vm.RequestExitAsync(_ => throw new InvalidOperationException("no question"), _ => throw new InvalidOperationException("no close")));
    }

    [LinuxFact]
    public async Task OnLinuxMixedTabsAskBeforeExitOnlyWhileAHeadlessTabIsOpen()
    {
        if (!OperatingSystem.IsLinux()) return;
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

    [LinuxFact]
    public void OnLinuxALegacySessionWithoutHeadlessFlagFallsBackToTerminalsHidden()
    {
        if (!OperatingSystem.IsLinux()) return;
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
        if (!OperatingSystem.IsLinux() || !Launcher.CanRunHeadless()) return;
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
            Assert.False(operation.Forced);
            operation.ShowSample(); // started, without process control
            foreach (var t in operation.Tabs) t.Phase = ClosePhase.Closed;
            operation.Cancel(); // ends it as the last closed tab does: not active any more
            return Task.CompletedTask;
        });
        Assert.Equal(ExitOutcome.Exit, outcome);
        Assert.NotNull(closing);
        Assert.False(closing!.Forced);
        Assert.Equal(["Atlas", "Boreal"], closing.Tabs.Select(t => t.Name));
        Assert.Equal(["close 5"], calls); // the hidden window that was still there is closed, never shown
    }

    [Fact]
    public async Task ForceCloseQuickOptionStartsForcedCloseAndExitsOnceTabsClose()
    {
        var (vm, calls) = Running();
        CloseAllOperation? closing = null;
        var outcome = await vm.RequestExitAsync(q => Task.FromResult(ChoiceAnswer.Danger), operation =>
        {
            closing = operation;
            Assert.True(operation.Forced);
            Assert.False(operation.CanForce);
            operation.ShowSample();
            foreach (var t in operation.Tabs) t.Phase = ClosePhase.Closed;
            operation.Cancel();
            return Task.CompletedTask;
        });
        Assert.Equal(ExitOutcome.Exit, outcome);
        Assert.NotNull(closing);
        Assert.True(closing!.Forced);
        Assert.Equal(["Atlas", "Boreal"], closing.Tabs.Select(t => t.Name));
        Assert.Equal(["close 5"], calls);
    }

    [Fact]
    public async Task ACancelledOrFailedSaveCloseKeepsBoosterAIOpenAndNeverForcesAutomatically()
    {
        var (vm, calls) = Running();
        CloseAllOperation? closing = null;
        var outcome = await vm.RequestExitAsync(q => Task.FromResult(ChoiceAnswer.Alternative), operation =>
        {
            closing = operation;
            operation.ShowSample(); // one tab saving, one closed, one failed
            operation.Tabs[0].Fail(Loc.Get("close.saveFailed"));
            Assert.False(operation.Forced);
            Assert.True(operation.Active);
            operation.Cancel(); // Cancel in the progress dialog
            return Task.CompletedTask;
        });
        Assert.Equal(ExitOutcome.Stay, outcome);
        Assert.False(closing!.Forced);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task ACancelledForceCloseKeepsBoosterAIOpen()
    {
        var (vm, calls) = Running();
        var outcome = await vm.RequestExitAsync(q => Task.FromResult(ChoiceAnswer.Danger), operation =>
        {
            Assert.True(operation.Forced);
            operation.ShowSample();
            operation.Cancel(); // still unclosed tabs remain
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

    [Fact]
    public async Task ExitDialogMakesMinimizeDefaultNeverDefaultsForceCloseAndReturnsEachChoice()
    {
        await UiSession.RunAsync(async () =>
        {
            var owner = new Window { Width = 300, Height = 200 };
            owner.Show();
            try
            {
                async Task<ChoiceAnswer> ShowAndAct(Action<ConfirmChoiceWindow> act)
                {
                    var dialog = new ConfirmChoiceWindow(ChoiceQuestion.Exit(toTray: true));
                    var task = dialog.ShowDialog<ChoiceAnswer>(owner);
                    Dispatcher.UIThread.RunJobs();
                    act(dialog);
                    Dispatcher.UIThread.RunJobs();
                    return await task;
                }

                // Inspect button hierarchy, risk card visibility, default flags and initial focus.
                var clickedDanger = await ShowAndAct(dialog =>
                {
                    var dangerCard = dialog.FindControl<Border>("DangerCard")!;
                    var danger = dialog.FindControl<Button>("DangerChoice")!;
                    var cancel = dialog.FindControl<Button>("CancelChoice")!;
                    var saveQuit = dialog.FindControl<Button>("AlternativeChoice")!;
                    var minimize = dialog.FindControl<Button>("ConfirmChoice")!;

                    Assert.True(dangerCard.IsVisible);
                    Assert.True(danger.IsVisible);
                    Assert.Contains("danger", danger.Classes);
                    Assert.False(danger.IsDefault);
                    Assert.False(danger.IsFocused);
                    Assert.Equal(Loc.Get("close.force"), danger.Content);

                    Assert.Contains("primary", minimize.Classes);
                    Assert.True(minimize.IsDefault);
                    Assert.True(minimize.IsFocused);

                    Assert.Contains("secondary", saveQuit.Classes);
                    Assert.False(saveQuit.IsDefault);
                    Assert.Equal(Loc.Get("exit.quit"), saveQuit.Content);

                    Assert.Contains("secondary", cancel.Classes);
                    Assert.True(cancel.IsCancel);
                    Assert.False(cancel.IsDefault);

                    danger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                Assert.Equal(ChoiceAnswer.Danger, clickedDanger);

                // Save and quit button returns Alternative.
                var clickedSaveQuit = await ShowAndAct(d => d.FindControl<Button>("AlternativeChoice")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                Assert.Equal(ChoiceAnswer.Alternative, clickedSaveQuit);

                // Minimize button returns Confirm.
                var clickedMinimize = await ShowAndAct(d => d.FindControl<Button>("ConfirmChoice")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                Assert.Equal(ChoiceAnswer.Confirm, clickedMinimize);

                // Cancel button returns Cancel.
                var clickedCancel = await ShowAndAct(d => d.FindControl<Button>("CancelChoice")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                Assert.Equal(ChoiceAnswer.Cancel, clickedCancel);

                // Pressing Enter activates the safe default (Minimize), never Force close.
                var enterAnswer = await ShowAndAct(d => d.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None));
                Assert.Equal(ChoiceAnswer.Confirm, enterAnswer);

                // Pressing Escape cancels.
                var escapeAnswer = await ShowAndAct(d => d.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None));
                Assert.Equal(ChoiceAnswer.Cancel, escapeAnswer);

                // Closing the dialog window directly cancels.
                var closedAnswer = await ShowAndAct(d => d.Close());
                Assert.Equal(ChoiceAnswer.Cancel, closedAnswer);
            }
            finally { owner.Close(); }
        });
    }

    [Fact]
    public void CloseAllWindowNeverDefaultsOrFocusesForceCloseAndUpdatesOnForce() => UiSession.Run(() =>
    {
        var (vm, _) = Running();
        var op = vm.PrepareCloseAll(sample: true);
        var window = new CloseAllWindow(op);
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var force = window.FindControl<Button>("ForceButton")!;
            var cancel = window.FindControl<Button>("CancelButton")!;
            Assert.True(force.IsVisible);
            Assert.Contains("danger", force.Classes);
            Assert.False(force.IsDefault);
            Assert.False(force.IsFocused);
            Assert.True(cancel.IsFocused);
            Assert.Equal(Loc.Get("close.waiting"), op.Message);

            // Clicking Force close switches to forced mode, hides ForceButton and updates the message.
            force.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(op.Forced);
            Assert.False(op.CanForce);
            Assert.False(force.IsVisible);
            Assert.Equal(Loc.Get("close.forcing"), op.Message);
        }
        finally { window.Close(); }

        // Direct forced close from the Exit dialog opens with ForceButton hidden and forcing message.
        var forcedOp = vm.PrepareCloseAll(force: true);
        forcedOp.ShowSample();
        var forcedWindow = new CloseAllWindow(forcedOp);
        try
        {
            forcedWindow.Show();
            Dispatcher.UIThread.RunJobs();
            var force = forcedWindow.FindControl<Button>("ForceButton")!;
            var cancel = forcedWindow.FindControl<Button>("CancelButton")!;
            Assert.True(forcedOp.Forced);
            Assert.False(force.IsVisible);
            Assert.True(cancel.IsFocused);
            Assert.Equal(Loc.Get("close.forcing"), forcedOp.Message);
        }
        finally { forcedWindow.Close(); }
    });

    [Fact]
    public void MainWindowCloseWithTraySettingOnHidesAndKeepsAgentsWorking() => UiSession.Run(() =>
    {
        var (vm, calls) = Running();
        vm.SelectedCloseButton = new CloseButtonChoice(CloseButtonPolicy.Tray);
        var notices = new List<string>();
        vm.ShowNotification = (title, _, _) => notices.Add(title);
        var asked = false;
        var shutdowns = 0;
        var window = new MainWindow(vm)
        {
            TrayAvailableOverride = () => true,
            AskExitOverride = _ => { asked = true; return Task.FromResult(ChoiceAnswer.Cancel); },
            ShutdownOverride = () => shutdowns++,
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var cancelled = window.HandleClosing(WindowCloseReason.WindowClosing, isProgrammatic: false);
            Dispatcher.UIThread.RunJobs();

            Assert.True(cancelled);
            Assert.False(window.IsVisible); // hidden to the tray
            Assert.False(asked);
            Assert.Equal(0, shutdowns);
            Assert.Empty(calls);
            Assert.All(vm.Tabs, t => Assert.True(t.IsRunning));
            Assert.Equal([Loc.Get("notify.tray.title")], notices); // the one-time notice (#657)

            // Shown again and minimized with the Minimize button: hidden to the tray as before, without a second notice.
            window.Show();
            window.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsVisible);
            Assert.Single(notices);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void MainWindowCloseInTheTaskbarModeMinimizesAndCloseWhileMinimizedQuits() => UiSession.Run(() =>
    {
        var (vm, calls) = Running();
        vm.SelectedCloseButton = new CloseButtonChoice(CloseButtonPolicy.Minimize); // the Windows default (#657), a choice elsewhere
        Assert.Equal(CloseButtonPolicy.Minimize, vm.CloseButton);
        var notices = new List<string>();
        vm.ShowNotification = (title, _, _) => notices.Add(title);
        var askedCount = 0;
        var shutdowns = 0;
        var window = new MainWindow(vm)
        {
            TrayAvailableOverride = () => throw new InvalidOperationException("the taskbar mode never probes the tray"),
            AskExitOverride = _ => { askedCount++; return Task.FromResult(ChoiceAnswer.Cancel); },
            ShutdownOverride = () => shutdowns++,
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.HandleClosing(WindowCloseReason.WindowClosing, isProgrammatic: false));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WindowState.Minimized, window.WindowState);
            Assert.True(window.IsVisible); // still in the taskbar
            Assert.Equal(0, askedCount);
            Assert.Empty(notices);
            Assert.All(vm.Tabs, t => Assert.True(t.IsRunning));

            // The taskbar's Close window on the minimized window goes to the exit flow: it asks with tabs open, over a restored window.
            Assert.True(window.HandleClosing(WindowCloseReason.WindowClosing, isProgrammatic: false));
            var limit = System.Diagnostics.Stopwatch.StartNew();
            do { Dispatcher.UIThread.RunJobs(); Thread.Sleep(2); } while (window.IsAskingExit && limit.Elapsed < TimeSpan.FromSeconds(5));
            Assert.Equal(1, askedCount);
            Assert.NotEqual(WindowState.Minimized, window.WindowState);
            Assert.Equal(0, shutdowns);
            Assert.Empty(calls);

            // A programmatic close (an update restart, After Start's Close) and a confirmed quit are not turned into a minimize.
            window.WindowState = WindowState.Normal;
            Assert.False(window.HandleClosing(WindowCloseReason.ApplicationShutdown, isProgrammatic: true));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void MainWindowCloseInTheTrayModeWithoutATrayMinimizesInsteadOfHiding() => UiSession.Run(() =>
    {
        var (vm, _) = Running();
        vm.SelectedCloseButton = new CloseButtonChoice(CloseButtonPolicy.Tray);
        var notices = new List<string>();
        vm.ShowNotification = (title, _, _) => notices.Add(title);
        var window = new MainWindow(vm)
        {
            TrayAvailableOverride = () => false,
            AskExitOverride = _ => throw new InvalidOperationException("no question"),
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.HandleClosing(WindowCloseReason.WindowClosing, isProgrammatic: false));
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible);
            Assert.Equal(WindowState.Minimized, window.WindowState);
            Assert.Empty(notices);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(CloseButtonPolicy.Tray, true, false)]      // the tray's Quit, then Minimize: back to the tray
    [InlineData(CloseButtonPolicy.Minimize, true, true)]   // to the taskbar, though a tray icon exists
    [InlineData(CloseButtonPolicy.Exit, true, true)]
    [InlineData(CloseButtonPolicy.Tray, false, true)]
    public void TheExitQuestionsMinimizeFollowsTheCloseButtonSetting(string mode, bool trayAvailable, bool visible) => UiSession.Run(() =>
    {
        var (vm, _) = Running();
        vm.SelectedCloseButton = new CloseButtonChoice(mode);
        vm.ShowNotification = (_, _, _) => { };
        var shutdowns = 0;
        var window = new MainWindow(vm)
        {
            TrayAvailableOverride = () => trayAvailable,
            AskExitOverride = _ => Task.FromResult(ChoiceAnswer.Confirm),
            ShutdownOverride = () => shutdowns++,
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.RequestExit();
            var limit = System.Diagnostics.Stopwatch.StartNew();
            do { Dispatcher.UIThread.RunJobs(); Thread.Sleep(2); } while (window.IsAskingExit && limit.Elapsed < TimeSpan.FromSeconds(5));
            Assert.Equal(visible, window.IsVisible);
            if (visible) Assert.Equal(WindowState.Minimized, window.WindowState);
            Assert.Equal(0, shutdowns);
            Assert.All(vm.Tabs, t => Assert.True(t.IsRunning));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void MainWindowCloseWithoutActiveTabsDoesNotAsk() => UiSession.Run(() =>
    {
        var vm = new MainViewModel(new AppConfig { CloseButton = CloseButtonPolicy.Exit, Notifications = false, Tabs = [new() { Name = "Atlas", Enabled = true }] });
        var asked = false;
        var window = new MainWindow(vm)
        {
            TrayAvailableOverride = () => false,
            AskExitOverride = _ => { asked = true; return Task.FromResult(ChoiceAnswer.Cancel); },
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var cancelled = window.HandleClosing(WindowCloseReason.WindowClosing, isProgrammatic: false);
            Dispatcher.UIThread.RunJobs();

            Assert.False(cancelled); // closes immediately without prompting
            Assert.False(asked);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(CloseButtonPolicy.Exit, false)]
    [InlineData(CloseButtonPolicy.Exit, true)] // a tray icon does not turn the question's Minimize into a hide (#657)
    public void MainWindowCloseWithActiveTabsAsksAndHandlesMinimizeCancelSaveFailedAndForce(string mode, bool trayAvailable) => UiSession.Run(() =>
    {
        var (vm, calls) = Running();
        vm.SelectedCloseButton = new CloseButtonChoice(mode);
        var nextAnswer = ChoiceAnswer.Cancel;
        Action<CloseAllOperation>? onClose = null;
        var askedCount = 0;
        var shutdowns = 0;
        var window = new MainWindow(vm)
        {
            TrayAvailableOverride = () => trayAvailable,
            AskExitOverride = _ => { askedCount++; return Task.FromResult(nextAnswer); },
            CloseExitOverride = op => { onClose?.Invoke(op); return Task.CompletedTask; },
            ShutdownOverride = () => shutdowns++,
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            void ClickX()
            {
                Assert.True(window.HandleClosing(WindowCloseReason.WindowClosing, isProgrammatic: false));
                var limit = System.Diagnostics.Stopwatch.StartNew();
                do
                {
                    Dispatcher.UIThread.RunJobs();
                    if (!window.IsAskingExit) break;
                    Thread.Sleep(2);
                } while (limit.Elapsed < TimeSpan.FromSeconds(5));
                Assert.False(window.IsAskingExit);
            }

            // 1. Cancel keeps BoosterAI open and agents running.
            nextAnswer = ChoiceAnswer.Cancel;
            ClickX();
            Assert.Equal(1, askedCount);
            Assert.Equal(0, shutdowns);
            Assert.True(window.IsVisible);
            Assert.All(vm.Tabs, t => Assert.True(t.IsRunning));

            // 2. Minimize minimizes the window and keeps agents running.
            nextAnswer = ChoiceAnswer.Confirm;
            ClickX();
            Assert.Equal(2, askedCount);
            Assert.Equal(0, shutdowns);
            Assert.Equal(WindowState.Minimized, window.WindowState);
            Assert.All(vm.Tabs, t => Assert.True(t.IsRunning));
            window.WindowState = WindowState.Normal;

            // 3. Save and quit with a failed save keeps BoosterAI open and never auto-forces.
            nextAnswer = ChoiceAnswer.Alternative;
            CloseAllOperation? failedOp = null;
            onClose = op =>
            {
                failedOp = op;
                op.ShowSample();
                op.Tabs[0].Fail(Loc.Get("close.saveFailed"));
                op.Cancel();
            };
            ClickX();
            Assert.Equal(3, askedCount);
            Assert.False(failedOp!.Forced);
            Assert.Equal(0, shutdowns);
            Assert.Empty(calls);

            // 4. Save and quit where every tab closes shuts down BoosterAI.
            nextAnswer = ChoiceAnswer.Alternative;
            CloseAllOperation? saveOp = null;
            onClose = op =>
            {
                saveOp = op;
                op.ShowSample();
                foreach (var t in op.Tabs) t.Phase = ClosePhase.Closed;
                op.Cancel();
            };
            ClickX();
            Assert.Equal(4, askedCount);
            Assert.False(saveOp!.Forced);
            Assert.Equal(1, shutdowns);
            Assert.Equal(["close 5"], calls);

            // 5. Explicit Force close skips save turns and shuts down BoosterAI once tabs close.
            calls.Clear();
            nextAnswer = ChoiceAnswer.Danger;
            CloseAllOperation? forceOp = null;
            onClose = op =>
            {
                forceOp = op;
                op.ShowSample();
                foreach (var t in op.Tabs) t.Phase = ClosePhase.Closed;
                op.Cancel();
            };
            ClickX();
            Assert.Equal(5, askedCount);
            Assert.True(forceOp!.Forced);
            Assert.Equal(2, shutdowns);
        }
        finally { window.Close(); }
    });
}
