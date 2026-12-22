using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;
using Step = BoosterAI.BoostPolicy.Step;

namespace BoosterAI.Tests;

/// <summary>The boost (#525): when it is offered, starts and ends, and that every raised priority is taken back.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class BoostTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private static readonly BoostReading Busy = new(Heavy: true, Crowded: true), Calm = new(false, false);
    private readonly string _root = Directory.CreateTempSubdirectory("bs-boost").FullName;
    private readonly string _language = Loc.Language;

    public BoostTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static DateTime At(double seconds) => T0.AddSeconds(seconds);

    /// <summary>Polls every two seconds and returns the steps other than None with their times.</summary>
    private static List<(double At, Step Step)> Run(BoostPolicy policy, double from, double to, BoostReading reading)
    {
        var steps = new List<(double, Step)>();
        for (var t = from; t <= to; t += 2) if (policy.Update(reading, At(t)) is var step and not Step.None) steps.Add((t, step));
        return steps;
    }

    [Fact]
    public void AnOfferNeedsAHeavyTabOnACrowdedMachineForAWhile()
    {
        Assert.Equal([(12, Step.Offer)], Run(new(), 0, 40, Busy));
        Assert.Empty(Run(new(), 0, 600, new(true, false)));
        Assert.Empty(Run(new(), 0, 600, new(false, true)));
        var policy = new BoostPolicy();
        Assert.Empty(Run(policy, 0, 10, Busy));
        Assert.Empty(Run(policy, 12, 12, Calm)); // a dip takes back a little and does not start the count over (#536)
        Assert.Equal([(16, Step.Offer)], Run(policy, 14, 60, Busy));
        policy = new();
        Assert.Empty(Run(policy, 0, 10, Busy));
        Assert.Empty(Run(policy, 12, 40, Calm)); // a long one does
        Assert.Equal([(52, Step.Offer)], Run(policy, 42, 60, Busy));
        policy = new();
        Assert.Equal(Step.None, policy.Update(Busy, At(0)));
        Assert.Equal(Step.None, policy.Update(Busy, At(3600))); // the computer slept: not an hour of hard work
    }

    /// <summary>#536: every second poll crowded, as two test suites at once measured, is enough; the old rule never got past the first dip.</summary>
    [Fact]
    public void WaitingThatComesAndGoesStillBringsTheOffer()
    {
        var policy = new BoostPolicy();
        var offered = Enumerable.Range(0, 60).Where(i => policy.Update(i % 3 == 2 ? new(true, false) : Busy, At(2 * i)) == Step.Offer).ToList();
        Assert.InRange(Assert.Single(offered) * 2, 12, 30);
    }

    [Fact]
    public void ABoostEndsWhenTheTabHasBeenCalmForAWhile()
    {
        var policy = new BoostPolicy();
        policy.Least = TimeSpan.FromMinutes(1);
        policy.Start(At(0));
        Assert.Empty(Run(policy, 0, 100, Busy));
        Assert.Empty(Run(policy, 102, 140, Calm));
        Assert.Empty(Run(policy, 142, 142, new(true, false))); // works on, so it keeps the boost also when the others are done
        Assert.Equal([(190, Step.End)], Run(policy, 144, 200, Calm));
        Assert.False(policy.Boosting);
        Assert.Equal([(212, Step.Offer)], Run(policy, 202, 230, Busy));
    }

    [Fact]
    public void ABoostLastsItsLeastTimeAndThenAsLongAsTheTabWorksHard()
    {
        var policy = new BoostPolicy();
        policy.Start(At(0));
        Assert.Equal([(900, Step.End)], Run(policy, 0, 1000, Calm)); // 15 minutes, though calm from the start (#529)
        policy.Start(At(0));
        Assert.Empty(Run(policy, 0, 4 * 3600, Busy)); // no longest time
        Assert.Equal([(4 * 3600 + 48, Step.End)], Run(policy, 4 * 3600 + 2, 5 * 3600, Calm));
    }

    [Fact]
    public void TheLeastTimeIsASettingTheTextsTell() => UiSession.Run(() =>
    {
        var (vm, _) = Session();
        Assert.Equal(15, vm.BoostMinutes);
        Assert.Contains("minst 15 min", vm.Tabs[0].BoostOfferText);
        vm.BoostMinutes = 40;
        vm.Save();
        Assert.Equal(40, ConfigStore.Load().BoostMinutes);
        Assert.Contains("minst 40 min", vm.Tabs[0].BoostStartTip);
        vm.BoostMinutes = 9999;
        Assert.Equal(240, vm.BoostMinutes);
        vm.BoostMinutes = null; // an emptied box keeps the value
        Assert.Equal(240, vm.BoostMinutes);
    });

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)] // Notifications off: the status line only
    [InlineData(true, false, true)] // failed: not announced
    [InlineData(true, true, false)] // the user started it
    public void AnAutomaticBoostIsAnnouncedOnceItIsOn(bool notifications, bool works, bool automatic) => UiSession.Run(() =>
    {
        var (vm, priorities) = Session();
        var shown = new List<string>();
        vm.ShowNotification = (title, body, _) => shown.Add(title + "|" + body);
        vm.Notifications = notifications;
        priorities.Works = works;
        var tab = vm.Tabs[0];
        if (automatic) { tab.HasBoostOffer = true; vm.SelectedBoost = vm.BoostChoices.First(c => c.Id == BoostMode.Auto); }
        else tab.StartBoost();
        Assert.Empty(shown); // not before the priorities are set
        Settle(vm);
        vm.Tabs[1].StartBoost(); // the first tab's priorities are set again with it
        Settle(vm);
        Assert.Equal(works && automatic, vm.Status.Contains("Atlas fick en boost automatiskt"));
        if (notifications && works && automatic) Assert.Contains("Atlas har fått en boost|", Assert.Single(shown));
        else Assert.Empty(shown);
    });

    [Fact]
    public void NotNowKeepsTheNextOfferAway()
    {
        var policy = new BoostPolicy();
        Run(policy, 0, 20, Busy);
        policy.Stop(At(20), pause: true);
        Assert.Empty(Run(policy, 22, 1818, Busy));
        Assert.Equal([(1830, Step.Offer)], Run(policy, 1820, 1900, Busy));
    }

    [Fact]
    public void AnUnansweredOfferGoesWhenTheTabCalmsDown()
    {
        var policy = new BoostPolicy();
        Run(policy, 0, 20, Busy);
        Assert.Equal([(68, Step.Withdraw)], Run(policy, 22, 22, Calm).Concat(Run(policy, 24, 80, Calm)));
    }

    [Theory]
    [InlineData(CpuLevel.High, false, true)]
    [InlineData(CpuLevel.Medium, true, true)]
    [InlineData(CpuLevel.Medium, false, false)]
    [InlineData(CpuLevel.Low, true, false)]
    [InlineData(null, true, false)]
    public void HeavyIsManyCoresOrABusyCoreWithMuchMemory(CpuLevel? level, bool memoryHigh, bool heavy) =>
        Assert.Equal(heavy, BoostPolicy.Heavy(level, memoryHigh));

    [Fact]
    public void AWholeBusyCoreIsHeavyToo()
    {
        Assert.True(BoostPolicy.Heavy(CpuLevel.Medium, false, 0.95));
        Assert.False(BoostPolicy.Heavy(CpuLevel.Medium, false, 0.5));
        Assert.False(BoostPolicy.Heavy(CpuLevel.Low, false, 0.95));
    }

    [Theory]
    [InlineData(0.31, 0.42, 2, 16, false, true)] // processes wait although the processors are on average under half busy (#536)
    [InlineData(0.03, 0.42, 2, 16, false, false)]
    [InlineData(0.03, 0.42, 2, 16, true, true)] // hysteresis
    [InlineData(0.00, 0.90, 2, 16, false, false)] // busy, but nobody waits: a boost would change nothing
    [InlineData(0.60, 0.95, 15.1, 16, false, false)] // alone: it only waits for itself
    [InlineData(null, 0.9, 2, 8, false, true)] // a kernel without PSI: the busy share decides
    [InlineData(null, 0.7, 2, 8, false, false)]
    [InlineData(null, 0.7, 2, 8, true, true)]
    [InlineData(null, 0.95, 7.5, 8, false, false)]
    public void CrowdedIsWaitingWithOthersToCompeteWith(double? waiting, double busy, double tab, int cores, bool current, bool crowded) =>
        Assert.Equal(crowded, BoostPolicy.Crowded(waiting, busy, tab, cores, current));

    [Fact]
    public void WaitingIsReadFromTheKernelsPressure()
    {
        Assert.Equal(47727841, ProcSnapshot.ParseWait("some avg10=0.00 avg60=0.01 avg300=0.98 total=47727841\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=0\n"));
        Assert.Null(ProcSnapshot.ParseWait("garbage"));
        Assert.Null(ProcSnapshot.ParseWait(""));
        var before = new CpuWait(1_000_000, TimeSpan.FromSeconds(10));
        Assert.Equal(0.25, BoostPolicy.Waiting(before, new(1_500_000, TimeSpan.FromSeconds(12))));
        Assert.Null(BoostPolicy.Waiting(null, before));
        Assert.Null(BoostPolicy.Waiting(before, before));
        Assert.Null(BoostPolicy.Waiting(before, new(0, TimeSpan.FromSeconds(12)))); // WSL restarted
    }

    [Theory]
    [InlineData(nameof(NoBoost.ProcessorFree), "processorn har ledig tid")]
    [InlineData(nameof(NoBoost.Alone), "inget annat tävlar")]
    [InlineData(nameof(NoBoost.Paused), "pausad")]
    [InlineData(nameof(NoBoost.Full), "en annan flik har den")]
    public void TheStatusTipTellsWhyAHeavyTabHasNoBoost(string why, string text) => UiSession.Run(() =>
    {
        var (vm, _) = Session();
        var tab = vm.Tabs[0];
        Assert.DoesNotContain("Ingen boost", tab.StatusTip);
        var raised = 0;
        tab.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(tab.StatusTip)) raised++; };
        tab.NoBoost = Enum.Parse<NoBoost>(why);
        Assert.Equal(1, raised);
        Assert.Contains("Ingen boost: ", tab.StatusTip);
        Assert.Contains(text, tab.StatusTip);
        tab.IsBoosted = true;
        Assert.DoesNotContain("Ingen boost", tab.StatusTip);
    });

    [Fact]
    public void TheMachinesLoadIsReadFromProcStat()
    {
        var before = ProcSnapshot.ParseMachine("cpu  100 0 50 800 50 0 0 0 0 0\ncpu0 1 1\ncpu1 1 1\nintr 5\n")!.Value;
        Assert.Equal(new MachineCpu(150, 1000, 2), before);
        Assert.Equal(0.75, BoostPolicy.Busy(before, new MachineCpu(300, 1200, 2)));
        Assert.Null(BoostPolicy.Busy(null, before));
        Assert.Null(BoostPolicy.Busy(before, before));
        Assert.Null(ProcSnapshot.ParseMachine("garbage"));
    }

    [Fact]
    public void TheRecordRoundTripsAndIgnoresGarbage()
    {
        var file = Path.Combine(_root, "record");
        Assert.Null(BoostRecord.Read(file));
        BoostRecord.Write(file, "Ubuntu", [new(12, 34), new(56, 78)]);
        File.AppendAllText(file, "\nx:y\n-5:3\n1:1\n");
        var read = BoostRecord.Read(file)!.Value;
        Assert.Equal("Ubuntu", read.Distro);
        Assert.Equal([new(12, 34), new(56, 78)], read.Shells);
    }

    [Fact]
    public void TheScriptRunsAsRootWithNumbersOnly()
    {
        var args = BoostRunner.WslArguments("Ubuntu", BoostRunner.Arguments([new(12, 34)], [new(56, 78)]));
        Assert.Equal(["-d", "Ubuntu", "-u", "root", "--exec", "/usr/bin/python3", "-I", "-c"], args[..8]);
        Assert.Equal(["+12:34", "-56:78"], args[9..]);
        // Windows limits a command line to 32767 characters.
        Assert.True(args.Sum(a => a.Length + 3) < 16000);
        Assert.Equal(new HashSet<int> { 12 }, BoostRunner.Parse("wsl: note\nBOOSTERAI_BOOST={\"boosted\": [12], \"raised\": 3, \"lowered\": 0}\n"));
        Assert.Null(BoostRunner.Parse("no answer"));
        Assert.Null(BoostRunner.Parse("BOOSTERAI_BOOST={"));
    }

    // ---- The view model, with the priority change replaced ----

    private sealed class Priorities
    {
        public List<(string Distro, BoostShell[] Boosted, BoostShell[] Ended, bool Recorded)> Calls { get; } = [];
        public bool Works { get; set; } = true;
        public required string File { get; init; }
        public IReadOnlySet<int>? Set(string distro, IReadOnlyList<BoostShell> boosted, IReadOnlyList<BoostShell> ended)
        {
            lock (Calls) Calls.Add((distro, [.. boosted], [.. ended], System.IO.File.Exists(File)));
            return Works ? boosted.Select(s => s.Pid).ToHashSet() : null;
        }
    }

    private (MainViewModel Vm, Priorities Priorities) Session(string mode = BoostMode.Suggest)
    {
        var vm = new MainViewModel(new AppConfig
        {
            Boost = mode,
            Tabs = [.. new[] { "Atlas", "Boreal", "Cirrus" }.Select(n => new TabConfig { Name = n, Directory = "/srv/" + n, Enabled = true })],
        });
        var priorities = new Priorities { File = Path.Combine(_root, "boost-active") };
        vm.BoostAvailable = true;
        vm.BoostFile = priorities.File;
        vm.SetPriorities = priorities.Set;
        vm.ShowNotification = (_, _, _) => { };
        for (var i = 0; i < 3; i++)
        {
            vm.Tabs[i].Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + i);
            vm.Tabs[i].BoostShell = new(100 + i, 7);
        }
        return (vm, priorities);
    }

    private static void Settle(MainViewModel vm)
    {
        var clock = Stopwatch.StartNew();
        do { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        while ((!vm.BoostTask.IsCompleted || clock.ElapsedMilliseconds < 30) && clock.ElapsedMilliseconds < 5000);
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void ABoostIsRecordedFirstShownWhenSetAndTakenBack() => UiSession.Run(() =>
    {
        var (vm, priorities) = Session();
        var now = T0;
        vm.PollClock = () => now;
        var tab = vm.Tabs[0];
        tab.HasBoostOffer = true;
        Assert.Null(tab.ResourceHistory); // an offer records no active boost period
        tab.StartBoost();
        Assert.Null(tab.ResourceHistory); // nor does a request waiting for its priority acknowledgement
        Assert.False(tab.IsBoosted); // not before the priorities are set
        Settle(vm);
        Assert.True(tab.IsBoosted);
        // The timeline excludes zero-duration periods. Advance the transition clock, not just the query time.
        now = At(1);
        Assert.Equal(new BoostPeriod(T0, null), Assert.Single(tab.ResourceHistory!.Boosts(now, ResourceHistory.Retention)));
        Assert.False(tab.HasBoostOffer);
        Assert.Contains("Boost är på", tab.StatusTip);
        tab.StopBoost();
        Assert.False(tab.IsBoosted);
        Assert.Equal(new BoostPeriod(T0, now), Assert.Single(tab.ResourceHistory.Boosts(now, ResourceHistory.Retention)));
        Settle(vm);
        Assert.Equal(2, priorities.Calls.Count);
        Assert.True(priorities.Calls[0].Recorded);
        Assert.Equal([new(100, 7)], priorities.Calls[0].Boosted);
        Assert.Empty(priorities.Calls[1].Boosted);
        Assert.Equal([new(100, 7)], priorities.Calls[1].Ended);
        Assert.False(File.Exists(priorities.File));
        Assert.Equal(BoostMode.Suggest, vm.Boost);
    });

    [Fact]
    public void TheCheckBoxMakesBoostsStartByThemselvesFromNowOn() => UiSession.Run(() =>
    {
        var (vm, _) = Session();
        foreach (var tab in vm.Tabs.Take(2)) tab.HasBoostOffer = true;
        BoostOfferView.ClickDelay = TimeSpan.Zero;
        var view = new BoostOfferView { DataContext = vm.Tabs[0] };
        var window = new Window { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("Atlas", vm.Tabs[0].BoostOfferText);
        view.FindControl<CheckBox>("Always")!.IsChecked = true;
        view.FindControl<Button>("Start")!.RaiseEvent(new(Button.ClickEvent));
        Settle(vm);
        Assert.Equal(BoostMode.Auto, vm.Boost);
        Assert.Equal(BoostMode.Auto, ConfigStore.Load().Boost);
        Assert.True(vm.Tabs[0].IsBoosted);
        Assert.False(vm.Tabs[1].IsBoosted); // only one tab at a time (#538)
        Assert.False(vm.Tabs[1].HasBoostOffer);
        window.Close();
    });

    [Fact]
    public void TheQuestionFloatsOverTheMainWindowOneTabAtATime() => UiSession.Run(() =>
    {
        var (vm, _) = Session();
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var card = window.FindControl<BoostOfferView>("BoostCard")!;
            var list = window.FindControl<ScrollViewer>("ListScroll")!;
            Assert.False(card.IsVisible);
            var (size, extent, focused) = (list.Bounds, list.Extent, window.FocusManager!.GetFocusedElement());

            vm.Tabs[1].HasBoostOffer = true;
            vm.Tabs[0].HasBoostOffer = true; // must not push the first question away
            Dispatcher.UIThread.RunJobs();
            Assert.True(card.IsVisible);
            Assert.Same(vm.Tabs[1], card.DataContext);
            Assert.Equal((size, extent), (list.Bounds, list.Extent)); // nothing moved under it
            Assert.Same(focused, window.FocusManager!.GetFocusedElement());
            Assert.Same(card, Assert.Single(window.GetVisualDescendants().OfType<BoostOfferView>()));

            var always = card.FindControl<CheckBox>("Always")!;
            always.IsChecked = true;
            var decline = card.FindControl<Button>("Decline")!;
            BoostOfferView.ClickDelay = TimeSpan.FromMinutes(1); // a click meant for what the card came to cover
            decline.RaiseEvent(new(Button.ClickEvent));
            Assert.True(vm.Tabs[1].HasBoostOffer);
            BoostOfferView.ClickDelay = TimeSpan.Zero;
            decline.RaiseEvent(new(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tabs[1].HasBoostOffer);
            Assert.Same(vm.Tabs[0], card.DataContext);
            Assert.False(always.IsChecked);
            Assert.Equal(BoostMode.Suggest, vm.Boost);

            vm.Tabs[0].HasBoostOffer = false; // the tab calmed down
            Dispatcher.UIThread.RunJobs();
            Assert.False(card.IsVisible);
        }
        finally { BoostOfferView.ClickDelay = TimeSpan.Zero; window.Close(); }
    });

    [Fact]
    public void AnsweringWithAClickGivesTheKeyboardBack() => UiSession.Run(() =>
    {
        var (vm, _) = Session();
        BoostOfferView.ClickDelay = TimeSpan.Zero;
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            var settings = window.FindControl<Button>("SettingsButton")!;
            settings.Focus();
            vm.Tabs[0].HasBoostOffer = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(settings.IsFocused);
            var decline = window.FindControl<BoostOfferView>("BoostCard")!.FindControl<Button>("Decline")!;
            var at = decline.TranslatePoint(new(10, 10), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            Assert.True(decline.IsFocused);
            window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tabs[0].HasBoostOffer);
            Assert.True(settings.IsFocused);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void OnlyOneTabIsBoostedAndTheUserMovesTheBoost() => UiSession.Run(() =>
    {
        var (vm, priorities) = Session();
        vm.Tabs[2].HasBoostOffer = true;
        vm.Tabs[0].StartBoost();
        Settle(vm);
        Assert.Equal([true, false, false], vm.Tabs.Select(t => t.IsBoosted));
        Assert.False(vm.Tabs[2].HasBoostOffer);
        // One that starts by itself does not take it over.
        vm.StartBoost(vm.Tabs[1], automatic: true);
        Settle(vm);
        Assert.Equal([true, false, false], vm.Tabs.Select(t => t.IsBoosted));
        // The user's choice does, and the first tab's priorities are taken back.
        Assert.True(vm.Tabs[1].CanToggleBoost);
        vm.Tabs[1].ToggleBoost();
        Settle(vm);
        Assert.Equal([false, true, false], vm.Tabs.Select(t => t.IsBoosted));
        Assert.Contains(priorities.Calls, c => c.Ended.Contains(new(100, 7)));
        Assert.Equal([new(101, 7)], priorities.Calls[^1].Boosted);
        vm.Tabs[1].StopBoost();
        Settle(vm);
        Assert.DoesNotContain(vm.Tabs, t => t.IsBoosted);
    });

    [Fact]
    public void AFailedBoostIsNotShownAsOne() => UiSession.Run(() =>
    {
        var (vm, priorities) = Session();
        priorities.Works = false;
        vm.Tabs[0].StartBoost();
        Settle(vm);
        Assert.Null(vm.Tabs[0].ResourceHistory); // failed priority changes must never enter the timeline
        Assert.False(vm.Tabs[0].IsBoosted);
        Assert.Contains("Atlas", vm.Status);
        Assert.True(File.Exists(priorities.File)); // nothing confirmed that the priorities are back
    });

    [Fact]
    public void TurningItOffTakesEveryBoostBack() => UiSession.Run(() =>
    {
        var (vm, priorities) = Session(BoostMode.Auto);
        vm.Tabs[0].StartBoost();
        Settle(vm);
        vm.Tabs[1].HasBoostOffer = true;
        vm.SelectedBoost = vm.BoostChoices[0];
        Settle(vm);
        Assert.DoesNotContain(vm.Tabs, t => t.IsBoosted || t.HasBoostOffer);
        Assert.Empty(priorities.Calls[^1].Boosted);
        Assert.False(File.Exists(priorities.File));
    });

    [Fact]
    public void AClosedTabLosesItsBoost() => UiSession.Run(() =>
    {
        var (vm, priorities) = Session();
        var now = T0;
        vm.PollClock = () => now;
        vm.Tabs[0].StartBoost();
        Settle(vm);
        Assert.True(vm.Tabs[0].IsBoosted);
        now = At(1);
        var history = vm.Tabs[0].ResourceHistory!;
        Assert.Equal(new BoostPeriod(T0, null), Assert.Single(history.Boosts(now, ResourceHistory.Retention)));
        vm.Tabs[0].Track = null;
        vm.Poll();
        Settle(vm);
        Assert.False(vm.Tabs[0].IsBoosted);
        Assert.Equal(new BoostPeriod(T0, now), Assert.Single(vm.Tabs[0].ResourceHistory!.Boosts(now, ResourceHistory.Retention)));
        Assert.Equal([new(100, 7)], priorities.Calls[^1].Ended);
    });

    [Fact]
    public void ExitTakesBoostsBackAndTheNextStartWhatACrashLeft() => UiSession.Run(() =>
    {
        var (vm, priorities) = Session();
        vm.Tabs[0].StartBoost();
        vm.ReleaseBoosts(); // while the first change still runs: must not wait for its continuation on this thread
        Assert.Equal([new(100, 7)], priorities.Calls[^1].Ended);
        Assert.False(File.Exists(priorities.File));

        BoostRecord.Write(priorities.File, "Debian", [new(55, 9)]);
        var (next, after) = Session();
        next.RecoverBoosts();
        Settle(next);
        Assert.Equal("Debian", Assert.Single(after.Calls).Distro);
        Assert.Equal([new(55, 9)], after.Calls[0].Ended);
        Assert.False(File.Exists(priorities.File));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // left by a crash and read at the start
    public void ADistributionThatNeverAnswersDoesNotStopBoostsInAnother(bool recovered) => UiSession.Run(() =>
    {
        var (vm, priorities) = Session();
        var chosen = vm.WslDistro;
        BoostRecord.Write(priorities.File, "Gone", [new(55, 9)]);
        using var answer = new ManualResetEventSlim();
        vm.SetPriorities = (distro, boosted, ended) =>
        {
            if (distro == "Gone" && boosted.Count == 0) answer.Wait(TimeSpan.FromSeconds(10));
            var done = priorities.Set(distro, boosted, ended);
            return distro == "Gone" && boosted.Count == 0 ? null : done;
        };
        if (recovered) vm.RecoverBoosts();
        else
        {
            vm.WslDistro = "Gone";
            vm.Tabs[0].StartBoost();
            Settle(vm);
            Assert.True(vm.Tabs[0].IsBoosted);
            vm.WslDistro = chosen;
            vm.Tabs[0].StopBoost();
        }
        Assert.False(vm.Tabs[1].CanStartBoost); // the old distribution is still being asked
        answer.Set();
        Settle(vm);
        Assert.True(vm.Tabs[1].CanStartBoost);
        vm.Tabs[1].StartBoost();
        Settle(vm);
        Assert.True(vm.Tabs[1].IsBoosted);
        Assert.Equal(chosen, priorities.Calls[^1].Distro);
        Assert.Empty(priorities.Calls[^1].Ended); // the other distribution's processes are not named here
        Assert.Equal(chosen, BoostRecord.Read(priorities.File)!.Value.Distro);
    });

    [Theory]
    [InlineData(TerminalLayout.SingleId, true)]
    [InlineData(TerminalLayout.Grid2x2Id, false)]
    public void BoostReplacesOnlyItsOwnPerformanceIndicatorUntilStopped(string layout, bool motion) => UiSession.Run(() =>
    {
        var (vm, _) = Session();
        vm.TerminalLayout = layout;
        foreach (var row in vm.Tabs)
        {
            row.LaunchedAs = row.ToConfig(forLaunch: true);
            row.SetCpuLevel(CpuLevel.High, 3.1);
            row.SetState(TabState.Running, null, activity: Activity.Working);
        }
        var tab = vm.Tabs[0];
        var previous = TabViewModel.SpinAnimatesOverride;
        TabViewModel.SpinAnimatesOverride = motion;
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        window.Show();
        try
        {
            void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            IEnumerable<BoostIcon> Logos() => window.GetVisualDescendants().OfType<BoostIcon>().Where(i => i.IsEffectivelyVisible);
            IEnumerable<StatusDotView> Dots() => window.GetVisualDescendants().OfType<StatusDotView>().Where(d => d.IsEffectivelyVisible);
            void CheckNormal(string brush)
            {
                Layout();
                Assert.Empty(Logos());
                var dot = Assert.Single(Dots(), d => d.DataContext == tab);
                var arc = Assert.Single(dot.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>(),
                    p => p.IsEffectivelyVisible && p.Classes.Contains("status-spin"));
                Assert.Equal(ThemeBrushes.Get(brush), arc.Stroke);
            }
            void Stop(Button button, string brush)
            {
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.False(tab.IsBoosted);
                CheckNormal(brush);
            }
            Button CheckLogo()
            {
                Layout();
                var icon = Assert.Single(Logos());
                Assert.NotNull(icon.Source);
                Assert.Equal(motion, AnimationPace.IsRunning(icon));
                var button = icon.FindAncestorOfType<Button>()!;
                Assert.Equal(tab.BoostStopName, Avalonia.Automation.AutomationProperties.GetName(button));
                Assert.Equal(Loc.Get("boost.stop.tip"), ToolTip.GetTip(button));
                Assert.DoesNotContain(Dots(), d => d.DataContext == tab);
                Assert.True(tab.StatusSpinner); // Measurements still describe a working tab.
                Assert.Contains(Loc.Get("boost.status"), tab.StatusTip);
                return button;
            }
            CheckNormal("ResourceCpuBrush");
            tab.IsBoosted = true;
            var listStop = CheckLogo();
            Assert.Contains(listStop.GetVisualAncestors().OfType<Grid>(), g => g.Classes.Contains("status-cell"));
            Assert.Contains(Dots(), d => d.DataContext == vm.Tabs[1]);
            // The latest measurement should be visible immediately after the logo is clicked.
            tab.SetCpuLevel(CpuLevel.Low, 0.1, gpuShare: 0.7, gpuHigh: true);
            CheckLogo();
            Stop(listStop, "ResourceGpuBrush");

            tab.IsBoosted = true;
            window.OpenTerminalView(tab);
            var stop = CheckLogo();
            Assert.Same(tab, stop.FindAncestorOfType<TerminalPaneView>()!.Model!.Tab);
            if (layout == TerminalLayout.Grid2x2Id) Assert.Contains(Dots(), d => d.DataContext != tab);
            tab.SetCpuLevel(CpuLevel.High, 3.1);
            CheckLogo();
            Stop(stop, "ResourceCpuBrush");
        }
        finally { window.Close(); TabViewModel.SpinAnimatesOverride = previous; }
    });
}
