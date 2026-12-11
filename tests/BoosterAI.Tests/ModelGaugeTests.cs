using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The start page's model gauges (#431, #439): one box per available account, with a meter per known quota, in the tab list's order
/// with each agent's accounts together; unknown windows get none; the box with the least used is highlighted; the row only takes room
/// the tab list can spare; a setting (on by default) hides it.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ModelGaugeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-gauges-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    public ModelGaugeTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static LimitRow Row(string label, double? used, bool absent = false, bool credits = false) =>
        LimitRow.For(label, used is { } u ? new LimitWindow(u, Now.AddHours(2)) : null, Now, absent: absent, credits: credits);

    private static ModelGaugeSource Source(string agent, string key, string account, params LimitRow[] windows) => new(agent, key, account, windows, []);

    private static readonly LimitNote Unknown = new("Okänd", "Ingen avläsning ännu.", false);

    private static string Labels(ModelGaugeBox box) => string.Join(",", box.Lines.Select(l => l.Label));

    [Fact]
    public void OneBoxPerAccountWithItsKnownQuotasOnly()
    {
        var boxes = ModelGauges.Build(
        [
            Source("claude", "", "Privat", Row("5 h", 37), Row("Vecka", 62), Row("Fable", null)),
            Source("codex", "", "Standard", Row("5 h", null, absent: true), Row("Vecka", null)),
            Source("agy", "", "", Row("5 h", 28), Row("Vecka", 44)),
        ]);
        // codex has no known level and no note (nothing read): no box.
        Assert.Equal(["claude", "agy"], boxes.Select(b => b.Agent));
        Assert.Equal("5 h,Vecka", Labels(boxes[0])); // unknown is never shown as 0 %
        Assert.DoesNotContain(boxes.SelectMany(b => b.Lines), l => l.Used == 0);
        Assert.Equal("37 %", boxes[0].Lines[0].PercentText);
        Assert.False(boxes[0].ShowAccount); // one claude available account: not named
        Assert.Contains("återställs", boxes[0].Lines[0].Tip);
        Assert.StartsWith("claude; 5 h: 37 % använt", boxes[0].Name);
    }

    [Fact]
    public void EachQuotaLineShowsItsResetTimeCountingDownAndNothingWithoutOne()
    {
        // #471: the format of the Accounts page and the quota warning ("account.limit.resets" with LimitText.Resets).
        var resets = Now.AddHours(2).AddMinutes(14);
        ModelGaugeLine Line(DateTimeOffset now, DateTimeOffset? at = null) =>
            Assert.Single(Assert.Single(ModelGauges.Build([Source("claude", "", "", LimitRow.For("5 h", new LimitWindow(23, at ?? resets), now))])).Lines);
        var line = Line(Now);
        Assert.True(line.HasReset);
        Assert.Equal(Loc.Format("account.limit.resets", LimitText.Resets(resets, Now)), line.ResetText);
        Assert.StartsWith("återställs om 2 h 14 min (", line.ResetText);
        // A later rebuild (the main window's 30-second refresh) counts down.
        Assert.StartsWith("återställs om 1 h 44 min (", Line(Now.AddMinutes(30)).ResetText);
        Assert.StartsWith("återställs om 1 min (", Line(resets.AddSeconds(-20)).ResetText);
        // Far away: the day and clock, as elsewhere.
        Assert.DoesNotContain("om", Line(Now, Now.AddDays(3)).ResetText.Replace("återställs", ""));

        Loc.Use("en");
        Assert.StartsWith("resets in 2h 14m (", Line(Now).ResetText);
        Loc.Use("sv");

        // No known reset time (Claude's monthly credits): no text, never an invented time.
        var credits = Assert.Single(Assert.Single(ModelGauges.Build([new ModelGaugeSource("claude", "", "", [],
            [LimitRow.For("Krediter", new LimitWindow(16, null), Now)])])).Lines);
        Assert.False(credits.HasReset);
        Assert.Equal("", credits.ResetText);

        // A passed reset is never shown: the window is dropped (the box says "Troligen återställd" instead), never a negative time.
        var passed = LimitIndicator.For(new AccountLimits(new LimitWindow(23, resets, 300), new LimitWindow(57, Now.AddDays(3), 10080), null, Now), resets.AddMinutes(1))!;
        var lines = Assert.Single(ModelGauges.Build([new ModelGaugeSource("claude", "", "", passed.Rows, [])])).Lines;
        Assert.Equal("Vecka", Assert.Single(lines).Label);
        Assert.All(lines, l => Assert.DoesNotContain("-", l.ResetText));
    }

    [Fact]
    public void AnAgentWithSeveralAccountsInUseNamesThemAndKeepsThemTogether()
    {
        var boxes = ModelGauges.Build(
        [
            Source("claude", "", "Privat", Row("5 h", 10)),
            Source("agy", "", "", Row("5 h", 30)),
            new ModelGaugeSource("claude", "/w", "Work", [Row("5 h", null)], [], Unknown),
        ]);
        Assert.Equal(["claude Privat", "claude Work", "agy "], boxes.Select(b => b.Agent + " " + b.Account));
        Assert.True(boxes[1].ShowAccount);
        Assert.Equal("Konto: Work", boxes[1].AccountTip);
        // An available account without a known level says so, as the Agent list does, instead of a 0 % meter.
        Assert.True(boxes[1].HasNote);
        Assert.Empty(boxes[1].Lines);
        Assert.Equal("Plangräns: Okänd", boxes[1].Note);
        Assert.Contains("Plangräns: Okänd", boxes[1].Name);
        Assert.False(boxes[0].HasNote);
    }

    [Fact]
    public void UnknownAccountsKeepAnHonestNoteEvenWithoutAnyKnownLevel()
    {
        var box = Assert.Single(ModelGauges.Build([new ModelGaugeSource("claude", "", "", [Row("5 h", null)], [], Unknown)]));
        Assert.True(box.HasNote);
        Assert.Empty(box.Lines);
        Assert.False(box.Highlight);
    }

    [Fact]
    public void TheBoxWithTheLeastUsedTightestWindowIsHighlighted()
    {
        // claude's tightest window is 62 %, agy's 44 %: agy is marked although claude's 5 h (37 %) is lower than agy's week.
        var boxes = ModelGauges.Build([Source("claude", "", "", Row("5 h", 37), Row("Vecka", 62)), Source("agy", "", "", Row("5 h", 28), Row("Vecka", 44))]);
        Assert.Equal([false, true], boxes.Select(b => b.Highlight));
        Assert.Contains(Loc.Get("roster.best"), boxes[1].Name);
        Assert.DoesNotContain(Loc.Get("roster.best"), boxes[0].Name);
    }

    [Fact]
    public void TheHighlightNeedsAChoiceAndQuotaLeft()
    {
        Assert.DoesNotContain(ModelGauges.Build([Source("claude", "", "", Row("5 h", 37), Row("Vecka", 10))]), b => b.Highlight);
        Assert.DoesNotContain(ModelGauges.Build([Source("claude", "", "", Row("5 h", 100)), Source("agy", "", "", Row("5 h", 100))]), b => b.Highlight);
        // A box without a known level is no choice.
        Assert.DoesNotContain(ModelGauges.Build([Source("claude", "", "", Row("5 h", 37)), new ModelGaugeSource("agy", "", "", [], [], Unknown)]), b => b.Highlight);
        // A tie goes to the first in order.
        Assert.Equal([true, false], ModelGauges.Build([Source("claude", "", "", Row("5 h", 20)), Source("agy", "", "", Row("5 h", 20))]).Select(b => b.Highlight));
    }

    [Fact]
    public void CreditLimitsAndWindowsOnCreditsAreShownButNoChoice()
    {
        var onCredits = Row("Vecka", 100, credits: true);
        Assert.True(onCredits.Credits);
        var boxes = ModelGauges.Build(
        [
            new ModelGaugeSource("codex", "", "", [onCredits], [Row("Månad", 5)]),
            Source("claude", "", "", Row("5 h", 40), Row("Vecka", 60)),
            Source("agy", "", "", Row("5 h", 70)),
        ]);
        Assert.Equal("Vecka,Månad", Labels(boxes[0]));
        Assert.True(boxes[0].Lines[0].Credits); // the calmer credits style (#293)
        Assert.False(boxes[0].Lines[0].Warn);
        Assert.Contains(Loc.Get("account.limit.credits.using"), boxes[0].Lines[0].Tip);
        Assert.Null(boxes[0].Tightest);
        Assert.Equal([false, true, false], boxes.Select(b => b.Highlight));
    }

    [Fact]
    public void AnUnchangedReadingBuildsEqualBoxes()
    {
        ModelGaugeSource[] sources = [Source("claude", "", "", Row("5 h", 40), Row("Vecka", 60)), Source("agy", "", "", Row("5 h", 70))];
        Assert.True(ModelGauges.Build(sources).SequenceEqual(ModelGauges.Build(sources)));
        Assert.False(ModelGauges.Build(sources).SequenceEqual(ModelGauges.Build([sources[0], Source("agy", "", "", Row("5 h", 71))])));
    }

    [Fact]
    public void TheBoxesShareTheWidthEvenly()
    {
        Assert.Equal((4, 251), GaugeBoxPanel.Grid(4, 1040));
        Assert.Equal((2, 380), GaugeBoxPanel.Grid(2, 1040)); // two boxes do not stretch over the whole window
        Assert.Equal(3, GaugeBoxPanel.Grid(4, 800).Columns); // a narrower window wraps the fourth box
        Assert.Equal((1, 200), GaugeBoxPanel.Grid(3, 200));
        Assert.Equal((0, 0), GaugeBoxPanel.Grid(0, 1040));
    }

    [Fact]
    public void TheRowOnlyTakesRoomTheListCanSpare()
    {
        Assert.True(ModelGauges.Fits(room: 500, listNeeds: 300, rowHeight: 70));
        Assert.True(ModelGauges.Fits(room: 400, listNeeds: 900, rowHeight: 70)); // a long list scrolls in at least MinListRoom
        Assert.False(ModelGauges.Fits(room: 260, listNeeds: 900, rowHeight: 70));
        Assert.False(ModelGauges.Fits(room: 200, listNeeds: 160, rowHeight: 70));
        Assert.False(ModelGauges.Fits(room: 500, listNeeds: 100, rowHeight: 0));
    }

    private static MainViewModel Sample(bool show = true)
    {
        var vm = new MainViewModel(new AppConfig
        {
            ShowModelGauges = show,
            Tabs =
            [
                new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", SubTabs = [new() { Name = "Review", Llm = "codex" }] },
                new() { Name = "Harbor", Directory = "/srv/harbor", Llm = "agy" },
                new() { Name = "Meadow", Directory = "/srv/meadow", Llm = "aider" },
                new() { Name = "Delta", Directory = "/srv/delta", Llm = "claude" },
            ],
        }) { LimitsClock = () => Now };
        return vm;
    }

    [Fact]
    public void TheMainViewModelShowsEachAccountInUseOnceFromTheTabsReadings()
    {
        var vm = Sample();
        vm.RefreshModelGauges();
        Assert.Empty(vm.ModelGaugeItems); // nothing read: no gauge, never 0 %
        Assert.False(vm.HasModelGauges);

        vm.ShowSampleLimitsForAll();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["claude", "codex", "agy"], vm.ModelGaugeItems.Select(b => b.Agent));
        Assert.Equal(["5 h,Vecka,Fable", "5 h,Vecka", "5 h,Vecka"], vm.ModelGaugeItems.Select(Labels));
        Assert.Equal("agy", vm.ModelGaugeItems.Single(b => b.Highlight).Agent);
        Assert.True(vm.ModelGaugeItems[0].Lines.Single(l => l.Label == "Fable").Warn);
        Assert.True(vm.HasModelGauges);

        vm.ShowModelGauges = false;
        Assert.False(vm.HasModelGauges);
        vm.ShowModelGauges = true;
        Assert.True(vm.HasModelGauges);
    }

    [Fact]
    public void EveryAvailableAccountShowsWithoutAnyTabsAndMissingAgentsLeaveTheOverview()
    {
        var vm = new MainViewModel(new AppConfig
        {
            Tabs = [],
            Accounts = [new() { Id = "work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }],
        }) { LimitsClock = () => Now };
        vm.ShowSampleLimitsForAll();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([("claude", ""), ("claude", "~/.claude-work"), ("codex", ""), ("agy", "")], vm.ModelGaugeItems.Select(b => (b.Agent, b.Key)));
        Assert.True(vm.HasModelGauges);
        Assert.True(vm.ModelGaugeItems[0].ShowAccount);
        Assert.Equal("Work", vm.ModelGaugeItems[1].Account);

        vm.Setup.Apply(new SetupStatus(WslState.Ok, ["Ubuntu"], [new("codex", "file", "/sample/codex"), new("claude", "none", null)], false, false), "Ubuntu");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("codex", Assert.Single(vm.ModelGaugeItems).Agent);
    }

    [Fact]
    public async Task IdleAccountReadingsUpdateCardsWithoutAnyTabToRaiseChanges()
    {
        var now = Now;
        var used = 25d;
        var vm = new MainViewModel(new AppConfig { Tabs = [] }) { LimitsClock = () => now, AccountLimitsEnabled = true };
        vm.ReadAccountLimits = (_, _, _) => Task.FromResult(new AccountLimits(new(used, now.AddHours(2)), null, null, now));
        vm.FableUsage = new ClaudeFableUsage((_, _) => (LimitWindow?)null);
        await vm.RefreshAccountLimitsAsync(force: true);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.HasModelGauges);
        Assert.All(vm.ModelGaugeItems, b => Assert.Equal(25, Assert.Single(b.Lines).Used));

        used = 61;
        now += MainViewModel.IdleLimitsInterval;
        await vm.RefreshAccountLimitsAsync(force: true);
        Dispatcher.UIThread.RunJobs();
        Assert.All(vm.ModelGaugeItems, b => Assert.Equal(61, Assert.Single(b.Lines).Used));

        vm.AccountsEditor("codex")!.SetSampleMonthly(new MonthlyCredits(100, 20, 20, now.AddDays(10)));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, vm.ModelGaugeItems.Single(b => b.Agent == "codex").Lines.Count);
    }

    [Fact]
    public void TheCountdownUpdatesTheCardsInPlaceSoFocusStaysOnTheCard()
    {
        // #473: the 30-second refresh changes every reset text; the cards must keep their buttons, so a focused card stays focused,
        // Tab moves on to the next card and Enter opens the focused card's statistics.
        var result = UiSession.Run(() =>
        {
            var now = Now;
            using var vm = new MainViewModel(new AppConfig { Tabs = [], ShowModelGauges = true }) { LimitsClock = () => now };
            vm.ReadTokenStatistics = (_, _, _, _, _, _) => Task.FromResult(TokenReport.Without(TokenReportState.Available));
            vm.ShowSampleLimitsForAll();
            vm.RefreshModelGauges();
            var window = new MainWindow(vm) { Width = 1200, Height = 820 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Button[] Cards() => window.ModelGaugeRow.GetVisualDescendants().OfType<Button>().Where(b => b.DataContext is ModelGaugeBox).ToArray();
                var cards = Cards();
                Assert.True(cards.Length >= 2);
                var box = vm.ModelGaugeItems[0];
                var line = box.Lines[0];
                var reset = cards[0].GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("gauge-reset"));
                // #474: the line is runs (today's part, then the reset time); without history only the reset time has text.
                string Shown() => string.Concat(reset.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));
                var before = Shown();
                cards[0].Focus(NavigationMethod.Tab);

                now = now.AddMinutes(1);
                vm.RefreshModelGauges();
                Dispatcher.UIThread.RunJobs();

                Assert.NotEqual(before, Shown()); // counted down in place
                Assert.Equal(line.ResetText, Shown());
                Assert.Same(box, vm.ModelGaugeItems[0]);
                Assert.Same(line, box.Lines[0]);
                Assert.Equal(cards, Cards());
                var focus = window.FocusManager!;
                var afterUpdate = focus.GetFocusedElement();

                window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
                window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
                var afterTab = focus.GetFocusedElement();
                now = now.AddMinutes(1);
                vm.RefreshModelGauges();
                Dispatcher.UIThread.RunJobs();
                var afterSecondUpdate = focus.GetFocusedElement();
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Dispatcher.UIThread.RunJobs();
                return (Same: ReferenceEquals(cards[0], afterUpdate), Tab: ReferenceEquals(cards[1], afterTab),
                    Stays: ReferenceEquals(cards[1], afterSecondUpdate), Opened: window.AccountStatisticsPage.IsVisible,
                    Agent: (window.AccountStatisticsPage.DataContext as AccountStatisticsViewModel)?.Agent, Expected: vm.ModelGaugeItems[1].Agent);
            }
            finally { window.Close(); }
        });
        Assert.True(result.Same);
        Assert.True(result.Tab);
        Assert.True(result.Stays);
        Assert.True(result.Opened);
        Assert.Equal(result.Expected, result.Agent);
    }

    // #474: today's part of a quota, from the usage history's reading before local midnight.
    private static readonly DateTimeOffset Midnight = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
    private static readonly long WeekReset = Now.AddDays(3).ToUnixTimeSeconds();
    private static UsageSample Week(DateTimeOffset at, double used, long? reset = null) => new(at.ToUnixTimeSeconds(), W: used, Wr: reset ?? WeekReset);

    [Fact]
    public void TodaysShareIsTheRiseSinceTheLastReadingBeforeMidnight()
    {
        UsageSample[] samples = [Week(Midnight.AddHours(-6), 30), Week(Midnight.AddMinutes(-20), 44), Week(Midnight.AddHours(2), 50)];
        Assert.Equal(18, TodayUsage.Share(samples, UsageKind.Week, 62, WeekReset, Now, Midnight));
        // A reset time that moved a little but has not passed is the same window.
        Assert.Equal(18, TodayUsage.Share(samples, UsageKind.Week, 62, WeekReset + 30, Now, Midnight));
        // Nothing used today: an honest +0, never more than the level, never negative.
        Assert.Equal(0, TodayUsage.Share(samples, UsageKind.Week, 44, WeekReset, Now, Midnight));
        // Readings without this window do not count as its level at midnight.
        Assert.Equal(18, TodayUsage.Share([.. samples, new UsageSample(Midnight.AddMinutes(-5).ToUnixTimeSeconds(), S: 10, Sr: 1)], UsageKind.Week, 62, WeekReset, Now, Midnight));
    }

    [Fact]
    public void AWindowThatResetDuringTheDayIsAllToday()
    {
        // The 5 h window read before midnight reset at 02:00: everything in the current window was used today.
        var before = new UsageSample(Midnight.AddMinutes(-30).ToUnixTimeSeconds(), S: 70, Sr: Midnight.AddHours(2).ToUnixTimeSeconds());
        Assert.Equal(23, TodayUsage.Share([before], UsageKind.Session, 23, Now.AddHours(3).ToUnixTimeSeconds(), Now, Midnight));
        // The week reset during the day too: the whole level, even below the level at midnight.
        Assert.Equal(5, TodayUsage.Share([Week(Midnight.AddMinutes(-10), 90, Midnight.AddHours(8).ToUnixTimeSeconds())], UsageKind.Week, 5,
            Now.AddDays(7).ToUnixTimeSeconds(), Now, Midnight));
        // A spend limit without reset times: a fall in the level is a reset.
        Assert.Equal(4, TodayUsage.Share([new UsageSample(Midnight.AddHours(-1).ToUnixTimeSeconds(), P: 60)], UsageKind.Spend, 4, null, Now, Midnight));
    }

    [Fact]
    public void WithoutAReadingFromBeforeMidnightThereIsNoTodayShare()
    {
        Assert.Null(TodayUsage.Share(null, UsageKind.Week, 62, WeekReset, Now, Midnight));
        Assert.Null(TodayUsage.Share([], UsageKind.Week, 62, WeekReset, Now, Midnight));
        // Only readings from today: what midnight looked like is unknown.
        Assert.Null(TodayUsage.Share([Week(Midnight.AddHours(1), 50)], UsageKind.Week, 62, WeekReset, Now, Midnight));
        // A reading days old does not say what midnight looked like either.
        Assert.Null(TodayUsage.Share([Week(Midnight.AddDays(-3), 20)], UsageKind.Week, 62, WeekReset, Now, Midnight));
        // A reading of another window does not count.
        Assert.Null(TodayUsage.Share([Week(Midnight.AddHours(-1), 20)], UsageKind.Session, 30, null, Now, Midnight));
    }

    // #478: the credit rows use the same calculation, from the history's credit levels.
    [Fact]
    public void ACreditRowWithAReadingBeforeMidnightHasATodayShare()
    {
        var monthlyReset = Now.AddDays(20).ToUnixTimeSeconds();
        UsageSample[] samples =
        [
            new(Midnight.AddHours(-3).ToUnixTimeSeconds(), E: 10, M: 20, Mr: monthlyReset),
            new(Midnight.AddMinutes(-20).ToUnixTimeSeconds(), E: 14.4, M: 22, Mr: monthlyReset),
            new(Midnight.AddHours(3).ToUnixTimeSeconds(), E: 20, M: 25, Mr: monthlyReset),
        ];
        Assert.Equal(11, TodayUsage.Share(samples, UsageKind.Credits, 25, null, Now, Midnight)); // 25 - 14 as displayed
        Assert.Equal(8, TodayUsage.Share(samples, UsageKind.Monthly, 30, monthlyReset, Now, Midnight));
        // A history from before #478 (no credit levels) gives no today share, as before.
        UsageSample[] old = [Week(Midnight.AddMinutes(-20), 44)];
        Assert.Null(TodayUsage.Share(old, UsageKind.Credits, 25, null, Now, Midnight));
        Assert.Null(TodayUsage.Share(old, UsageKind.Monthly, 30, monthlyReset, Now, Midnight));
        // The same one-day staleness rule.
        Assert.Null(TodayUsage.Share([new UsageSample(Midnight.AddDays(-2).ToUnixTimeSeconds(), E: 10)], UsageKind.Credits, 25, null, Now, Midnight));
    }

    [Fact]
    public void ACreditRowThatResetDuringTheDayIsAllToday()
    {
        // Codex's monthly limit reset at 01:00 (its reset time passed): the whole level is today's.
        var before = new UsageSample(Midnight.AddMinutes(-30).ToUnixTimeSeconds(), M: 97, Mr: Midnight.AddHours(1).ToUnixTimeSeconds());
        Assert.Equal(3, TodayUsage.Share([before], UsageKind.Monthly, 3, Now.AddDays(30).ToUnixTimeSeconds(), Now, Midnight));
        // Claude's credits have no reset time: a fall in the level is the new month.
        Assert.Equal(2, TodayUsage.Share([new UsageSample(Midnight.AddHours(-1).ToUnixTimeSeconds(), E: 80)], UsageKind.Credits, 2, null, Now, Midnight));
    }

    [Fact]
    public void ALineWithATodayShareNamesItInTextTooltipAndName()
    {
        var source = Source("claude", "", "", Row("5 h", 37), Row("Vecka", 62)) with { Today = new Dictionary<string, double> { ["Vecka"] = 18 } };
        var lines = Assert.Single(ModelGauges.Build([source])).Lines;
        var plain = lines[0];
        Assert.False(plain.HasToday);
        Assert.Equal("", plain.TodayCaption);
        Assert.DoesNotContain("idag", plain.Name + plain.Tip); // without history the row is as before
        var week = lines[1];
        Assert.True(week.HasToday);
        Assert.Equal(44, week.Before);
        Assert.Equal("62 %", week.PercentText);
        Assert.Equal("idag +18 % · ", week.TodayCaption);
        Assert.StartsWith("Vecka: 62 % använt (idag +18 %) · återställs", week.Tip);
        Assert.EndsWith(", idag +18 %", week.Name);
        Loc.Use("en");
        var english = Assert.Single(ModelGauges.Build([Source("claude", "", "", Row("Week", 62)) with { Today = new Dictionary<string, double> { ["Week"] = 18 } }])).Lines[0];
        Assert.StartsWith("Week: 62% used (today +18%) · resets", english.Tip);
        Assert.Equal("today +18% · ", english.TodayCaption);
        Loc.Use("sv");

        // A changed today share is a changed reading, taken over in place (#473).
        var fresh = Assert.Single(ModelGauges.Build([source with { Today = new Dictionary<string, double> { ["Vecka"] = 20 } }])).Lines[1];
        Assert.NotEqual(week, fresh);
        var changed = new List<string?>();
        week.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        week.Take(fresh);
        Assert.Equal(20, week.Today);
        Assert.Contains(nameof(ModelGaugeLine.Before), changed);
        Assert.Contains(nameof(ModelGaugeLine.TodayCaption), changed);
    }

    [Fact]
    public void TheMainViewModelTakesTodaysShareFromTheAccountsHistory()
    {
        var vm = Sample();
        vm.ShowSampleLimitsForAll();
        Dispatcher.UIThread.RunJobs();
        vm.RefreshModelGauges();
        Assert.DoesNotContain(vm.ModelGaugeItems.SelectMany(b => b.Lines), l => l.HasToday); // no history yet

        vm.ShowSampleUsageToday();
        var claude = vm.ModelGaugeItems.First(b => b.Agent == "claude");
        var session = claude.Lines.Single(l => l.Label == "5 h");
        Assert.Equal(session.Used, session.Today); // the 5 h window reset since midnight: all today
        Assert.Equal(18, claude.Lines.Single(l => l.Label == "Vecka").Today);
        Assert.Equal(12, claude.Lines.Single(l => l.Label == "Fable").Today);
        // #478: the credit rows too: Claude's usage credits and Codex's monthly credit limit.
        var credits = claude.Lines.Single(l => l.Label == "Krediter");
        Assert.Equal(7, credits.Today);
        Assert.Equal(55, credits.Before); // 31 of 50 used
        Assert.Contains("idag +7 %", credits.Tip);
        Assert.Equal(7, vm.ModelGaugeItems.First(b => b.Agent == "codex").Lines.Single(l => l.Label == "Månad").Today);
        Assert.All(vm.ModelGaugeItems.Single(b => b.Agent == "agy").Lines, l => Assert.False(l.HasToday)); // no history: as before
    }

    [Fact]
    public void TheSettingIsOnByDefaultAndSaved()
    {
        Assert.True(new AppConfig().ShowModelGauges);
        File.WriteAllText(ConfigStore.PathOnDisk, "{\"MainZoomPercent\": 125}");
        Assert.True(new MainViewModel(ConfigStore.Load()).ShowModelGauges);

        var vm = new MainViewModel(ConfigStore.Load()) { ShowModelGauges = false };
        vm.Save();
        Assert.False(ConfigStore.Load().ShowModelGauges);
        Assert.False(new MainViewModel(ConfigStore.Load()).ShowModelGauges);

        // Another instance's change is taken over like the other settings.
        var mine = new AppConfig();
        Assert.True(ConfigMerge.TakeOthers(mine, new AppConfig(), new AppConfig { ShowModelGauges = false }));
        Assert.False(mine.ShowModelGauges);
    }

    private static (bool Shown, bool Visible, int Count, bool Announced) Layout(double height, bool show = true) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = Sample(show);
        vm.ShowSampleLimitsForAll();
        Dispatcher.UIThread.RunJobs();
        var window = new MainWindow(vm) { Width = 1100, Height = height };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        try
        {
            var dock = window.GetVisualDescendants().OfType<GaugeDock>().Single();
            var row = window.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "ModelGaugeRow");
            var cards = row.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("model-gauge")).ToArray();
            var lines = row.GetVisualDescendants().OfType<ProgressBar>().Count(b => b.Classes.Contains("gauge-meter"));
            if (cards.Length > 0) Assert.Equal(7, lines);
            Assert.All(cards, card => Assert.Equal(dock.GaugesShown && row.IsVisible, card.IsEffectivelyEnabled));
            var announced = Avalonia.Automation.AutomationProperties.GetAccessibilityView(row) != Avalonia.Automation.AccessibilityView.Raw
                && row.IsHitTestVisible;
            return (dock.GaugesShown, row.IsVisible, cards.Length, announced);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void TheWindowShowsTheRowWhenThereIsRoomAndHidesItWhenShortOrOff()
    {
        var tall = Layout(720);
        Assert.True(tall.Shown);
        Assert.True(tall.Visible);
        Assert.Equal(3, tall.Count); // one box each for claude, codex and agy, with seven meters between them
        Assert.True(tall.Announced);

        var shortWindow = Layout(380);
        Assert.False(shortWindow.Shown); // the tabs keep their room
        Assert.False(shortWindow.Announced); // a clipped row is neither read out nor clickable
        Assert.False(Layout(720, show: false).Visible);
    }
}
