using System.Text.Json;
using Avalonia.Threading;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

/// <summary>#535: the agents learn their quota and context at start and at an interval while they work, through the status channel.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class UsageReportTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-usage-report").FullName;
    private readonly string _language = Loc.Language;
    private DateTimeOffset _now = new(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);

    public UsageReportTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("en");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private AccountLimits Limits(double session = 37, double week = 62) =>
        new(new LimitWindow(session, _now.AddMinutes(194), 300), new LimitWindow(week, _now.AddDays(2).AddHours(4), 10080), null, _now);

    [Fact]
    public void TheMessageGivesWhatIsLeftAndCallsUnknownUnknown()
    {
        Assert.Equal("Usage report, for information only: no reply or action is needed. Quota of this tab's account, shared by all its tabs: "
            + "5-hour 63% left (resets in 3 h 14 min), weekly 38% left (resets in 2 days 4 h). "
            + "Context window: about 1,000,000 tokens (estimate), compacted automatically at 600,000.",
            UsageReports.Message(Limits(), 1_000_000, 600_000, _now));
        var unknown = UsageReports.Message(AccountLimits.Unknown, null, null, _now, used: new(TimeSpan.FromMinutes(15), null));
        Assert.Contains("5-hour unknown, weekly unknown. Context window: unknown.", unknown);
        Assert.EndsWith("since the last report 15 min ago: unknown.", unknown);
        Assert.Contains("at least 12,345 tokens", UsageReports.Message(Limits(), null, null, _now, used: new(TimeSpan.FromMinutes(15), 12_345, AtLeast: true)));
        // A plan without a 5-hour window says nothing of one, and an old reading says how old it is.
        var week = UsageReports.Message(new(null, new LimitWindow(40, _now.AddDays(1), 10080), null, _now.AddMinutes(-20)), null, null, _now);
        Assert.DoesNotContain("5-hour", week);
        Assert.Contains("read 20 min ago", week);
    }

    private readonly List<DateTimeOffset> _sinces = [];

    private (MainViewModel Vm, TabSession Session) Setup(bool on = true)
    {
        var vm = new MainViewModel(new AppConfig
        {
            QuotaWarn = false, AgentUsageReport = on, AgentUsageReportMinutes = 15, Notifications = false,
            Tabs =
            [
                new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5" },
                new() { Name = "Beta", Directory = "/srv/beta", Llm = "claude" },
                new() { Name = "Delta", Llm = "claude" },
                new() { Name = "Zeta", Llm = "aider" },
            ],
        }) { LimitsClock = () => _now, SaveNoticeClock = () => _now };
        vm.ShowNotification = (_, _, _) => { };
        vm.ReadTokenStatistics = (_, _, _, _, tabs, now, since) =>
        {
            _sinces.Add(since);
            return Task.FromResult(new TokenReport(TokenReportState.Available,
                [.. tabs.SelectMany((t, i) => new TokenReading[] { new(now.AddMinutes(-60), null, i, 9_000_000, 0), new(now.AddMinutes(-5), null, i, 100_000 * (i + 1), 500) })]));
        };
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        foreach (var tab in vm.Tabs)
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.Session = session;
            tab.Track = session.NewTrack(statusChannel: tab.Name != "Delta");
            tab.SetState(TabState.Running, null, activity: Activity.Working);
        }
        return (vm, session);
    }

    private static readonly TabLog Log = new(42, 1, true, null, false) { CliStartAt = 5 };

    private static void Poll(MainViewModel vm, TabLog? log = null)
    {
        vm.UpdateUsageReports(vm.Tabs.Select(t => (t, (TabLog?)(log ?? Log))).ToList());
        vm.UsageReportTask.Wait(TimeSpan.FromSeconds(10));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Takes the notice as the agent's side does; null when there is none.</summary>
    private static string? Take(TabSession session, MainViewModel vm, int tab)
    {
        var path = Path.Combine(session.Directory, TabChannel.NoticeFile(vm.Tabs[tab].TrackId!));
        if (!File.Exists(path)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        File.Delete(path);
        return doc.RootElement.GetProperty("text").GetString();
    }

    private void KnowLimits(MainViewModel vm) => vm.AccountsEditor("claude")!.SetSampleLimits("claude", Limits());

    [Fact]
    public void AStartReportsOnceAndTheIntervalReportsOnlyToAWorkingAgentWithItsOwnTokens() => UiSession.Run(() =>
    {
        Loc.Use("en");
        var (vm, session) = Setup();
        KnowLimits(vm);
        Poll(vm);
        var first = Take(session, vm, 0);
        Assert.Contains("5-hour 63% left", first);
        Assert.Contains("Context window: about", first);
        Assert.DoesNotContain("since the last report", first);
        Assert.NotNull(Take(session, vm, 1));
        Assert.Null(Take(session, vm, 2)); // started with the channel off
        Assert.Null(Take(session, vm, 3)); // aider has no channel

        var sent = _now;
        _now = _now.AddMinutes(14);
        Poll(vm);
        Assert.Null(Take(session, vm, 0));
        Assert.Empty(_sinces);
        _now = _now.AddMinutes(1);
        vm.Tabs[1].SetState(TabState.Running, null, activity: Activity.Idle);
        Poll(vm);
        Assert.Contains("since the last report 15 min ago: 100,500 tokens, cached input included.", Take(session, vm, 0));
        Assert.Null(Take(session, vm, 1)); // idle: waits until it works again
        Assert.Equal(sent, Assert.Single(_sinces)); // #753: only what was written since the oldest report is read
        vm.Tabs[1].SetState(TabState.Running, null, activity: Activity.Busy);
        Poll(vm);
        Assert.Contains("100,500 tokens", Take(session, vm, 1));
        Assert.Equal(sent, _sinces[^1]); // Beta still counts from its start report, older than Atlas's last one

        // The CLI was restarted in the same terminal: a new start report.
        Poll(vm, Log with { CliStartAt = 9 });
        Assert.DoesNotContain("since the last report", Take(session, vm, 0));
    });

    [Fact]
    public void AStartWaitsForTheFirstQuotaReadingAndAnUnreadSaveNoticeStays() => UiSession.Run(() =>
    {
        Loc.Use("en");
        var (vm, session) = Setup();
        Poll(vm);
        Assert.Null(Take(session, vm, 0));
        _now += UsageReports.WaitForLimits;
        Poll(vm);
        Assert.Contains("5-hour unknown", Take(session, vm, 0));

        Take(session, vm, 1);
        vm.SendSaveNotice("claude", "", new QuotaWarning("claude", null, Loc.Format("account.limit.hours", "5"), 0.8, _now.AddMinutes(70)), _now);
        _now = _now.AddMinutes(20);
        Poll(vm);
        Assert.Contains("Please checkpoint", Take(session, vm, 0));
        Poll(vm);
        Assert.Contains("Usage report", Take(session, vm, 0));
    });

    [Fact]
    public void OffSendsNothingAndTheDefaultsAreOnWithAQuarterOfAnHour() => UiSession.Run(() =>
    {
        Loc.Use("en");
        var (vm, session) = Setup(on: false);
        KnowLimits(vm);
        Poll(vm);
        _now = _now.AddHours(2);
        Poll(vm);
        Assert.Empty(Directory.GetFiles(session.Directory, "*.notice"));
        Assert.True(new AppConfig().AgentUsageReport);
        Assert.Equal(15, new AppConfig().AgentUsageReportMinutes);
        vm.AgentUsageReportMinutes = 1;
        Assert.Equal(UsageReports.MinMinutes, vm.AgentUsageReportMinutes);
    });
}
