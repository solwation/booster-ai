using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The usage detail view (#350): a click on a row's status dot or usage meters shows it in place of the main page for that tab;
/// Tillbaka, Esc and Backspace return with the list's scroll position and focus; Backspace in a text field stays there; Enter/Space
/// open their dedicated pages, and the popup's actions remain available in the relevant view.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class UsageDetailTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-usagedetail-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public UsageDetailTests()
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

    [Theory]
    [InlineData("sv", 1, "W: 1 procentenhet använd i dag")]
    [InlineData("sv", 2, "W: 2 procentenheter använda i dag")]
    [InlineData("en", 1, "W: 1 percentage point used today")]
    [InlineData("en", 2, "W: 2 percentage points used today")]
    public void TheSpokenNameOfTodaysBarAgreesInNumber(string language, double points, string spoken)
    {
        Loc.Use(language);
        var now = DateTimeOffset.UnixEpoch;
        var row = Assert.Single(UsageTodayRow.Build([new(UsageKind.Week, points, now, FromMidnight: true)], _ => "W", null, now, TimeZoneInfo.Utc));
        Assert.Equal(spoken, row.Name);
    }

    /// <summary>Atlas (claude) and Boreal (codex) run, then <paramref name="extra"/> idle claude rows to make the list scroll.</summary>
    private static MainViewModel Build(int extra = 0)
    {
        var tabs = new List<TabConfig> { new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true },
            new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true } };
        for (var i = 0; i < extra; i++) tabs.Add(new() { Name = "Row" + i, Directory = "/srv/row" + i, Llm = "claude", Enabled = true });
        var vm = new MainViewModel(new AppConfig { Tabs = tabs });
        vm.ReadTokenStatistics = (_, _, _, _, _, _, _) => Task.FromResult(TokenReport.Without(TokenReportState.Available));
        vm.ShowSampleLimitsForAll();
        vm.Tabs[0].SetState(TabState.Running, null);
        vm.Tabs[1].SetState(TabState.Running, null);
        return vm;
    }

    private static T Run<T>(Func<MainWindow, MainViewModel, T> work, int extra = 0, Action<MainViewModel>? setup = null) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = Build(extra);
        setup?.Invoke(vm);
        var window = new MainWindow(vm) { Height = 560 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try { return work(window, vm); }
        finally { window.Close(); }
    });

    private static Point Center(Visual v, Window window) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), window)!.Value;

    private static void Click(Window window, Visual v)
    {
        var at = Center(v, window);
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static StatusPeekButton Status(Window w, TabViewModel tab) =>
        w.GetVisualDescendants().OfType<StatusPeekButton>().First(b => b.DataContext == tab && !b.Classes.Contains("usage-cell"));

    private static StatusPeekButton Usage(Window w, TabViewModel tab) =>
        w.GetVisualDescendants().OfType<StatusPeekButton>().First(b => b.DataContext == tab && b.Classes.Contains("usage-cell"));

    private static UsageDetailView View(Window w) => w.GetVisualDescendants().OfType<UsageDetailView>().Single();

    private static bool PageShown(Window w) => w.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "MainPage").IsVisible;

    private static Button Named(Visual root, string name) => root.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);

    [Fact]
    public void AClickOnStatusOrUsageOpensTheViewForThatTabAndBackEscAndBackspaceCloseIt()
    {
        var steps = Run((window, vm) =>
        {
            var log = new List<string>();
            void Note(string step) => log.Add($"{step}:{window.UsageDetailTab?.Name ?? "-"}:{(PageShown(window) ? "page" : "view")}:{window.UsageDetailModel?.ShowResourceHistory}");
            Click(window, Status(window, vm.Tabs[1]));
            Note("status");
            Press(window, Key.Escape, PhysicalKey.Escape);
            Note("esc");
            Click(window, Usage(window, vm.Tabs[0]));
            Note("usage");
            Click(window, Named(View(window), "BackButton"));
            Note("back");
            Click(window, Status(window, vm.Tabs[0]));
            Note("status2");
            Press(window, Key.Back, PhysicalKey.Backspace);
            Note("backspace");
            return log;
        });
        Assert.Equal(["status:Boreal:view:True", "esc:-:page:", "usage:Atlas:view:False", "back:-:page:",
            "status2:Atlas:view:True", "backspace:-:page:"], steps);
    }

    [Fact]
    public void ChartsShowTheSelectedTabsEarlierReadingsThenUpdateOnTheExistingPoll()
    {
        Run((window, vm) =>
        {
            var now = DateTime.UtcNow;
            vm.Tabs[0].ApplyResourcePoll(new(8, "node", 8, 8L << 30), null, now, now);
            vm.Tabs[1].ApplyResourcePoll(new(1.5, "node", 1.5, 3L << 30), null, now.AddMinutes(-2), now);
            var collectNewReading = false;
            void CollectSample(DateTime at)
            {
                if (collectNewReading)
                    vm.Tabs[1].ApplyResourcePoll(new(2.5, "node", 2.5, 5L << 30), null, at, at);
            }
            // Collect before the detail view subscribes, using the same timestamp as its histogram boundary.
            // A separately captured wall-clock time can fall outside (start, end] if the clock changes.
            vm.ResourceHistoryTick += CollectSample;
            try
            {
                Click(window, Status(window, vm.Tabs[1]));
                var detail = window.UsageDetailModel!;
                var charts = View(window).GetVisualDescendants().OfType<ResourceHistogram>().ToList();
                Assert.Equal(0, View(window).GetVisualDescendants().OfType<ScrollViewer>().First(scroll => scroll.Name == "Scroll").Offset.Y);
                Assert.Equal(3, charts.Count);
                Assert.Equal(150, detail.ResourceCharts[0].Peaks.Max());
                Assert.All(detail.ResourceCharts[2].Peaks, peak => Assert.Null(peak));
                var series = View(window).FindControl<ComboBox>("ResourceSeriesPicker")!;
                series.SelectedItem = detail.ResourceSeriesChoices.Single(choice => choice.Key == "memory");
                Dispatcher.UIThread.RunJobs();
                var memory = Assert.Single(detail.ResourceCharts);
                Assert.Equal("memory", memory.Key);
                Assert.Equal(3, memory.Peaks.Max());
                series.SelectedItem = detail.ResourceSeriesChoices.Single(choice => choice.Key is null);
                Dispatcher.UIThread.RunJobs();
                detail.SelectedResourceSpan = detail.ResourceSpans[0];
                Assert.False(detail.ResourceCharts[0].HasReadings);

                collectNewReading = true;
                vm.Poll();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(250, detail.ResourceCharts[0].Peaks.Max());
                var latest = detail.ResourceCharts;
                Press(window, Key.Escape, PhysicalKey.Escape);
                vm.Poll();
                Assert.Same(latest, detail.ResourceCharts);
                return true;
            }
            finally { vm.ResourceHistoryTick -= CollectSample; }
        });
    }

    [Fact]
    public void TheResourceHistoryLinkIsKeyboardAccessibleFromTheStatusPopup()
    {
        Run((window, vm) =>
        {
            var status = Status(window, vm.Tabs[1]);
            status.Focus(NavigationMethod.Tab);
            window.OpenStatusPeekForScreenshot(status, vm.Tabs[1]);
            Dispatcher.UIThread.RunJobs();
            var peek = window.GetVisualDescendants().OfType<StatusPeekView>().Single();
            var button = Named(peek, "ResourcesButton");
            Press(window, Key.Tab, PhysicalKey.Tab);
            Assert.Same(Named(peek, "DetailsButton"), window.FocusManager!.GetFocusedElement());
            Press(window, Key.Tab, PhysicalKey.Tab);
            Assert.Same(button, window.FocusManager.GetFocusedElement());
            Press(window, Key.Enter, PhysicalKey.Enter);
            Assert.Equal(vm.Tabs[1], window.UsageDetailTab);
            Assert.True(window.UsageDetailModel!.ShowResourceHistory);
            return true;
        });
    }

    [Fact]
    public void TheResourceLinkStaysUnderThePointerWhenMoreStatusActionsAppear()
    {
        Run((window, vm) =>
        {
            var tab = vm.Tabs[1];
            var status = Status(window, tab);
            status.Focus(NavigationMethod.Tab);
            window.OpenStatusPeekForScreenshot(status, tab);
            Dispatcher.UIThread.RunJobs();
            var peek = window.GetVisualDescendants().OfType<StatusPeekView>().Single();
            var resource = Named(peek, "ResourcesButton");
            var restart = Named(peek, "RestartButton");
            var reset = Named(peek, "UseResetButton");
            Assert.False(restart.IsEffectivelyVisible);
            Assert.False(reset.IsEffectivelyVisible);
            var at = Center(resource, window);
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            Assert.True(resource.IsPressed);

            tab.SetState(TabState.CliExited, 1);
            vm.ShowSampleCredits(reset: true);
            window.UpdateLayout();
            Assert.True(restart.IsEffectivelyVisible);
            Assert.True(reset.IsEffectivelyVisible);
            var actions = (StackPanel)resource.Parent!;
            var lastEdge = reset.TranslatePoint(new Point(reset.Bounds.Width, 0), actions)!.Value.X;
            Assert.True(lastEdge <= actions.Bounds.Width, $"The reset button ends at {lastEdge} in a {actions.Bounds.Width} wide row.");
            var after = Center(resource, window);
            Assert.InRange(Math.Abs(at.X - after.X), 0, 2);
            Assert.InRange(Math.Abs(at.Y - after.Y), 0, 1);
            Assert.True(new Rect(resource.Bounds.Size).Contains(window.TranslatePoint(at, resource)!.Value));

            window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(tab, window.UsageDetailTab);
            Assert.True(window.UsageDetailModel!.ShowResourceHistory);
            return true;
        });
    }

    [Fact]
    public void TheViewShowsTheTabsAgentAccountAndModelAndTheSameHistoryAsThePopup()
    {
        var (texts, popupLines, viewLines, span14, enter) = Run((window, vm) =>
        {
            Click(window, Usage(window, vm.Tabs[0]));
            var view = View(window);
            var detail = (UsageDetailViewModel)view.DataContext!;
            var texts = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            var popup = vm.Tabs[0].PeekUsage!.Lines.Select(l => l.Kind).ToList();
            var lines = detail.Chart!.Lines.Select(l => l.Kind).ToList();
            detail.SelectedSpan = detail.Spans[^1];
            Dispatcher.UIThread.RunJobs();
            // Enter in the view never starts tabs through the main page's default button; on the focused Tillbaka it goes back.
            var launch = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "LaunchButton");
            var defaultWhileOpen = launch.IsDefault;
            Press(window, Key.Enter, PhysicalKey.Enter);
            return (texts, popup, lines, detail.Chart!.Span, !defaultWhileOpen && window.UsageDetailTab is null && launch.IsDefault);
        }, setup: vm => vm.ShowSampleUsageHistory());
        Assert.Contains("Atlas", texts);
        Assert.Contains("claude", texts);
        Assert.Contains("Standard", texts); // the default account
        Assert.Contains("standardmodell", texts);
        Assert.Contains("Nuvarande användning", texts);
        Assert.Contains("Användning över tid", texts);
        Assert.Contains(texts, t => t?.StartsWith("5 h: ") == true); // the burn rate
        Assert.Equal(popupLines, viewLines.Where(popupLines.Contains));
        Assert.DoesNotContain(UsageKind.Fable, viewLines); // only a selected Fable model adds its reported quota
        Assert.Equal(TimeSpan.FromDays(14), span14);
        Assert.True(enter);
    }

    /// <summary>
    /// The cards run from Prestanda to the current usage and its chart (#374: the agent's messages and the command box are gone;
    /// the terminal view reads and types into the tab instead).
    /// </summary>
    [Fact]
    public void TheUsagePageShowsTokensAndQuotasWithoutPerformance()
    {
        var heads = Run((window, vm) =>
        {
            Click(window, Usage(window, vm.Tabs[0]));
            var view = View(window);
            var heads = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("sectionhead") && t.IsEffectivelyVisible)
                .OrderBy(t => t.TranslatePoint(new Point(0, 0), window)!.Value.Y).Select(t => t.Text ?? "").ToList();
            var texts = view.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text);
            Assert.Contains("63 % kvar", texts);
            Assert.Contains("38 % kvar", texts);
            return heads;
        }, setup: vm => vm.ShowSampleUsageHistory());
        Assert.Equal(new[] { "stats.chart.title", "usage.detail.current", "usage.today.title", "usage.title" }.Select(Loc.Get), heads);
    }

    [Fact]
    public void StatusContainsResourcesOnlyAndUsageFollowsTheSelectedAgentAndModel()
    {
        Run((window, vm) =>
        {
            var tab = vm.Tabs[0];
            tab.Model = "claude-sonnet-5-5";
            var now = vm.LimitsClock();
            var requested = new List<string>();
            vm.ReadTokenStatistics = (_, agent, account, _, _, _, _) =>
            {
                requested.Add(agent + "|" + account);
                return Task.FromResult(new TokenReport(TokenReportState.Available,
                [new(now.AddMinutes(-3), "claude-sonnet-5-5", 0, 100, 25),
                 new(now.AddMinutes(-2), "claude-fable-5-2", 0, 400, 50)]));
            };
            Click(window, Status(window, tab));
            var resources = View(window);
            var heads = resources.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.Classes.Contains("sectionhead") && t.IsEffectivelyVisible).Select(t => t.Text).ToArray();
            Assert.Equal(new[] { Loc.Get("usage.detail.performance"), Loc.Get("resource.history.title") }, heads);
            Assert.Null(window.UsageDetailModel!.Tokens);
            Assert.Empty(requested);
            Press(window, Key.Escape, PhysicalKey.Escape);

            Click(window, Usage(window, tab));
            var detail = window.UsageDetailModel!;
            Assert.Empty(detail.Gauges);
            Assert.Equal("125", detail.Tokens!.Total);
            Assert.Equal(new[] { "claude|" }, requested);
            Assert.DoesNotContain(detail.LimitRows, row => row.Label.Contains("Fable", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(detail.Chart?.Lines ?? [], line => line.Kind == UsageKind.Fable);
            tab.Model = "claude-fable-5-2";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("450", detail.Tokens!.Total);
            Assert.Contains(detail.LimitRows, row => row.Label.Contains("Fable", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(detail.Chart!.Lines, line => line.Kind == UsageKind.Fable);
            tab.Llm = "codex";
            tab.Model = "gpt-6.2-sol";
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("codex|", requested);
            Assert.False(detail.Tokens!.HasTokens);
            return true;
        }, setup: vm => vm.ShowSampleUsageHistory());
    }

    [Fact]
    public void TokenHistoryReadsOnlyTheTabsSelectedAccountAndKeepsTheAdvancedReportIndependent()
    {
        UiSession.Run(() =>
        {
            using var vm = new MainViewModel(new AppConfig
            {
                Accounts = [new AgentAccount { Agent = "claude", Id = "studio", Name = "Studio", Directory = "~/.claude-studio" }],
                Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Account = "studio", Model = "claude-sonnet-5-5" }],
            });
            var now = vm.LimitsClock();
            var requests = new List<string>();
            vm.ReadTokenStatistics = (_, _, account, _, _, _, _) =>
            {
                requests.Add(account);
                return Task.FromResult(new TokenReport(TokenReportState.Available,
                    [new(now.AddMinutes(-1), "claude-sonnet-5-5", 0, account.Length > 0 ? 50 : 100, 25),
                     new(now.AddMinutes(-1), "claude-fable-5-2", 0, 900, 50)]));
            };
            var tab = vm.Tabs[0];
            using var detail = new UsageDetailViewModel(vm, tab);
            Assert.Equal("75", detail.Tokens!.Total);
            Assert.Equal(new[] { "~/.claude-studio" }, requests);
            var advanced = vm.AccountStatistics(new("claude", "~/.claude-studio", "Studio", []));
            advanced.RefreshAsync().GetAwaiter().GetResult();
            Assert.Equal(2, advanced.ModelBreakdown.Count);
            tab.Account = "";
            tab.Model = "claude-sonnet-5-5";
            Assert.Equal("125", detail.Tokens!.Total);
            Assert.Equal("", requests[^1]);
            tab.Model = Catalog.StandardModel;
            Assert.False(detail.Tokens!.HasTokens);
            Assert.Equal(Loc.Get("usage.detail.tokens.standard"), detail.TokenContextNote);
        });
    }

    [Fact]
    public void TodayBarsCountFromTheJournalSinceMidnightAndExplainAnEmptyOne()
    {
        UiSession.Run(() =>
        {
            Loc.Use("sv");
            using var vm = Build();
            var now = vm.LimitsClock();
            vm.LimitsClock = () => now;
            var tab = vm.Tabs[0];
            var midnight = TodayUsage.Midnight(now, TimeZoneInfo.Utc);
            long T(DateTimeOffset at) => at.ToUnixTimeSeconds();
            var weekReset = T(now.AddDays(3));
            using var empty = new UsageDetailViewModel(vm, tab) { Zone = TimeZoneInfo.Utc };
            empty.RefreshToday();
            Assert.True(empty.ShowToday);
            Assert.False(empty.HasTodayRows);
            Assert.True(empty.HasTodayEmpty);
            Assert.Equal(Loc.Get("usage.today.empty"), empty.TodayEmpty);

            vm.UsageHistory.Set("claude", tab.QuotaAccountKey!, new UsageSeries
            {
                Samples =
                [
                    new(T(midnight.AddHours(-1)), W: 40, Wr: weekReset),
                    new(T(midnight + (now - midnight) / 2), W: 47, Wr: weekReset),
                    new(T(now.AddSeconds(-30)), W: 52.5, Wr: weekReset),
                ],
            });
            using var detail = new UsageDetailViewModel(vm, tab) { Zone = TimeZoneInfo.Utc };
            detail.RefreshToday();
            var week = Assert.Single(detail.TodayRows);
            Assert.Equal(Loc.Get("account.limit.week"), week.Label);
            Assert.Equal(12.5, week.Value);
            Assert.Equal(100, week.Maximum);
            Assert.Equal("+12,5 %", week.Text);
            Assert.False(week.HasNote);
            Assert.False(detail.HasTodayEmpty);
            Assert.Contains("00:00", detail.TodaySince);
        });
    }

    [Theory]
    [InlineData(37, true, false, false, "63 % kvar")]
    [InlineData(99.4, true, false, false, "0,6 % kvar")]
    [InlineData(105, true, false, false, "0 % kvar")]
    [InlineData(0, false, false, false, "")]
    [InlineData(0, true, true, false, "")]
    [InlineData(100, true, false, true, "")]
    public void RemainingQuotaUsesOnlyKnownReportedPercentages(double used, bool known, bool absent, bool credits, string expected)
    {
        var row = new UsageQuotaRow(new("5 h", known, used, "", "", false, "5 h", absent, credits));
        Assert.Equal(expected, row.Remaining);
        Assert.Equal(expected.Length > 0, row.HasRemaining);
    }

    [Fact]
    public void BackspaceInATextFieldDoesNotCloseTheView()
    {
        var (open, typed, closedAfter) = Run((window, vm) =>
        {
            Click(window, Usage(window, vm.Tabs[0]));
            // The view has no text field today (#374 removed the command box); one added to its body must keep its Backspace.
            var box = new TextBox { Text = "ab" };
            View(window).GetVisualDescendants().OfType<StackPanel>().First(p => p.Name == "Body").Children.Add(box);
            Dispatcher.UIThread.RunJobs();
            box.Focus();
            box.CaretIndex = 2;
            Press(window, Key.Back, PhysicalKey.Backspace);
            var open = window.UsageDetailTab is not null;
            var typed = box.Text;
            Named(View(window), "BackButton").Focus();
            Press(window, Key.Back, PhysicalKey.Backspace);
            return (open, typed, window.UsageDetailTab is null);
        });
        Assert.True(open);
        Assert.Equal("a", typed);
        Assert.True(closedAfter);
        Assert.False(UsageDetailView.ClosesOn(Key.Back, KeyModifiers.None, new TextBox()));
        Assert.True(UsageDetailView.ClosesOn(Key.Back, KeyModifiers.None, new Button()));
        Assert.True(UsageDetailView.ClosesOn(Key.Escape, KeyModifiers.None, new TextBox()));
        Assert.False(UsageDetailView.ClosesOn(Key.Back, KeyModifiers.Alt, new Button()));
    }

    [Fact]
    public void ClosingRestoresTheListsScrollAndFocus()
    {
        var (offset, restored, focused) = Run((window, vm) =>
        {
            var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "ListScroll");
            var target = vm.Tabs[^1];
            Status(window, target).BringIntoView();
            Dispatcher.UIThread.RunJobs();
            Click(window, Usage(window, target));
            // As the view opened (the click's focus may have scrolled the row fully into view first).
            var offset = scroll.Offset;
            Assert.False(PageShown(window));
            Press(window, Key.Escape, PhysicalKey.Escape);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            return (offset, scroll.Offset, window.FocusManager!.GetFocusedElement() == Usage(window, target));
        }, extra: 20, setup: vm => vm.Tabs[^1].SetState(TabState.Running, null));
        Assert.True(offset.Y > 0, "the list should scroll for this test");
        Assert.Equal(offset, restored);
        Assert.True(focused);
    }

    [Theory]
    [InlineData(true, Key.Enter, PhysicalKey.Enter)]
    [InlineData(false, Key.Space, PhysicalKey.Space)]
    [InlineData(true, Key.Space, PhysicalKey.Space)]
    [InlineData(false, Key.Enter, PhysicalKey.Enter)]
    public void KeyboardActivationOpensTheColumnsDedicatedPage(bool resources, Key key, PhysicalKey physical)
    {
        Run((window, vm) =>
        {
            var target = resources ? Status(window, vm.Tabs[0]) : Usage(window, vm.Tabs[0]);
            target.Focus(NavigationMethod.Tab);
            Press(window, key, physical);
            Assert.Same(vm.Tabs[0], window.UsageDetailTab);
            Assert.Equal(resources, window.UsageDetailModel!.ShowResourceHistory);
            Press(window, Key.Escape, PhysicalKey.Escape);
            Assert.Same(target, window.FocusManager!.GetFocusedElement());
            return true;
        });
    }

    [Fact]
    public void ThePopupsActionsAreInTheView()
    {
        var (restart, useReset, restartForRunning) = Run((window, vm) =>
        {
            Click(window, Status(window, vm.Tabs[0]));
            var restart = Named(View(window), "RestartButton").IsEffectivelyVisible;
            Press(window, Key.Escape, PhysicalKey.Escape);
            Click(window, Usage(window, vm.Tabs[1]));
            var useReset = Named(View(window), "UseResetButton").IsEffectivelyVisible;
            var restartForRunning = Named(View(window), "RestartButton").IsEffectivelyVisible;
            return (restart, useReset, restartForRunning);
        }, setup: vm =>
        {
            vm.Tabs[0].SetState(TabState.CliExited, 1);
            vm.ShowSampleCredits(reset: true);
        });
        Assert.True(restart);
        Assert.True(useReset);
        Assert.False(restartForRunning);
    }
}
